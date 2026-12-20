using System.Net.Mail;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;
using TrustRent.Shared.Validation;

namespace TrustRent.Api.Endpoints;

public static class OwnerMandateEndpoints
{
    public record Invite(string Name, string Nif, string Email);
    public record Guest(string Token, string? Code, string? Session, SigningAcceptance? Consent);

    public static void MapOwnerMandates(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/owner-mandates").AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "private, no-store";
            try { return await next(ctx); }
            catch (CryptographicException) { return Results.NotFound(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { error = "Os dados mudaram. Atualiza a página." }); }
            catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        var owners = group.MapGroup("/{propertyId:guid}").RequireAuthorization();
        owners.MapGet("/", async (Guid propertyId, ClaimsPrincipal user, CatalogDbContext db) =>
        {
            var p = await Own(db, user, propertyId);
            var records = await db.OwnerMandates.Where(x => x.PropertyId == p.Id && x.ManagerId == p.LandlordId)
                .OrderByDescending(x => x.IssuedAt).ToListAsync();
            return Results.Ok(new
            {
                p.AdditionalOwners, p.AuthorityComplete,
                Items = records.Select(x => new
                {
                    x.Id, x.Name, x.InviteUntil, x.SignedAt, x.ClosedBy,
                    Current = x.Current(p.AuthorityRevision, DateTime.UtcNow),
                    CanRefresh = x.EnvelopeId != null && x.SignedAt == null
                })
            });
        });
        owners.MapPost("/", Create).RequireRateLimiting("application-documents");
        owners.MapPost("/{id:guid}/{action}", Manage).RequireRateLimiting("application-documents");
        group.MapPost("/guest/{action}", Participate).AllowAnonymous().RequireRateLimiting("verify-document");
    }

