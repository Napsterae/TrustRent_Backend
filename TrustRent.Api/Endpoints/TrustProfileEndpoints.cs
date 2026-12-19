using System.Security.Claims;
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
        group.MapGet("/me/{role}", async (string role, HttpContext ctx, AdminDbContext admin, TrustProfileService profiles) =>
        {
            if (role is not ("landlord" or "tenant") || !Guid.TryParse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
                return Results.NotFound();
            var policy = await TrustPolicy.LoadAsync(admin);
            var now = DateTime.UtcNow;
            var summary = await profiles.BuildAsync(id, role == "landlord", policy, now);
            return summary == null ? Results.NotFound() : Results.Ok(new { summary, asOf = now });
        });
    }
}
