using TrustRent.Modules.Admin.Contracts.DTOs;
using TrustRent.Modules.Admin.Contracts.Interfaces;

namespace TrustRent.Api.Services;

public sealed class StagingAccessRequestGuardMiddleware
{
    public const string PublicGatewayHeaderName = "X-TrustRent-Gateway";
    public const string PublicGatewayHeaderValue = "public-api";

    private readonly RequestDelegate _next;

    public StagingAccessRequestGuardMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, IWebHostEnvironment env, IStagingAccessCookieService cookieService)
    {
        if (!env.IsStaging() || !ShouldGuard(context.Request))
        {
            await _next(context);
            return;
        }

        var stagingAccessService = context.RequestServices.GetRequiredService<IStagingAccessService>();
        if (!await stagingAccessService.GetGateActiveAsync(context.RequestAborted))
        {
            await _next(context);
            return;
        }

        var session = cookieService.ReadSession(context);
        if (session is null)
        {
            cookieService.ClearCookie(context);
            await WriteDeniedResponseAsync(context);
            return;
        }

        var user = await stagingAccessService.GetActiveUserAsync(session.Username, context.RequestAborted);
        if (user is null)
        {
            cookieService.ClearCookie(context);
            await WriteDeniedResponseAsync(context);
            return;
        }

        context.Items[nameof(StagingAccessUserSessionDto)] = user;
        await _next(context);
    }

    private static bool ShouldGuard(HttpRequest request)
    {
        if (HttpMethods.IsOptions(request.Method)) return false;
        if (!request.Path.StartsWithSegments("/api")) return false;
        if (request.Path.StartsWithSegments("/api/staging-access")) return false;
        // Browser cookies are unavailable to Documenso. The POST handler verifies its own secret.
        if (HttpMethods.IsPost(request.Method) && request.Path == "/api/leases/signature-webhook/documenso") return false;
        if (request.Path.StartsWithSegments("/api/stripe/webhook")) return false;
        if (request.Headers.TryGetValue(PublicGatewayHeaderName, out var gatewayValues)
            && string.Equals(gatewayValues.ToString().Trim(), PublicGatewayHeaderValue, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    private static async Task WriteDeniedResponseAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new
        {
            error = "Acesso staging requerido.",
            code = "staging_access_required",
            requestId = context.TraceIdentifier,
        });
    }
}

public static class StagingAccessRequestGuardMiddlewareExtensions
{
    public static IApplicationBuilder UseStagingAccessRequestGuard(this IApplicationBuilder app)
    {
        return app.UseMiddleware<StagingAccessRequestGuardMiddleware>();
    }
}