    private static async Task<Property> Own(CatalogDbContext db, ClaimsPrincipal user, Guid id)
    {
        if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var actor))
            throw new KeyNotFoundException();
        return await db.Properties.Include(x => x.AcceptedPeriodicities)
            .SingleOrDefaultAsync(x => x.Id == id && x.LandlordId == actor) ?? throw new KeyNotFoundException();
    }

    internal static async Task Save(CatalogDbContext db, Property p)
    {
        await db.OwnerMandates.Where(x => x.PropertyId == p.Id && x.Revision == p.AuthorityRevision).LoadAsync();
        OwnerAuthority.Recount(p, db.OwnerMandates.Local, DateTime.UtcNow);
        await db.SaveChangesAsync();
    }

    private static IDataProtector Links(IDataProtectionProvider keys) => keys.CreateProtector("property-owner-link-v1");
    private static ITimeLimitedDataProtector Sessions(IDataProtectionProvider keys, OwnerMandate record) =>
        keys.CreateProtector("property-owner-session-v1", record.Id.ToString(), record.TermsHash).ToTimeLimitedDataProtector();

    private static async Task<IResult> Send(HttpContext ctx, OwnerMandate record)
    {
        var services = ctx.RequestServices;
        var cfg = services.GetRequiredService<IConfiguration>();
        var dev = services.GetRequiredService<IWebHostEnvironment>().IsDevelopment();
        var origin = cfg["Frontend:BaseUrl"] ?? cfg["App:FrontendBaseUrl"] ?? (dev ? "http://localhost:5173" : null);
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var web) || web.UserInfo != "" ||
            !(web.Scheme == "https" || dev && web.IsLoopback && web.Scheme == "http"))
            return Results.Problem("Endereço da plataforma em falta.");
        var token = Links(services.GetRequiredService<IDataProtectionProvider>()).Protect(record.Id.ToString());
        var url = new Uri(web, "/autorizar-imovel#" + token).AbsoluteUri;
        await services.GetRequiredService<IEmailService>().SendEmailAsync(record.Email,
            "WeKaza · Pedido de autorização de arrendamento",
            $"<p>Foi indicado como comproprietário de um imóvel. Pode consultar e recusar o pedido ou assinar até {record.InviteUntil:dd/MM/yyyy} (UTC).</p>" +
            $"<p><a href='{System.Net.WebUtility.HtmlEncode(url)}'>Consultar autorização</a></p>" +
            "<p>Use o código enviado para este e-mail. Não partilhe a ligação. Guarde-a para consultar ou retirar a autorização após a assinatura. Se não reconhece o pedido, contacte o apoio.</p>",
            new EmailSendOptions(BypassUserNotificationPreferences: true));
        return Results.Ok();
    }

    private static async Task<IResult> Create(Guid propertyId, Invite input, ClaimsPrincipal user, CatalogDbContext db,
        IUserService users, OwnerSigning signing, HttpContext ctx, IConfiguration cfg, IWebHostEnvironment env)
    {
        var p = await Own(db, user, propertyId);
        if (!env.IsDevelopment() && !cfg.GetValue<bool>("OwnerMandates:Enabled"))
            return Results.BadRequest(new { error = "A emissão de autorizações ainda não está disponível." });
        var manager = await users.GetProfileAsync(p.LandlordId);
        if (manager?.IsIdentityVerified != true || MarketplaceAccess.Restricted(manager) ||
            !NifValidator.IsValid(manager.Nif) || string.IsNullOrWhiteSpace(manager.Name) ||
            p.OwnershipVerificationStatus == OwnershipVerificationStatus.Mismatch)
            throw new InvalidOperationException("Confirma a identidade e os dados de titularidade antes de convidar.");
        if (p.AdditionalOwners < 1 || p.AuthorityRevision == Guid.Empty || p.Price <= 0 ||
            string.IsNullOrWhiteSpace(p.Street) || string.IsNullOrWhiteSpace(p.MatrixArticle) ||
            p.LeaseRegime is null or LeaseRegime.OpenEnded || p.AcceptedPeriodicities.Count == 0 ||
            p.AcceptedPeriodicities.Any(x => x.DurationMonths is < 1 or > 72))
            throw new InvalidOperationException("Guarda o número de titulares, morada, artigo matricial, renda, regime e prazos certos até seis anos antes de convidar.");
        var name = input.Name?.Trim();
        var nif = NifValidator.Normalize(input.Nif);
        if (name is not { Length: >= 3 and <= 120 } || name.Any(char.IsControl) ||
            nif == null || !NifValidator.IsValid(nif) || nif == NifValidator.Normalize(manager.Nif) ||
            input.Email is not { Length: <= 254 } || !MailAddress.TryCreate(input.Email.Trim(), out var email) ||
            email.Address != input.Email.Trim() || email.Address.Equals(manager.Email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Indica o nome, NIF e e-mail próprio de outro titular.");
        if (!OwnerAuthority.MatchesHolder(p, nif) || p.ExpectedHolderIndexes != null &&
            p.ExpectedHolderIndexes.Split(',').Length != p.AdditionalOwners)
            throw new InvalidOperationException("Os titulares não coincidem com o documento. Revê os dados ou pede apoio.");
        var now = DateTime.UtcNow;
        var current = await db.OwnerMandates.Where(x => x.PropertyId == p.Id && x.Revision == p.AuthorityRevision &&
            x.ClosedAt == null && (x.SignedAt != null || x.InviteUntil > now)).ToListAsync();
        if (current.Count >= p.AdditionalOwners || current.Any(x => x.Nif == nif ||
            x.Email.Equals(email.Address, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Confirma os convites existentes e o número de titulares.");
        var record = new OwnerMandate
        {
            PropertyId = p.Id, ManagerId = p.LandlordId, Revision = p.AuthorityRevision,
            Name = name, Nif = nif, Email = email.Address, IssuedAt = now, InviteUntil = now.AddDays(14)
        };
        var address = $"{p.Street} {p.DoorNumber} {p.Floor}, {p.PostalCode} {p.Parish}, {p.Municipality} · Artigo {p.MatrixArticle} {p.PropertyFraction}";
        var durations = string.Join(", ", p.AcceptedPeriodicities.Select(x => x.DurationMonths).Order());
        var regime = p.LeaseRegime == LeaseRegime.NonPermanentHousing ? "Habitação não permanente · " + p.NonPermanentReason : "Habitação permanente";
        var renew = p.AllowsRenewal && p.LeaseRegime != LeaseRegime.NonPermanentHousing ? "sim" : "não";
        var terms = FormattableString.Invariant($"{regime}. Prazos (meses) · {durations}. Renovação · {renew}. Renda mensal {p.Price:F2} EUR. Caução {p.Deposit ?? 0:F2} EUR. Rendas antecipadas adicionais · {p.AdvanceRentMonths}. ") +
            $"Condomínio · {p.CondominiumFeesPaidBy}. Água · {p.WaterPaidBy}. Eletricidade · {p.ElectricityPaidBy}. Gás · {p.GasPaidBy}. " +
            (p.HasOfficialContract ? "Com minuta da WeKaza." : "Gestão sem minuta da WeKaza. Esta autorização não substitui o contrato.");
        await signing.PrepareAsync(record, $"{manager.Name}, NIF {manager.Nif}", address, terms);
        db.OwnerMandates.Add(record);
        await Save(db, p);
        return await Send(ctx, record);
    }

    private static async Task<IResult> Download(OwnerMandate record, OwnerSigning signing) =>
        Results.File(await signing.ReadAsync(record, record.SignedAt != null), "application/pdf", $"autorizacao-{record.Id}.pdf");

    private static void Close(OwnerMandate record, Property p, string actor)
    {
        record.ClosedAt = DateTime.UtcNow;
        record.ClosedBy = actor;
        // A changed signed roster requires a new reference. Preserve every prior original and signed copy.
        if (record.SignedAt != null) p.AuthorityRevision = Guid.NewGuid();
    }

    private static async Task<IResult> Manage(Guid propertyId, Guid id, string action, ClaimsPrincipal user,
        CatalogDbContext db, OwnerSigning signing, HttpContext ctx)
    {
        var p = await Own(db, user, propertyId);
        var record = await db.OwnerMandates.SingleOrDefaultAsync(x => x.PropertyId == p.Id &&
            x.Id == id && x.ManagerId == p.LandlordId) ?? throw new KeyNotFoundException();
        if (action == "pdf") return await Download(record, signing);
        if (!record.Current(p.AuthorityRevision, DateTime.UtcNow)) return Results.NotFound();
        switch (action)
        {
            case "resend" when record.SignedAt == null: return await Send(ctx, record);
            case "close": Close(record, p, "Manager"); break;
            case "refresh": await signing.RefreshAsync(record); break;
            default: return Results.NotFound();
        }
        await Save(db, p);
        return Results.Ok();
    }

    private static async Task<IResult> Participate(string action, Guest guest, CatalogDbContext db,
        IDataProtectionProvider keys, DocumentSigningPinService pins, OwnerSigning signing)
    {
        if (guest.Token is not { Length: > 0 and < 1024 } ||
            !Guid.TryParse(Links(keys).Unprotect(guest.Token), out var id)) return Results.NotFound();
        await using var tx = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync() : null;
        if (tx != null)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({BitConverter.ToInt64(id.ToByteArray())})");
        var record = await db.OwnerMandates.SingleOrDefaultAsync(x => x.Id == id) ?? throw new KeyNotFoundException();
        var p = await db.Properties.SingleAsync(x => x.Id == record.PropertyId);
        var current = p.LandlordId == record.ManagerId && record.Current(p.AuthorityRevision, DateTime.UtcNow);
        if (!current && record.SignedAt == null) return Results.NotFound();
        if (action == "pin")
        {
            await pins.RequestGuestPinAsync(id, record.Email, id);
            return Results.Ok();
        }
        var sessions = Sessions(keys, record);
        if (action == "verify")
        {
            if (string.IsNullOrWhiteSpace(guest.Code) || !await pins.VerifyPinAsync(id, id, guest.Code.Trim()))
                return Results.BadRequest(new { error = "Código incorreto ou expirado." });
            return Results.Ok(new
            {
                Session = sessions.Protect("review", TimeSpan.FromMinutes(30)),
                record.TermsHash, record.SignedAt, Current = current,
                OwnerSigning.Version, OwnerSigning.Convention
            });
        }
        if (guest.Session is not { Length: > 0 and < 1024 } || sessions.Unprotect(guest.Session) != "review")
            return Results.NotFound();
        if (action == "pdf") return await Download(record, signing);
        if (!current) return Results.NotFound();
        string? url = null;
        switch (action)
        {
            case "close": Close(record, p, "Holder"); break;
            case "open" when guest.Consent != null:
                if (record.EnvelopeId != null) await signing.RefreshAsync(record);
                if (record.SignedAt == null && record.ClosedAt == null)
                    url = await signing.OpenAsync(record, guest.Consent);
                break;
            case "refresh": await signing.RefreshAsync(record); break;
            default: return Results.NotFound();
        }
        await Save(db, p);
        if (tx != null) await tx.CommitAsync();
        return Results.Ok(new { SigningUrl = url, record.SignedAt, Current = record.ClosedAt == null });
    }
}

public sealed class OwnerSigningEvents(CatalogDbContext db, OwnerSigning signing) : IOwnerSigningEvents
{
    public async Task<bool> HandleAsync(string envelope)
    {
        var record = await db.OwnerMandates.SingleOrDefaultAsync(x => x.EnvelopeId == envelope);
        if (record == null) return false;
        if (record.ClosedAt != null || record.SignedAt != null) return true;
        var property = await db.Properties.SingleAsync(x => x.Id == record.PropertyId);
        await signing.RefreshAsync(record);
        if (record.SignedAt != null || record.ClosedAt != null)
            await OwnerMandateEndpoints.Save(db, property);
        return true;
    }
}
