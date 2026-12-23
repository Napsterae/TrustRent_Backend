using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TrustRent.Api.Services;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;

namespace TrustRent.Api.Endpoints;

public static partial class RepairEndpoints
{
    private static Guid Actor(HttpContext context) => Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? context.User.FindFirstValue("sub")!);

    private static async ValueTask<object?> Guard(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "private, no-store";
        try { return await next(context); }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (InvalidDataException) { return Results.BadRequest(new { error = "Não foi possível validar o PDF. Verifica o formato e o tamanho." }); }
        catch (IOException) { return Results.Json(new { error = "Verificação de documentos indisponível. Tenta novamente mais tarde." }, statusCode: 503); }
        catch (System.Net.Sockets.SocketException) { return Results.StatusCode(503); }
        catch (DbUpdateConcurrencyException) { return Results.Conflict(new { error = "O pedido mudou. Atualiza antes de continuar." }); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        { return Results.Conflict(new { error = "A ação já foi registada. Atualiza o pedido." }); }
        catch (RepairRuleException e) { return Results.Conflict(new { error = e.Message }); }
    }

    public static void MapRepairEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api").RequireAuthorization().AddEndpointFilter(Guard);
        group.MapLegalWorkspace();
        group.MapGet("/partner-capabilities", (IConfiguration configuration) =>
            Results.Ok(new { legal = configuration.GetValue<bool>("Partners:LegalEnabled") }));
        group.MapGet("/leases/{lease:guid}/legal-requests", (Guid lease, HttpContext ctx, RepairPartners service, CancellationToken ct) =>
            service.CasesAsync(lease, Actor(ctx), ct));
        group.MapPost("/leases/{lease:guid}/legal-requests", async (Guid lease, LegalInvitation input, HttpContext ctx,
            RepairPartners service, CancellationToken ct) =>
        {
            await service.InviteLawyerAsync(lease, Actor(ctx), input, ct);
            return Results.NoContent();
        }).RequireRateLimiting("application-documents");
        group.MapGet("/legal-requests/{id:guid}", (Guid id, HttpContext ctx, RepairPartners service, CancellationToken ct) =>
            service.LegalViewAsync(id, Actor(ctx), ct));
        group.MapPost("/legal-requests/{id:guid}/decision", async (Guid id, LegalDecision input, HttpContext ctx,
            RepairPartners service, CancellationToken ct) =>
        {
            await service.DecideLegalAsync(id, Actor(ctx), input, ct);
            return Results.NoContent();
        });
        group.MapGet("/legal-requests/{id:guid}/contract", async (Guid id, HttpContext ctx, RepairPartners service,
            ILeaseService leases, CancellationToken ct) =>
            Results.File(await service.LegalContractAsync(id, Actor(ctx), leases, ct), "application/pdf", "contrato.pdf"));
        group.MapGet("/repair-partners", (HttpContext ctx, RepairPartners service, CancellationToken ct) =>
            service.ProfileAsync(Actor(ctx), ct));
        group.MapPost("/repair-partners", async (PartnerApplication input, HttpContext ctx, RepairPartners service, CancellationToken ct) =>
        {
            await service.ApplyAsync(Actor(ctx), input, ct);
            return Results.NoContent();
        });
        group.MapGet("/tickets/{ticket:guid}/repairs", (Guid ticket, HttpContext ctx, RepairPartners service, CancellationToken ct) =>
            service.BoardAsync(ticket, Actor(ctx), ct));
        group.MapPost("/tickets/{ticket:guid}/repairs", async (Guid ticket, RepairSelection input, HttpContext ctx,
            RepairPartners service, CancellationToken ct) =>
        {
            await service.InviteAsync(ticket, Actor(ctx), input, ct);
            return Results.NoContent();
        });
        var jobs = group.MapGroup("/repair-jobs/{id:guid}");
        jobs.MapGet("/", (Guid id, HttpContext ctx, RepairPartners service, CancellationToken ct) =>
            service.PartnerViewAsync(id, Actor(ctx), ct));
        jobs.MapGet("/photos/{photo:guid}", async (Guid id, Guid photo, HttpContext ctx, RepairPartners service,
            IHttpClientFactory clients, IConfiguration config, CancellationToken ct) =>
        {
            var url = await service.PhotoSourceAsync(id, photo, Actor(ctx), ct);
            // Only fetch ticket images on the configured Cloudinary account. Never redirect to the original.
            var cloud = config["CloudinarySettings:CloudName"];
            if (string.IsNullOrWhiteSpace(cloud) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.Scheme != "https" || uri.Host != "res.cloudinary.com" || !uri.IsDefaultPort ||
                uri.UserInfo != "" || !uri.AbsolutePath.StartsWith($"/{cloud}/image/upload/", StringComparison.Ordinal) ||
                !uri.AbsolutePath.Contains("/TrustRent/tickets/", StringComparison.Ordinal))
                return Results.NotFound();
            try
            {
                using var client = clients.CreateClient("repair-photos");
                using var result = await client.GetAsync(uri, ct);
                if (!result.IsSuccessStatusCode) return Results.NotFound();
                await using var source = await result.Content.ReadAsStreamAsync(ct);
                var preview = await TrustRent.Shared.Services.ImageOptimizer.OptimizeAsync(source, 1280);
                try
                {
                    if (await service.PhotoSourceAsync(id, photo, Actor(ctx), ct) != url)
                        throw new UnauthorizedAccessException();
                    return Results.Stream(preview, "image/webp");
                }
                catch
                {
                    await preview.DisposeAsync();
                    throw;
                }
            }
            catch (InvalidDataException) { return Results.NotFound(); }
            catch (HttpRequestException) { return Results.StatusCode(502); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.StatusCode(504); }
        });
        jobs.MapPost("/decision", async (Guid id, RepairDecision input, HttpContext ctx, RepairPartners service, CancellationToken ct) =>
        {
            await service.DecideAsync(id, Actor(ctx), input, ct);
            return Results.NoContent();
        });
        jobs.MapPost("/repair-pdf", async (Guid id, RepairFileKind kind, decimal total, Guid? expected,
            HttpContext ctx, RepairPartners service, IApplicationPdfScanner scanner, CancellationToken ct) =>
        {
            if (ctx.Request.Headers["X-WeKaza-Document"] != "1") return Results.BadRequest();
            var note = Uri.UnescapeDataString(ctx.Request.Headers["X-Repair-Note"].ToString());
            await service.UploadAsync(id, Actor(ctx), kind, total, note, expected,
                () => ApplicationDocumentEndpoints.ParsePdfAsync(ctx.Request, 5 * 1024 * 1024, ct), scanner, ct);
            return Results.NoContent();
        }).RequireRateLimiting("application-documents");
        jobs.MapGet("/files/{file:guid}", async (Guid id, Guid file, HttpContext ctx, RepairPartners service, CancellationToken ct) =>
            Results.File(await service.DownloadAsync(id, file, Actor(ctx), ct), "application/pdf", "reparacao.pdf"));

        var admin = app.MapGroup("/api/admin/repair-partners").AddEndpointFilter(Guard);
        admin.MapGet("/", (RepairPartners service, CancellationToken ct) => service.ApplicationsAsync(ct))
            .RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.TicketsMaintenanceRead));
        admin.MapPost("/{id:guid}/review", async (Guid id, RepairReview input, HttpContext ctx,
            RepairPartners service, IAuditLogService audit, CancellationToken ct) =>
        {
            var result = await service.ReviewAsync(id, input, ct);
            await audit.WriteAsync(Actor(ctx), "repair.partner.review", "RepairPartner", id.ToString(),
                JsonSerializer.Serialize(new { status = result.Before.ToString() }),
                JsonSerializer.Serialize(new { status = result.After.ToString(), input.RegistrationChecked }), input.Note, ctx.Connection.RemoteIpAddress?.ToString(),
                ctx.Request.Headers.UserAgent.ToString(), ctx.TraceIdentifier, ct);
            return Results.NoContent();
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.TicketsMaintenanceIntervene));
    }
}
