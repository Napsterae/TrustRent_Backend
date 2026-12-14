using Microsoft.AspNetCore.Mvc;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Contracts.DTOs;
using TrustRent.Modules.Admin.Contracts.Interfaces;

namespace TrustRent.Api.Endpoints;

public static class StagingAccessEndpoints
{
    public record StagingAccessLoginRequest(string Username, string Password);

    public record StagingAccessSessionResponse(
        bool AccessEnabled,
        bool HasAccess,
        bool SimulationsEnabled,
        bool HasConfiguredUsers,
        StagingAccessUserSessionDto? User
    );

    public static void MapStagingAccessEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/staging-access");

        group.MapGet("/session", async (HttpContext ctx, IWebHostEnvironment env, IStagingAccessService stagingAccessService, IStagingAccessCookieService cookieService) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            var simulationsEnabled = await ResolveSimulationsEnabledAsync(env, stagingAccessService, ctx.RequestAborted);
            if (!env.IsStaging())
            {
                return Results.Ok(new StagingAccessSessionResponse(false, true, simulationsEnabled, false, null));
            }

            var accessEnabled = await stagingAccessService.GetEnabledAsync(ctx.RequestAborted);
            var gateActive = await stagingAccessService.GetGateActiveAsync(ctx.RequestAborted);
            var hasConfiguredUsers = gateActive || (!accessEnabled && await TryHasConfiguredUsersAsync(stagingAccessService, ctx.RequestAborted));
            var session = cookieService.ReadSession(ctx);
            if (session is null)
            {
                if (gateActive)
                {
                    cookieService.ClearCookie(ctx);
                }
                return Results.Ok(new StagingAccessSessionResponse(accessEnabled, !gateActive, simulationsEnabled, hasConfiguredUsers, null));
            }

            var user = hasConfiguredUsers
                ? await stagingAccessService.GetActiveUserAsync(session.Username, ctx.RequestAborted)
                : null;
            if (user is null)
            {
                cookieService.ClearCookie(ctx);
                return Results.Ok(new StagingAccessSessionResponse(accessEnabled, !gateActive, simulationsEnabled, hasConfiguredUsers, null));
            }

            return Results.Ok(new StagingAccessSessionResponse(accessEnabled, true, simulationsEnabled, hasConfiguredUsers, user));
        });

        group.MapPost("/login", async ([FromBody] StagingAccessLoginRequest request, HttpContext ctx, IWebHostEnvironment env, IStagingAccessService stagingAccessService, IStagingAccessCookieService cookieService) =>
        {
            if (!env.IsStaging()) return Results.NotFound();

            var user = await stagingAccessService.ValidateCredentialsAsync(request.Username, request.Password, ctx.RequestAborted);
            if (user is null)
            {
                return Results.Json(new { error = "Credenciais inválidas." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            cookieService.AppendSession(ctx, user);

            var accessEnabled = await stagingAccessService.GetEnabledAsync(ctx.RequestAborted);
            return Results.Ok(new StagingAccessSessionResponse(
                accessEnabled,
                true,
                await ResolveSimulationsEnabledAsync(env, stagingAccessService, ctx.RequestAborted),
                true,
                user));
        }).RequireRateLimiting("auth");

        group.MapPost("/logout", (HttpContext ctx, IStagingAccessCookieService cookieService) =>
        {
            cookieService.ClearCookie(ctx);
            return Results.Ok(new { message = "Acesso staging terminado." });
        });
    }

    private static async Task<bool> TryHasConfiguredUsersAsync(IStagingAccessService stagingAccessService, CancellationToken ct)
    {
        try
        {
            return await stagingAccessService.CountActiveUsersAsync(ct) > 0;
        }
        catch (InvalidOperationException ex) when (ex.InnerException is System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static async Task<bool> ResolveSimulationsEnabledAsync(IWebHostEnvironment env, IStagingAccessService stagingAccessService, CancellationToken ct)
    {
        if (env.IsDevelopment()) return true;
        if (!env.IsStaging()) return false;
        return await stagingAccessService.GetSimulationOverrideAsync(ct) ?? true;
    }
}