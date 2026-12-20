using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;

namespace TrustRent.Api.Endpoints;

public static class TrustProfileEndpoints
{
    public static void MapTrustProfiles(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/trust").RequireAuthorization();
        group.AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "private, no-store";
            return await next(ctx);
        });
        group.MapGet("/applications/{id:guid}/{seat}", (Guid id, string seat, HttpContext ctx, TrustExchangeService exchanges) =>
            ExchangeAsync(id, seat, ctx, exchanges, null));
        group.MapPost("/applications/{id:guid}/{seat}", (Guid id, string seat, HttpContext ctx, TrustExchangeService exchanges, ExchangeCommand command) =>
            ExchangeAsync(id, seat, ctx, exchanges, command));
        group.MapGet("/me/{role}", async (string role, HttpContext ctx, AdminDbContext admin, TrustProfileService profiles) =>
        {
            if (role is not ("landlord" or "tenant") || !Guid.TryParse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
                return Results.NotFound();
            var policy = await TrustPolicy.LoadAsync(admin);
            if (ctx.Request.Query["statusOnly"] == "true")
                return policy.PrivateProfiles ? Results.Ok(new { state = "private" }) : Results.NoContent();
            var now = DateTime.UtcNow;
            var summary = await profiles.BuildAsync(id, role == "landlord", policy, now);
            if (summary == null) return Results.NoContent();
            var evidence = await profiles.EvidenceAsync(id, policy, now);
            return evidence == null ? Results.NoContent() : Results.Ok(new { summary, asOf = now, evidence });
        });
    }

    private static async Task<IResult> ExchangeAsync(Guid id, string seat, HttpContext ctx,
        TrustExchangeService exchanges, ExchangeCommand? command)
    {
        if (seat is not ("tenant" or "coTenant") ||
            !Guid.TryParse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.NotFound();
        try
        {
            var result = await exchanges.HandleAsync(id, actor, seat == "coTenant", command, DateTime.UtcNow,
                command == null && ctx.Request.Query["statusOnly"] == "true");
            if (result == null) return command == null ? Results.NoContent() : Results.NotFound();
            return Results.Ok(result);
        }
        catch (DbUpdateException)
        {
            return Results.Conflict(new { error = "A troca mudou. Volta a consultar a candidatura." });
        }
    }
}
