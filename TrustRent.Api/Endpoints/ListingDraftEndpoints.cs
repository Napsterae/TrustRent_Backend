using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Identity.Contracts.Interfaces;

namespace TrustRent.Api.Endpoints;

public static class ListingDraftEndpoints
{
    private static Guid Owner(HttpContext ctx) => Guid.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public static void MapListingDrafts(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/properties/drafts").RequireAuthorization();
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "private, no-store";
            if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out _)) return Results.Unauthorized();
            try { return await next(context); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "Rascunho indisponível ou expirado." }); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { error = "O rascunho mudou. Volta a abri-lo para veres a versão atual." }); }
            catch (JsonException) { return Results.BadRequest(new { error = "Formato de rascunho inválido." }); }
            catch (InvalidDataException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or OperationCanceledException)
            {
                return Results.Json(new { error = "Não foi possível verificar ou guardar os ficheiros. Tenta novamente." }, statusCode: 503);
            }
        });
        group.MapGet("/", async (HttpContext http, AdminDbContext admin, ListingDrafts service, ListingDraftFiles files, CancellationToken ct) =>
        {
            var policy = await TrustPolicy.LoadAsync(admin);
            return Results.Ok(new { days = policy.DraftInactivityDays, warningDays = policy.DraftWarningDays,
                attachments = files.Enabled, items = await service.ListAsync(Owner(http), DateTime.UtcNow, ct) });
        });
        group.MapGet("/{id:guid}", async (Guid id, HttpContext http, ListingDrafts service, CancellationToken ct) =>
            Results.Ok(await service.GetAsync(Owner(http), id, DateTime.UtcNow, ct)));
        group.MapGet("/{id:guid}/photos/{file:guid}", async (Guid id, Guid file, HttpContext http, ListingDrafts service, CancellationToken ct) =>
        {
            var photo = await service.PhotoAsync(Owner(http), id, file, ct);
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(photo.Bytes, photo.Mime);
        });
        group.MapPost("/", async (HttpContext http, AdminDbContext admin, ListingDrafts service, IUserService users, CancellationToken ct) =>
        {
            var owner = Owner(http);
            if (MarketplaceAccess.Restricted(await users.GetProfileAsync(owner))) return Results.Forbid();
            if (!http.Request.HasFormContentType || http.Request.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) != true) return Results.BadRequest();
            var form = await http.Request.ReadFormAsync(ct);
            Guid? id = null, revision = null;
            if (form.ContainsKey("id") || form.ContainsKey("revision"))
            {
                if (!Guid.TryParse(form["id"], out var draft) || !Guid.TryParse(form["revision"], out var version))
                    return Results.BadRequest();
                id = draft;
                revision = version;
            }
            return Results.Ok(await service.SaveAsync(owner, id, revision, form, await TrustPolicy.LoadAsync(admin), DateTime.UtcNow, ct));
        });
        group.MapDelete("/{id:guid}", async (Guid id, Guid revision, HttpContext http, ListingDrafts service, CancellationToken ct) =>
        {
            await service.DeleteAsync(Owner(http), id, revision, DateTime.UtcNow, ct);
            return Results.NoContent();
        });
    }
}
