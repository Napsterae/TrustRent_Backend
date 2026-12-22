using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Text.Json;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Modules.Identity.Contracts.Interfaces;

namespace TrustRent.Modules.Admin.Endpoints;

public static class AdminTicketsReviewsEndpoints
{
    private static Guid GetAdminId(HttpContext ctx) =>
        Guid.Parse(ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? ctx.User.FindFirst("sub")!.Value);

    public record TicketStatusUpdate(string Status);
    public record ReviewModerationRequest(string? Status, string? Reason, int Version, bool OnReply, string? Action);

    public static void MapAdminTicketsReviewsEndpoints(this IEndpointRouteBuilder app)
    {
        // ===== Tickets de manutenção =====
        var tk = app.MapGroup("/api/admin/tickets/maintenance");

        tk.MapGet("/", async ([FromQuery] string? status, [FromQuery] int page, [FromQuery] int pageSize, LeasingDbContext db) =>
        {
            page = page < 1 ? 1 : page;
            pageSize = pageSize < 1 ? 25 : (pageSize > 200 ? 200 : pageSize);
            var q = db.Tickets.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<TicketStatus>(status, true, out var s))
                q = q.Where(t => t.Status == s);
            var total = await q.CountAsync();
            var items = await q.OrderByDescending(t => t.CreatedAt)
                .Skip((page - 1) * pageSize).Take(pageSize)
                .Select(t => new { t.Id, t.LeaseId, t.TenantId, t.LandlordId, t.Title, t.Priority, t.Status, t.CreatedAt, t.ResolvedAt, hasRepairPartner = t.AwardedInvitationId.HasValue })
                .ToListAsync();
            return Results.Ok(new { items, page, pageSize, totalCount = total });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.TicketsMaintenanceRead));

        tk.MapPost("/{id:guid}/status", async (Guid id, [FromBody] TicketStatusUpdate req, LeasingDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            if (!Enum.TryParse<TicketStatus>(req.Status, true, out var s))
                return Results.BadRequest(new { error = "Status inválido." });
            var t = await db.Tickets.FirstOrDefaultAsync(x => x.Id == id);
            if (t is null) return Results.NotFound();
            if (t.AwardedInvitationId.HasValue)
                return Results.Conflict(new { error = "O pedido tem uma intervenção adjudicada." });
            var before = JsonSerializer.Serialize(new { t.Status });
            t.Status = s;
            if (s == TicketStatus.Resolved || s == TicketStatus.Closed) t.ResolvedAt = DateTime.UtcNow;
            t.UpdatedAt = DateTime.UtcNow;
            await db.CloseRepairBidsAsync(t);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { error = "O pedido mudou. Atualiza antes de continuar." }); }
            await audit.WriteAsync(GetAdminId(ctx), "ticket.maintenance.update_status", "Ticket", id.ToString(), before, JsonSerializer.Serialize(new { t.Status }), null, ctx);
            return Results.NoContent();
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.TicketsMaintenanceIntervene));

        // ===== Reviews =====
        var rv = app.MapGroup("/api/admin/reviews");

        rv.MapGet("/", async (HttpContext ctx, [FromQuery] string? status, [FromQuery] int page, [FromQuery] int pageSize, LeasingDbContext db) =>
        {
            page = page < 1 ? 1 : page;
            pageSize = pageSize < 1 ? 25 : (pageSize > 200 ? 200 : pageSize);
            ctx.Response.Headers.CacheControl = "private, no-store";
            var q = db.Reviews.AsNoTracking().AsQueryable();
            if (status == "NeedsModeration") q = q.Where(r => r.NeedsModeration);
            if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<ReviewStatus>(status, true, out var s))
                q = q.Where(r => r.Status == s);
            var total = await q.CountAsync();
            var items = await q.OrderByDescending(r => r.NeedsModeration).ThenByDescending(r => r.CreatedAt).ThenBy(r => r.Id)
                .Skip((page - 1) * pageSize).Take(pageSize)
                .Select(r => new { r.Id, r.ReviewerId, r.ReviewedUserId, r.LeaseId,
                    Rating = r.Status == ReviewStatus.Published || r.Status == ReviewStatus.Hidden ? (int?)r.Rating : null,
                    Comment = r.Status == ReviewStatus.Published || r.Status == ReviewStatus.Hidden ? r.Comment : null,
                    r.Type, r.Status, r.CreatedAt, r.PublishedAt, r.NeedsModeration,
                    Reply = r.Status == ReviewStatus.Published || r.Status == ReviewStatus.Hidden ? r.Reply : null,
                    r.ReplyHidden, Actions = r.Actions.OrderBy(a => a.Sequence).Select(a => new
                        { a.Kind, a.OnReply, a.Text, a.At, a.Sequence }).ToList() })
                .ToListAsync();
            return Results.Ok(new { items, page, pageSize, totalCount = total });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.ReviewsRead));

        rv.MapPost("/{id:guid}/moderate", async (Guid id, [FromBody] ReviewModerationRequest req, LeasingDbContext db, ITrustScoreService scores, IAuditLogService audit, HttpContext ctx) =>
        {
            var action = req.Action ?? (req.Status switch { "Published" => "Restore", "Hidden" => "Hide", _ => "" });
            return await ChangeVisibilityAsync(id, action, req, db, scores, audit, ctx);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.ReviewsModerate));

        rv.MapDelete("/{id:guid}", async (Guid id, [FromBody] ReviewModerationRequest? req, LeasingDbContext db, ITrustScoreService scores, IAuditLogService audit, HttpContext ctx) =>
        {
            return await ChangeVisibilityAsync(id, "Hide", req, db, scores, audit, ctx);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.ReviewsDelete));
    }

    private static async Task<IResult> ChangeVisibilityAsync(Guid id, string action, ReviewModerationRequest? request,
        LeasingDbContext db, ITrustScoreService scores, IAuditLogService audit, HttpContext ctx)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > 500)
            return Results.BadRequest(new { error = "Indique o motivo da decisão (até 500 caracteres)." });
        var admin = GetAdminId(ctx);
        var command = new ReviewCommand(action, request.Reason, request.OnReply, request.Version);
        var error = await ReviewCases.ApplyAsync(db, scores, id, admin, command, moderator: true);
        if (error != null) return Results.Conflict(new { error });
        await audit.WriteAsync(admin, "review.moderate", "Review", id.ToString(),
            JsonSerializer.Serialize(new { request.Version }), JsonSerializer.Serialize(new { action, request.OnReply }),
            request.Reason.Trim(), ctx);
        return Results.NoContent();
    }
}
