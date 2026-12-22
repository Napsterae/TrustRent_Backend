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
            catch (InvalidDataException error) { return Results.BadRequest(new { error = error.Message }); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "Pesquisa indisponível ou expirada." }); }
            catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" })
            { return Results.Conflict(new { error = "Este registo já existe." }); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { error = "Os dados mudaram. Atualiza a página." }); }
        });
        group.MapGet("/cards", async ([Microsoft.AspNetCore.Mvc.FromQuery] Guid[] ids, HttpContext http, ListingDiscovery service, CancellationToken ct) =>
        {
            if (ids.Length > 100) return Results.BadRequest();
            var member = Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
                ? await service.MemberAsync(id, ct) : null;
            var policy = await service.PolicyAsync();
            return Results.Ok(new { favourites = policy.Favourites, searches = policy.Searches, policy.SearchDays,
                measure = policy.Statistics && member != null && await service.ConsentedAsync(member.Id, ct),
                cards = await service.CardsAsync(member, ids, policy, ct) });
        }).AllowAnonymous();
        group.MapGet("/searches", async (HttpContext http, ListingDiscovery service, SavedSearches searches, CancellationToken ct) =>
        {
            var member = await service.MemberAsync(Actor(http), ct);
            if (member == null) return Results.Forbid();
            var policy = await service.PolicyAsync();
            return Results.Ok(new { policy.Searches, policy.Digests, policy.SearchDays, policy.SearchLimit,
                member.EmailEnabled, items = await searches.ListAsync(member.Id, DateTime.UtcNow, ct) });
        });
        group.MapPost("/searches", async (SearchFilters filters, HttpContext http, ListingDiscovery service, SavedSearches searches, CancellationToken ct) =>
        {
            var member = await service.MemberAsync(Actor(http), ct);
            if (member == null) return Results.Forbid();
            var result = await searches.AddAsync(member, filters, await service.PolicyAsync(), DateTime.UtcNow, ct);
            return Results.Ok(new { result.Id, result.ExpiresAt });
        });
        group.MapPut("/searches/{id:guid}", async (Guid id, Guid revision, string action, HttpContext http,
            ListingDiscovery service, SavedSearches searches, CancellationToken ct) =>
        {
            var member = await service.MemberAsync(Actor(http), ct);
            if (member == null) return Results.Forbid();
            await searches.ChangeAsync(member, id, revision, action, await service.PolicyAsync(), DateTime.UtcNow, ct);
            return Results.NoContent();
        });
        group.MapGet("/statistics", async (HttpContext http, ListingDiscovery service, CancellationToken ct) =>
            Results.Ok(new { enabled = (await service.PolicyAsync()).Statistics, consent = await service.ConsentedAsync(Actor(http), ct) }));
        group.MapPut("/statistics", async (bool consent, HttpContext http, ListingDiscovery service, CancellationToken ct) =>
        {
            var id = Actor(http);
            if (consent && (!(await service.PolicyAsync()).Statistics || await service.MemberAsync(id, ct) == null))
                return Results.Forbid();
            await service.ConsentAsync(id, consent, ct);
            return Results.NoContent();
        });
        group.MapPost("/visit/{id:guid}", async (Guid id, HttpContext http, ListingDiscovery service, CancellationToken ct) =>
        {
            if (await service.MemberAsync(Actor(http), ct) is { } member)
                await service.VisitAsync(member, id, await service.PolicyAsync(), ct);
            return Results.NoContent();
        });
        group.MapGet("/performance/{id:guid}", async (Guid id, HttpContext http, ListingDiscovery service, CancellationToken ct) =>
        {
            var policy = await service.PolicyAsync();
            if (!policy.Statistics) return Results.NoContent();
            var result = await service.PerformanceAsync(Actor(http), id, policy, ct);
            return result == null ? Results.NotFound() : Results.Ok(result);
        });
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
