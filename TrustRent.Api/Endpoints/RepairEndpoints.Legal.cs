using TrustRent.Api.Services;

namespace TrustRent.Api.Endpoints;

public static partial class RepairEndpoints
{
    private static void MapLegalWorkspace(this RouteGroupBuilder group)
    {
        group.MapPost("/legal-intake", async (LegalIntake input, HttpContext ctx, RepairPartners service, CancellationToken ct) =>
        {
            await service.SetIntakeAsync(Actor(ctx), input, ct);
            return Results.NoContent();
        });
        var cases = group.MapGroup("/legal-requests/{id:guid}/workspace");
        cases.MapGet("/", (Guid id, int? skip, HttpContext ctx, RepairPartners service, CancellationToken ct) =>
            service.WorkspaceAsync(id, Actor(ctx), skip ?? 0, ct));
        cases.MapPost("/", async (Guid id, LegalUpdate input, HttpContext ctx, RepairPartners service, CancellationToken ct) =>
        {
            await service.UpdateWorkspaceAsync(id, Actor(ctx), input, ct);
            return Results.NoContent();
        });
        // Use the existing bounded multipart path and the same scanner as repair documents.
        cases.MapPost("/repair-pdf", async (Guid id, Guid revision, HttpContext ctx, RepairPartners service,
            IApplicationPdfScanner scanner, CancellationToken ct) =>
        {
            if (ctx.Request.Headers["X-WeKaza-Document"] != "1") return Results.BadRequest();
            var label = Uri.UnescapeDataString(ctx.Request.Headers["X-Repair-Note"].ToString());
            await service.UploadLegalAsync(id, Actor(ctx), revision, label,
                () => ApplicationDocumentEndpoints.ParsePdfAsync(ctx.Request, 5 * 1024 * 1024, ct), scanner, ct);
            return Results.NoContent();
        }).RequireRateLimiting("application-documents");
        cases.MapGet("/files/{file:guid}", async (Guid id, Guid file, HttpContext ctx, RepairPartners service, CancellationToken ct) =>
        {
            var bytes = await service.DownloadLegalAsync(id, Actor(ctx), file, ct);
            ctx.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
            return Results.File(bytes, "application/pdf", "documento.pdf");
        });
    }
}
