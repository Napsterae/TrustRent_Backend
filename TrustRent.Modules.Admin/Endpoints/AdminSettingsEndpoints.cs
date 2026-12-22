using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System.Security.Claims;
using System.Text.Json;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;

namespace TrustRent.Modules.Admin.Endpoints;

public static class AdminSettingsEndpoints
{
    private static Guid GetAdminId(HttpContext ctx) =>
        Guid.Parse(ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? ctx.User.FindFirst("sub")!.Value);

    public record UpsertSettingRequest(string Key, string? Value, string? Category, string? Description, string? ValueType);
    public record UpdateDiscoveryRequest(DiscoveryPolicy? Policy, string? Reason);
    public record UpdateImagePreparationRequest(ImagePreparationPolicy? Policy, string? Reason);
    public record UpdateTrustRequest(TrustPolicy? Policy, string? Reason);
    public record UpsertFeatureFlagRequest(string Key, bool Enabled, int RolloutPercent, string? Description);

    public static void MapAdminSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var s = app.MapGroup("/api/admin/settings");

        app.MapGet("/api/image-preparation", async (AdminDbContext db, HttpContext ctx, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            return Results.Ok(await ImagePreparationPolicy.LoadAsync(db, ct));
        }).RequireAuthorization();

        s.MapGet("/image-preparation", async (AdminDbContext db, CancellationToken ct) =>
            Results.Ok(await ImagePreparationPolicy.LoadAsync(db, ct)))
            .RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsRead));

        s.MapPut("/image-preparation", async (UpdateImagePreparationRequest req, AdminDbContext db,
            IAuditLogService audit, HttpContext ctx, CancellationToken ct) =>
        {
            if (req.Policy?.Valid() != true || string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Length > 500)
                return Results.BadRequest(new { error = "Verifique os limites das fotografias e indique o motivo da alteração." });
            var setting = await db.PlatformSettings.SingleOrDefaultAsync(p => p.Key == ImagePreparationPolicy.Key, ct);
            var before = setting?.Value;
            if (setting == null)
            {
                setting = new PlatformSetting { Key = ImagePreparationPolicy.Key, Category = "media", ValueType = "json" };
                db.PlatformSettings.Add(setting);
            }
            setting.Value = JsonSerializer.Serialize(req.Policy);
            setting.UpdatedAt = DateTime.UtcNow;
            setting.UpdatedByAdminId = GetAdminId(ctx);
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(GetAdminId(ctx), "images.settings", "PlatformSetting", ImagePreparationPolicy.Key,
                before, setting.Value, req.Reason.Trim(), ctx);
            return Results.Ok(req.Policy);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsEdit));

        s.MapGet("/discovery/summary", async (CatalogDbContext catalog, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var day = now.AddDays(-1);
            var active = catalog.SavedSearches.Where(s => s.ExpiresAt > now);
            return Results.Ok(new
            {
                Homes = await catalog.SavedHomes.CountAsync(ct),
                Unavailable = await catalog.SavedHomes.CountAsync(s => s.UnavailableSince != null, ct),
                Searches = await active.CountAsync(ct),
                Subscribed = await active.CountAsync(s => s.Frequency != "off" && s.PausedAt == null, ct),
                Paused = await active.CountAsync(s => s.PausedAt != null, ct),
                Sent = await catalog.DiscoveryPreferences.CountAsync(p => p.LastDigestAt >= day, ct),
                Failures = await catalog.DiscoveryPreferences.CountAsync(p => p.LastFailureAt >= day, ct),
                LastSent = await catalog.DiscoveryPreferences.MaxAsync(p => p.LastDigestAt, ct)
            });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsRead));

        s.MapGet("/discovery", async (AdminDbContext db) => Results.Ok(await DiscoveryPolicy.LoadAsync(db)))
            .RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsRead));

        s.MapPut("/discovery", async (UpdateDiscoveryRequest req, AdminDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            if (req.Policy == null || string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Length > 500)
                return Results.BadRequest(new { error = "Indique a configuração e o motivo da alteração." });
            if (!req.Policy.Valid()) return Results.BadRequest(new { error = "Verifique os limites de interesse e alertas." });
            var setting = await db.PlatformSettings.SingleOrDefaultAsync(p => p.Key == DiscoveryPolicy.Key);
            var before = setting?.Value;
            if (setting == null)
            {
                setting = new PlatformSetting { Key = DiscoveryPolicy.Key, Category = "discovery", ValueType = "json" };
                db.PlatformSettings.Add(setting);
            }
            setting.Value = JsonSerializer.Serialize(req.Policy);
            setting.UpdatedAt = DateTime.UtcNow;
            setting.UpdatedByAdminId = GetAdminId(ctx);
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "discovery.settings", "PlatformSetting", DiscoveryPolicy.Key,
                before, setting.Value, req.Reason.Trim(), ctx);
            return Results.Ok(req.Policy);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsEdit));

        s.MapGet("/trust", async (AdminDbContext db) => Results.Ok(await TrustPolicy.LoadAsync(db)))
            .RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsRead));

        s.MapPut("/trust", async (IConfiguration config, UpdateTrustRequest req, AdminDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            if (req.Policy == null || string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Length > 500)
                return Results.BadRequest(new { error = "Indique a configuração e o motivo da alteração." });
            if (req.Policy.Validate() is string error) return Results.BadRequest(new { error });
            if (req.Policy.ApplicationDocuments && (config["Storage:Provider"] != "S3" ||
                string.IsNullOrWhiteSpace(config["Documents:ScannerHost"])))
                return Results.BadRequest(new { error = "Configure o armazenamento e o serviço de análise de PDF antes de ativar a partilha." });
            var setting = await db.PlatformSettings.SingleOrDefaultAsync(p => p.Key == TrustPolicy.Key);
            var before = setting?.Value;
            if (setting == null)
            {
                setting = new PlatformSetting { Key = TrustPolicy.Key, Category = "trust", ValueType = "json" };
                db.PlatformSettings.Add(setting);
            }
            setting.Value = JsonSerializer.Serialize(req.Policy);
            setting.UpdatedAt = DateTime.UtcNow;
            setting.UpdatedByAdminId = GetAdminId(ctx);
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "trust.settings", "PlatformSetting", TrustPolicy.Key,
                before, setting.Value, req.Reason.Trim(), ctx);
            return Results.Ok(req.Policy);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsEdit));

        s.MapGet("/", async (AdminDbContext db) =>
        {
            var items = await db.PlatformSettings.Where(x => x.Key != ImagePreparationPolicy.Key)
                .OrderBy(x => x.Category).ThenBy(x => x.Key).AsNoTracking().ToListAsync();
            return Results.Ok(items);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsRead));

        s.MapPut("/", async ([FromBody] UpsertSettingRequest req, AdminDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(req.Key)) return Results.BadRequest(new { error = "Key obrigatória." });
            if (string.Equals(req.Key.Trim(), ImagePreparationPolicy.Key, StringComparison.OrdinalIgnoreCase)) return Results.BadRequest(new { error = "Utilize a área de fotografias." });
            if (string.Equals(req.Key.Trim(), DiscoveryPolicy.Key, StringComparison.OrdinalIgnoreCase)) return Results.BadRequest(new { error = "Utilize a área de interesse e alertas." });
            if (req.Key == TrustPolicy.Key) return Results.BadRequest(new { error = "Utilize a área de confiança e documentos." });
            var existing = await db.PlatformSettings.FirstOrDefaultAsync(x => x.Key == req.Key);
            string? before = existing is null ? null : JsonSerializer.Serialize(existing);
            if (existing is null)
            {
                existing = new PlatformSetting { Key = req.Key };
                db.PlatformSettings.Add(existing);
            }
            existing.Value = req.Value;
            existing.Category = req.Category;
            existing.Description = req.Description;
            existing.ValueType = string.IsNullOrWhiteSpace(req.ValueType) ? "string" : req.ValueType!;
            existing.UpdatedAt = DateTime.UtcNow;
            existing.UpdatedByAdminId = GetAdminId(ctx);
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "settings.upsert", "PlatformSetting", existing.Key, before, JsonSerializer.Serialize(existing), null, ctx);
            return Results.Ok(existing);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsEdit));

        s.MapDelete("/{key}", async (string key, AdminDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            if (string.Equals(key.Trim(), ImagePreparationPolicy.Key, StringComparison.OrdinalIgnoreCase)) return Results.BadRequest(new { error = "Utilize a área de fotografias." });
            if (string.Equals(key.Trim(), DiscoveryPolicy.Key, StringComparison.OrdinalIgnoreCase)) return Results.BadRequest(new { error = "Utilize a área de interesse e alertas." });
            if (key == TrustPolicy.Key) return Results.BadRequest(new { error = "Utilize a área de confiança e documentos." });
            var existing = await db.PlatformSettings.FirstOrDefaultAsync(x => x.Key == key);
            if (existing is null) return Results.NotFound();
            db.PlatformSettings.Remove(existing);
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "settings.delete", "PlatformSetting", key, JsonSerializer.Serialize(existing), null, null, ctx);
            return Results.NoContent();
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsEdit));

        var f = app.MapGroup("/api/admin/feature-flags");

        f.MapGet("/", async (AdminDbContext db) =>
        {
            var items = await db.FeatureFlags.OrderBy(x => x.Key).AsNoTracking().ToListAsync();
            return Results.Ok(items);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsRead));

        f.MapPut("/", async ([FromBody] UpsertFeatureFlagRequest req, AdminDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(req.Key)) return Results.BadRequest(new { error = "Key obrigatória." });
            if (req.RolloutPercent < 0 || req.RolloutPercent > 100) return Results.BadRequest(new { error = "RolloutPercent entre 0 e 100." });
            var existing = await db.FeatureFlags.FirstOrDefaultAsync(x => x.Key == req.Key);
            string? before = existing is null ? null : JsonSerializer.Serialize(existing);
            if (existing is null)
            {
                existing = new FeatureFlag { Key = req.Key };
                db.FeatureFlags.Add(existing);
            }
            existing.Enabled = req.Enabled;
            existing.RolloutPercent = req.RolloutPercent;
            existing.Description = req.Description;
            existing.UpdatedAt = DateTime.UtcNow;
            existing.UpdatedByAdminId = GetAdminId(ctx);
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "feature-flag.upsert", "FeatureFlag", existing.Key, before, JsonSerializer.Serialize(existing), null, ctx);
            return Results.Ok(existing);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsFeatureFlags));

        f.MapDelete("/{key}", async (string key, AdminDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            var existing = await db.FeatureFlags.FirstOrDefaultAsync(x => x.Key == key);
            if (existing is null) return Results.NotFound();
            db.FeatureFlags.Remove(existing);
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "feature-flag.delete", "FeatureFlag", key, JsonSerializer.Serialize(existing), null, null, ctx);
            return Results.NoContent();
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsFeatureFlags));
    }
}
