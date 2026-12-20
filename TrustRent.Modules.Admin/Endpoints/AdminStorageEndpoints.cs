using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System.Security.Claims;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Storage;

namespace TrustRent.Modules.Admin.Endpoints;

public static class AdminStorageEndpoints
{
    public record HoldRequest(bool? Preserve, Guid Revision, string? Reason);

    public static void MapAdminStorageEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/admin/settings/storage")
            .RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsRead));

        group.MapGet("/", async (int? page, HttpContext ctx, LeasingDbContext db, AdminDbContext admin,
            IConfiguration configuration, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            if (page is < 1 or > 100000) return Results.BadRequest();
            var policy = await TrustPolicy.LoadAsync(admin);
            var active = db.Documents.AsNoTracking().Where(d => d.State != DocumentState.Removed);
            var now = DateTime.UtcNow;
            var old = now.AddHours(-1);
            var categories = await active.GroupBy(d => d.Purpose).Select(g => new
            {
                kind = g.Key, count = g.Count(), bytes = g.Sum(d => d.Size),
                failures = g.Count(d => d.FailedAt != null || (d.State == DocumentState.Writing && d.CreatedAt < old)),
                held = g.Count(d => d.Hold),
                overdue = g.Count(d => !d.Hold && (d.ExpiresAt <= now || d.RevokedAt != null)),
                oldestCheck = g.Min(d => d.VerifiedAt)
            }).ToListAsync(ct);
            var records = await active.Where(d => d.Slot != null && d.State == DocumentState.Ready)
                .OrderByDescending(d => d.Hold).ThenBy(d => d.ExpiresAt).ThenBy(d => d.Id).Skip(((page ?? 1) - 1) * 25)
                .Select(d => new { d.Id, d.Revision, d.Hold, d.ExpiresAt, d.RevokedAt }).Take(26).ToListAsync(ct);
            var local = await db.Leases.CountAsync(l => l.ContractFilePath != null &&
                !l.ContractFilePath.StartsWith("wk1/"), ct);
            var missing = await db.Leases.CountAsync(l => l.ContractGeneratedAt != null && l.ContractFilePath == null, ct);
            return Results.Ok(new
            {
                provider = configuration["Storage:Provider"] ?? "Local",
                limitGb = policy.StorageAlertGb,
                legacyReferences = local, missingReferences = missing,
                categories = categories.Select(row => new { purpose = row.kind.ToString(), row.count, row.bytes,
                    row.failures, row.held, row.overdue, row.oldestCheck }),
                records = records.Take(25), hasMore = records.Count > 25
            });
        });

        group.MapPut("/{id:guid}/hold", async (Guid id, HoldRequest request, HttpContext ctx,
            LeasingDbContext db, IAuditLogService audit, CancellationToken ct) =>
        {
            if (request.Preserve == null || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
                return Results.BadRequest(new { error = "Indique a ação e o motivo da alteração." });
            var file = await db.Documents.SingleOrDefaultAsync(d => d.Id == id && d.Slot != null, ct);
            if (file == null || file.Area != Container.Temporary) return Results.NotFound();
            if (file.State != DocumentState.Ready || file.Revision != request.Revision || file.Hold == request.Preserve)
                return Results.Conflict();
            var actor = Guid.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.User.FindFirstValue("sub")!);
            var before = file.Hold;
            file.Hold = request.Preserve.Value;
            file.Revision = Guid.NewGuid();
            try
            {
                await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
                await db.SaveChangesAsync(ct);
                await audit.WriteAsync(actor, "storage.hold", "TemporaryDocument", id.ToString(),
                    before ? "true" : "false", file.Hold ? "true" : "false", request.Reason.Trim(), ctx);
                if (tx != null) await tx.CommitAsync(ct);
            }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(); }
            return Results.NoContent();
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsEdit));
    }
}
