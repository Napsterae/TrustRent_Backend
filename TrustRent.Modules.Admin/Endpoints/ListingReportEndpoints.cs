using System.Net;
using System.Net.Mail;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Security;

namespace TrustRent.Modules.Admin.Endpoints;

public class ListingReportCleanup(AdminDbContext db)
{
    public Task RunAsync() => db.ListingReportChallenges.Where(x => x.ExpiresAt <= DateTime.UtcNow).ExecuteDeleteAsync();
}

public static class ListingReportEndpoints
{
    public record CodeRequest(string Email);
    public record Report(string Reason, string Body, string? Email, Guid? ChallengeId, string? Code);

    public static void MapListingReports(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/listing-reports/{propertyId:guid}").RequireRateLimiting("listing-reports");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "private, no-store";
            return await next(context);
        });
        group.MapPost("/code", IssueAsync).AllowAnonymous();
        group.MapPost("/guest", (Guid propertyId, Report input, AdminDbContext db, CatalogDbContext catalog,
            IdentityDbContext identity) => SubmitAsync(propertyId, input, null, db, catalog, identity)).AllowAnonymous();
        group.MapPost("/", (Guid propertyId, Report input, HttpContext ctx, AdminDbContext db,
            CatalogDbContext catalog, IdentityDbContext identity) =>
            Guid.TryParse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.User.FindFirstValue("sub"), out var uid)
                ? SubmitAsync(propertyId, input, uid, db, catalog, identity)
                : Task.FromResult<IResult>(Results.Unauthorized()))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });
    }

    private static async Task<bool> IsListedAsync(Guid propertyId, CatalogDbContext catalog, IdentityDbContext identity)
    {
        var property = await catalog.Properties.AsNoTracking().SingleOrDefaultAsync(x => x.Id == propertyId);
        return property?.CanShowPublicDetail() == true && await identity.Users.AnyAsync(u =>
            u.Id == property.LandlordId && !u.IsSuspended && u.AnonymizedAt == null);
    }

    private static string Mailbox(string email) => EncryptionHelperV2.ComputeBlindIndex($"listing-report:{email}")!;
    private static string CodeIndex(ListingReportChallenge row, string code) =>
        EncryptionHelperV2.ComputeBlindIndex($"listing-report-code:{row.MailboxIndex}:{row.PropertyId}:{row.Id}:{code}")!;

    private static async Task<IResult> IssueAsync(Guid propertyId, CodeRequest input, AdminDbContext db,
        CatalogDbContext catalog, IdentityDbContext identity, IEmailService mail)
    {
        var email = EncryptionHelperV2.NormalizeEmail(input.Email);
        if (email.Length > 254 || !MailAddress.TryCreate(email, out var address) || address.Address != email ||
            email.Any(char.IsControl) || !address.Host.Contains('.'))
            return Results.BadRequest(new { error = "Indica um endereço de e-mail válido." });
        if (!await IsListedAsync(propertyId, catalog, identity)) return Results.NotFound();

        var now = DateTime.UtcNow;
        var index = Mailbox(email);
        var row = await db.ListingReportChallenges.FindAsync(index);
        if (row == null)
        {
            row = new ListingReportChallenge { MailboxIndex = index };
            db.ListingReportChallenges.Add(row);
        }
        else if (row.IssuedAt > now.AddMinutes(-1)) return Results.StatusCode(429);

        var code = RandomNumberGenerator.GetInt32(1000000).ToString("D6");
        row.PropertyId = propertyId;
        row.Id = Guid.NewGuid();
        row.IssuedAt = now;
        row.ExpiresAt = now.AddMinutes(10);
        row.CodeIndex = CodeIndex(row, code);
        row.Attempts = 0;
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { return Results.StatusCode(429); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        { return Results.StatusCode(429); }

        try
        {
            await mail.SendEmailAsync(email, "WeKaza · Confirmar contacto para comunicar um anúncio",
                $"<p>O teu código é <strong>{code}</strong>. É válido durante 10 minutos apenas para comunicar um anúncio.</p>" +
                "<p>Não partilhes o código. Se não o pediste, ignora esta mensagem.</p>",
                new EmailSendOptions(BypassUserNotificationPreferences: true));
        }
        catch { return Results.StatusCode(503); }
        return Results.Ok(new { challengeId = row.Id });
    }

    private static async Task<IResult> SubmitAsync(Guid propertyId, Report input, Guid? userId,
        AdminDbContext db, CatalogDbContext catalog, IdentityDbContext identity)
    {
        var reason = input.Reason switch
        {
            "ownership" => "Titularidade ou falta de autorização",
            "impersonation" => "Uso indevido de identidade",
            "discrimination" => "Discriminação",
            _ => null
        };
        if (reason == null || string.IsNullOrWhiteSpace(input.Body) || input.Body.Length > 2000)
            return Results.BadRequest(new { error = "Seleciona o motivo e descreve o problema em até 2000 caracteres." });
        if (!await IsListedAsync(propertyId, catalog, identity)) return Results.NotFound();

        string? encrypted = null;
        if (userId == null)
        {
            var email = EncryptionHelperV2.NormalizeEmail(input.Email);
            if (email.Length is 0 or > 254 || input.Code?.Length != 6) return InvalidCode();
            var row = await db.ListingReportChallenges.FindAsync(Mailbox(email));
            if (row == null || row.Id != input.ChallengeId || row.PropertyId != propertyId ||
                row.ExpiresAt <= DateTime.UtcNow || row.Attempts >= 5) return InvalidCode();
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(row.CodeIndex),
                    Convert.FromHexString(CodeIndex(row, input.Code))))
            {
                row.Attempts++;
                try { await db.SaveChangesAsync(); }
                catch (DbUpdateConcurrencyException) { }
                return InvalidCode();
            }
            // Consume together with the ticket. Retain the mailbox cooldown until expiry.
            row.Attempts = 5;
            row.CodeIndex = "";
            encrypted = EncryptionHelperV2.Encrypt(email);
        }

        var ticket = new SupportTicket
        {
            Id = Guid.NewGuid(), OpenedByUserId = userId, ReportedPropertyId = propertyId,
            Kind = SupportTicketKind.Support, Priority = SupportTicketPriority.High,
            Subject = $"Anúncio · {reason}", Category = $"listing-{input.Reason}",
            SourceChannel = userId.HasValue ? "listing-user" : "listing-guest",
            EncryptedGuestContact = encrypted,
            Messages = { new SupportTicketMessage { Id = Guid.NewGuid(), AuthorId = userId, Body = input.Body.Trim() } }
        };
        db.SupportTickets.Add(ticket);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) when (userId == null) { return InvalidCode(); }
        return Results.Ok(new { ticket.Id });
    }

    private static IResult InvalidCode() =>
        Results.BadRequest(new { error = "Código inválido ou expirado. Confirma o código ou pede outro." });

    internal static async Task NotifyGuestAsync(SupportTicket ticket, string body, IEmailService mail)
    {
        var email = EncryptionHelperV2.Decrypt(ticket.EncryptedGuestContact) ?? throw new InvalidOperationException();
        await mail.SendEmailAsync(email, $"WeKaza · Resposta ao pedido {ticket.Id}",
            $"<p>{WebUtility.HtmlEncode(body).Replace("\n", "<br>")}</p>",
            new EmailSendOptions(BypassUserNotificationPreferences: true));
    }
}
