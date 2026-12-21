using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using TrustRent.Api.Services;

namespace TrustRent.Api.Endpoints;

public static partial class DiscoveryEndpoints
{
    private static Guid Actor(HttpContext context) => Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public static void MapDiscovery(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/discovery").RequireAuthorization();
        group.AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "private, no-store";
            try { return await next(ctx); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { error = "Os dados mudaram. Atualiza a página." }); }
        });
        group.MapGet("/cards", async ([Microsoft.AspNetCore.Mvc.FromQuery] Guid[] ids, HttpContext http, ListingDiscovery service, CancellationToken ct) =>
        {
            if (ids.Length > 100) return Results.BadRequest();
            var member = Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
                ? await service.MemberAsync(id, ct) : null;
            var policy = await service.PolicyAsync();
            return Results.Ok(new { favourites = policy.Favourites, searches = policy.Searches,
                cards = await service.CardsAsync(member, ids, policy, ct) });
        }).AllowAnonymous();
        group.MapGet("/homes", async (HttpContext http, ListingDiscovery service, CancellationToken ct) =>
        {
            var member = await service.MemberAsync(Actor(http), ct);
            if (member == null) return Results.Forbid();
            var policy = await service.PolicyAsync();
            return Results.Ok(new { policy.Favourites, policy.ActiveDays, policy.UnavailableDays,
                items = await service.BookmarksAsync(member.Id, policy, ct) });
        });
        group.MapPut("/homes/{id:guid}", async (Guid id, HttpContext http, ListingDiscovery service, CancellationToken ct) =>
        {
            var member = await service.MemberAsync(Actor(http), ct);
            if (member == null) return Results.Forbid();
            var policy = await service.PolicyAsync();
            if (!await service.SaveAsync(member, id, policy, ct))
                return Results.Conflict(new { error = "Já não é possível guardar este imóvel." });
            return Results.NoContent();
        });
        group.MapDelete("/homes/{id:guid}", async (Guid id, HttpContext http, ListingDiscovery service, CancellationToken ct) =>
        {
            await service.RemoveAsync(Actor(http), id, ct);
            return Results.NoContent();
        });
    }
}
