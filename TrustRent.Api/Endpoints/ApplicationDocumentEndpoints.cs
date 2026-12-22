using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using System.Security.Claims;
using TrustRent.Api.Services;
using TrustRent.Modules.Leasing.Storage;

namespace TrustRent.Api.Endpoints;

public static class ApplicationDocumentEndpoints
{
    public sealed record ReceiptInput(string? Version, bool Confirm);

    public static void MapApplicationDocuments(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/applications/{id:guid}/documents").RequireAuthorization();
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "private, no-store";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor) || actor == Guid.Empty)
                return Results.Unauthorized();
            if (HttpMethods.IsPost(http.Request.Method) && http.Request.Headers["X-WeKaza-Document"] != "1")
                return Results.BadRequest();
            var service = http.RequestServices.GetService<ApplicationDocuments>();
            if (service == null) return HttpMethods.IsGet(http.Request.Method) && !http.Request.RouteValues.ContainsKey("file")
                ? Results.NoContent() : Results.NotFound();
            try { return await next(context); }
            catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException)
            { return Results.NotFound(); }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (DbUpdateException) { return Results.Conflict(new { error = "A candidatura mudou. Atualiza a página." }); }
            catch (RoomConflictException ex)
            { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested)
            {
                http.RequestServices.GetRequiredService<ILogger<ApplicationDocuments>>()
                    .LogWarning("Document operation failed ({Failure})", ex.GetType().Name);
                return Results.Json(new { error = "Não foi possível verificar o documento. Tenta novamente mais tarde." }, statusCode: 503);
            }
        });

        group.MapGet("/", async (Guid id, HttpContext ctx, CancellationToken ct) =>
        {
            var view = await Room(ctx).DescribeAsync(id, Actor(ctx), ct);
            return view == null ? Results.NoContent() : Results.Ok(view);
        });

        group.MapPost("/{category}", async (Guid id, string category, Guid? previous, HttpContext ctx,
            IApplicationPdfScanner scanner, CancellationToken ct) =>
        {
            if (!Enum.TryParse<Purpose>(category, out var kind) || kind.ToString() != category) return Results.NotFound();
            var room = Room(ctx);
            var limit = await room.LimitAsync(id, Actor(ctx), kind, ct);
            var pdf = await ParsePdfAsync(ctx.Request, limit, ct);
            var fileId = await room.PublishAsync(id, Actor(ctx), kind, pdf, previous, scanner, ct);
            return Results.Ok(new { fileId });
        }).RequireRateLimiting("application-documents");

        group.MapGet("/{file:guid}", async (Guid id, Guid file, bool? download, HttpContext ctx, CancellationToken ct) =>
        {
            var pdf = await Room(ctx).OpenAsync(id, file, Actor(ctx), download == true, ct);
            ctx.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
            return Results.File(pdf, "application/pdf", download == true ? "documento.pdf" : null);
        });

        group.MapPost("/{file:guid}/receipt", async (Guid id, Guid file, ReceiptInput input, HttpContext ctx, CancellationToken ct) =>
        {
            if (!input.Confirm || input.Version != ApplicationDocuments.StatementVersion) return Results.BadRequest();
            await Room(ctx).ConfirmAsync(id, file, Actor(ctx), input.Version, ct);
            return Results.NoContent();
        });
    }

    private static ApplicationDocuments Room(HttpContext ctx) => ctx.RequestServices.GetRequiredService<ApplicationDocuments>();
    private static Guid Actor(HttpContext ctx) => Guid.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    // Keep an untrusted upload in bounded memory until the private scanner accepts it.
    internal static async Task<byte[]> ParsePdfAsync(HttpRequest request, int limit, CancellationToken ct)
    {
        const string message = "Envia apenas um ficheiro PDF dentro do limite indicado.";
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
            !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
            HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 and <= 100 } boundary ||
            request.ContentLength > limit + 65536) throw new InvalidDataException(message);
        try
        {
            var reader = new MultipartReader(boundary, request.Body) { BodyLengthLimit = limit, HeadersLengthLimit = 8192 };
            var section = await reader.ReadNextSectionAsync(ct);
            if (section == null || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                HeaderUtilities.RemoveQuotes(disposition.Name).Value != "file" ||
                !string.Equals(section.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            using var buffer = new MemoryStream();
            await section.Body.CopyToAsync(buffer, ct);
            if (buffer.Length == 0 || await reader.ReadNextSectionAsync(ct) != null) throw new InvalidDataException();
            return buffer.ToArray();
        }
        catch (IOException) { throw new InvalidDataException(message); }
        catch (InvalidDataException) { throw new InvalidDataException(message); }
    }
}
