using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Text.Json;
using TrustRent.Modules.Admin;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Admin.Endpoints;

public static class AdminPropertiesEndpoints
{
    private static Guid GetAdminId(HttpContext ctx) =>
        Guid.Parse(ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? ctx.User.FindFirst("sub")!.Value);

    private static string NormalizeDigits(string? value) => new((value ?? string.Empty).Where(char.IsDigit).ToArray());

    public record ModerateRequest(string Status, string? Reason, Guid? DeclarationId = null,
        Guid? ModerationVersion = null, string? RejectionNotice = null); // approved|rejected|pending
    public record BlockRequest(string Reason);
    public record FeatureRequest(bool Featured);
    public record VerifyOwnershipRequest(string? Reason, int? AdditionalOwners = null);

    private static async Task<VerifyOwnershipRequest?> TryReadVerifyRequestAsync(HttpContext ctx)
    {
        if (ctx.Request.ContentLength == 0 || !ctx.Request.HasJsonContentType())
            return null;

        try
        {
            return await ctx.Request.ReadFromJsonAsync<VerifyOwnershipRequest>();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void MapAdminPropertiesEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/properties");

        g.MapGet("/", async ([FromQuery] string? q, [FromQuery] string? ownerQ, [FromQuery] string? status, [FromQuery] bool? blocked,
                              [FromQuery] string? ownershipStatus, [FromQuery] int page, [FromQuery] int pageSize, CatalogDbContext db, IdentityDbContext identityDb) =>
        {
            page = page < 1 ? 1 : page;
            pageSize = pageSize < 1 ? 25 : (pageSize > 200 ? 200 : pageSize);
            var query = db.Properties.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(q))
            {
                var like = $"%{q.Trim().ToLower()}%";
                query = query.Where(p => EF.Functions.ILike(p.Title, like) || EF.Functions.ILike(p.Municipality, like));
            }
            if (!string.IsNullOrWhiteSpace(ownerQ))
            {
                var ownerLike = $"%{ownerQ.Trim().ToLower()}%";
                var ownerDigits = NormalizeDigits(ownerQ);
                var matchingLandlordIds = await identityDb.Users
                    .AsNoTracking()
                    .Where(u => EF.Functions.ILike(u.Name, ownerLike)
                        || (!string.IsNullOrWhiteSpace(ownerDigits) && (u.Nif == ownerDigits || u.CitizenCardNumber == ownerDigits)))
                    .Select(u => u.Id)
                    .ToListAsync();

                query = query.Where(p => matchingLandlordIds.Contains(p.LandlordId));
            }
            if (status == "review")
                query = query.Where(p => p.ReviewRequestedAt != null &&
                    (p.ModerationStatus == "flagged" || p.ModerationStatus == "rejected"));
            else if (!string.IsNullOrWhiteSpace(status)) query = query.Where(p => p.ModerationStatus == status);
            if (blocked.HasValue) query = query.Where(p => p.IsBlocked == blocked.Value);
            if (!string.IsNullOrWhiteSpace(ownershipStatus) && Enum.TryParse<OwnershipVerificationStatus>(ownershipStatus, ignoreCase: true, out var parsedOwnershipStatus))
                query = query.Where(p => p.OwnershipVerificationStatus == parsedOwnershipStatus);
            var total = await query.CountAsync();
            var items = await query
                .OrderByDescending(p => p.CreatedAt)
                .Skip((page - 1) * pageSize).Take(pageSize)
                .Select(p => new
                {
                    p.Id, p.Title, p.LandlordId, p.Price, p.Municipality, p.District,
                    p.ModerationVersion, p.ReviewRequestedAt, p.ReviewNote,
                    p.RentDeclarationId, p.ModerationStatus, p.ModerationReason, p.IsBlocked, p.IsPublic, p.IsFeatured, p.CreatedAt,
                    p.OwnershipVerificationStatus, p.OwnershipVerifiedAt, p.OwnershipVerificationWarning
                })
                .ToListAsync();

            var landlordIds = items.Select(p => p.LandlordId).Distinct().ToList();
            var landlords = await identityDb.Users
                .AsNoTracking()
                .Where(u => landlordIds.Contains(u.Id))
                .Select(u => new { u.Id, u.Name, u.Nif })
                .ToDictionaryAsync(u => u.Id);

            return Results.Ok(new
            {
                items = items.Select(p => new
                {
                    p.Id,
                    p.Title,
                    p.LandlordId,
                    p.Price,
                    p.Municipality,
                    p.District,
                    p.ModerationStatus,
                    p.ModerationReason, p.ModerationVersion, p.ReviewRequestedAt, p.ReviewNote,
                    p.IsBlocked,
                    p.RentDeclarationId,
                    p.IsPublic,
                    p.IsFeatured,
                    p.CreatedAt,
                    OwnershipVerificationStatus = p.OwnershipVerificationStatus.ToString(),
                    p.OwnershipVerifiedAt,
                    p.OwnershipVerificationWarning,
                    Landlord = landlords.TryGetValue(p.LandlordId, out var landlord)
                        ? new { landlord.Id, landlord.Name, landlord.Nif }
                        : null,
                }),
                page,
                pageSize,
                totalCount = total,
            });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PropertiesRead));

        g.MapGet("/{id:guid}", async (Guid id, CatalogDbContext db, IdentityDbContext identityDb, AdminDbContext adminDb) =>
        {
            var p = await db.Properties
                .AsNoTracking()
                .Where(x => x.Id == id)
                .Select(x => new
                {
                    x.Id,
                    x.LandlordId,
                    x.TenantId,
                    x.Title,
                    x.Description,
                    x.Price,
                    x.PropertyType,
                    x.Typology,
                    x.Area,
                    x.Rooms,
                    x.Bathrooms,
                    x.Floor,
                    x.HasElevator,
                    x.HasAirConditioning,
                    x.HasGarage,
                    x.AllowsPets,
                    x.IsFurnished,
                    x.FurnishedDescription,
                    x.District,
                    x.Municipality,
                    x.Parish,
                    x.DoorNumber,
                    x.Street,
                    x.PostalCode,
                    x.Latitude,
                    x.Longitude,
                    x.RentDeclarationId,
                    x.IsPublic,
                    x.IsUnderMaintenance,
                    x.CreatedAt,
                    x.UpdatedAt,
                    x.ModerationStatus,
                    x.ModerationReason, x.ModerationVersion, x.ReviewRequestedAt, x.ReviewNote,
                    x.ModeratedAt,
                    x.ModeratedByAdminId,
                    x.IsBlocked,
                    x.BlockedAt,
                    x.BlockedByAdminId,
                    x.BlockReason,
                    x.IsFeatured,
                    x.MatrixArticle,
                    x.CadernetaOwnerName,
                    x.CadernetaOwnerNif,
                    x.OwnershipVerificationStatus,
                    x.OwnershipVerifiedAt,
                    x.AdditionalOwners, x.AuthorityComplete,
                    x.ExtractedHolderCount, x.OwnershipReadAt,
                    x.OwnershipVerifiedByAdminId,
                    x.OwnershipVerificationWarning,
                    x.PropertyFraction,
                    x.EnergyClass,
                    x.EnergyCertificateNumber,
                    x.EnergyCertificateExpiryDate,
                    x.AtRegistrationNumber,
                    x.ParishConcelho,
                    x.PermanentCertNumber,
                    x.PermanentCertOffice,
                    x.UsageLicenseNumber,
                    x.UsageLicenseDate,
                    x.UsageLicenseIssuer,
                    x.Deposit,
                    x.AdvanceRentMonths,
                    x.CondominiumFeesPaidBy,
                    x.WaterPaidBy,
                    x.ElectricityPaidBy,
                    x.GasPaidBy,
                    x.HasOfficialContract,
                    x.AcceptsGuarantor,
                    x.GuarantorPolicyNote,
                    x.LeaseRegime,
                    x.AllowsRenewal,
                    x.NonPermanentReason,
                    AcceptedPeriodicities = x.AcceptedPeriodicities
                        .Select(periodicity => periodicity.DurationMonths)
                        .OrderBy(months => months)
                        .ToList(),
                    Images = x.Images
                        .OrderByDescending(image => image.IsMain)
                        .ThenBy(image => image.Id)
                        .Select(image => new
                        {
                            image.Id,
                            image.Url,
                            image.Category,
                            image.IsMain,
                        })
                        .ToList(),
                    Amenities = x.Amenities
                        .Select(a => new
                        {
                            a.PropertyId,
                            a.AmenityId,
                            Amenity = new
                            {
                                a.Amenity.Id,
                                a.Amenity.Name,
                                a.Amenity.IconName,
                                a.Amenity.Category,
                            },
                        })
                        .ToList(),
                })
                .FirstOrDefaultAsync();

            if (p is null)
            {
                return Results.NotFound(new { error = "Imóvel não encontrado." });
            }

            var landlord = await identityDb.Users
                .AsNoTracking()
                .Where(u => u.Id == p.LandlordId)
                .Select(u => new
                {
                    u.Id,
                    u.Name,
                    u.Email,
                    u.Nif,
                    u.PhoneCountryCode,
                    u.PhoneNumber,
                    u.PhoneContactPlatform,
                    u.IsSuspended,
                })
                .FirstOrDefaultAsync();

            var tenant = p.TenantId.HasValue
                ? await identityDb.Users
                    .AsNoTracking()
                    .Where(u => u.Id == p.TenantId.Value)
                    .Select(u => new
                    {
                        u.Id,
                        u.Name,
                        u.Email,
                        u.Nif,
                        u.PhoneCountryCode,
                        u.PhoneNumber,
                        u.PhoneContactPlatform,
                        u.IsSuspended,
                    })
                    .FirstOrDefaultAsync()
                : null;

            var moderatedByAdmin = p.ModeratedByAdminId.HasValue
                ? await adminDb.AdminUsers
                    .AsNoTracking()
                    .Where(admin => admin.Id == p.ModeratedByAdminId.Value)
                    .Select(admin => new
                    {
                        admin.Id,
                        admin.Name,
                        admin.Email,
                        admin.IsActive,
                    })
                    .FirstOrDefaultAsync()
                : null;

            var blockedByAdmin = p.BlockedByAdminId.HasValue
                ? await adminDb.AdminUsers
                    .AsNoTracking()
                    .Where(admin => admin.Id == p.BlockedByAdminId.Value)
                    .Select(admin => new
                    {
                        admin.Id,
                        admin.Name,
                        admin.Email,
                        admin.IsActive,
                    })
                    .FirstOrDefaultAsync()
                : null;

            var ownershipVerifiedByAdmin = p.OwnershipVerifiedByAdminId.HasValue
                ? await adminDb.AdminUsers
                    .AsNoTracking()
                    .Where(admin => admin.Id == p.OwnershipVerifiedByAdminId.Value)
                    .Select(admin => new
                    {
                        admin.Id,
                        admin.Name,
                        admin.Email,
                        admin.IsActive,
                    })
                    .FirstOrDefaultAsync()
                : null;

            var declarations = await db.RentDeclarations.AsNoTracking().Where(d => d.PropertyId == id)
                .OrderByDescending(d => d.SubmittedAt).Take(10).ToListAsync();
            return Results.Ok(new
            {
                p.Id,
                p.RentDeclarationId,
                RentDeclarations = declarations.Select(d => new
                {
                    d.Id, d.SubmittedAt, d.Version, d.ContentHash,
                    IsDemo = d.Version == DeclarationEvidence.DemoVersion,
                    IntegrityValid = DeclarationEvidence.IsIntact(d)
                }),
                p.LandlordId,
                p.TenantId,
                p.Title,
                p.Description,
                p.Price,
                p.PropertyType,
                p.Typology,
                p.Area,
                p.Rooms,
                p.Bathrooms,
                p.Floor,
                p.HasElevator,
                p.HasAirConditioning,
                p.HasGarage,
                p.AllowsPets,
                p.IsFurnished,
                p.FurnishedDescription,
                p.District,
                p.Municipality,
                p.Parish,
                p.DoorNumber,
                p.Street,
                p.PostalCode,
                p.Latitude,
                p.Longitude,
                p.IsPublic,
                p.IsUnderMaintenance,
                p.CreatedAt,
                p.UpdatedAt,
                p.ModerationStatus,
                p.ModerationReason, p.ModerationVersion, p.ReviewRequestedAt, p.ReviewNote,
                p.ModeratedAt,
                p.ModeratedByAdminId,
                p.IsBlocked,
                p.BlockedAt,
                p.BlockedByAdminId,
                p.BlockReason,
                p.IsFeatured,
                p.MatrixArticle,
                p.CadernetaOwnerName,
                p.CadernetaOwnerNif,
                OwnershipVerificationStatus = p.OwnershipVerificationStatus.ToString(),
                p.OwnershipVerifiedAt,
                p.AdditionalOwners, p.AuthorityComplete,
                p.ExtractedHolderCount, p.OwnershipReadAt,
                p.OwnershipVerifiedByAdminId,
                p.OwnershipVerificationWarning,
                OwnershipVerifiedByAdmin = ownershipVerifiedByAdmin,
                p.PropertyFraction,
                p.EnergyClass,
                p.EnergyCertificateNumber,
                p.EnergyCertificateExpiryDate,
                p.AtRegistrationNumber,
                p.ParishConcelho,
                p.PermanentCertNumber,
                p.PermanentCertOffice,
                p.UsageLicenseNumber,
                p.UsageLicenseDate,
                p.UsageLicenseIssuer,
                p.Deposit,
                p.AdvanceRentMonths,
                p.CondominiumFeesPaidBy,
                p.WaterPaidBy,
                p.ElectricityPaidBy,
                p.GasPaidBy,
                p.HasOfficialContract,
                p.AcceptsGuarantor,
                p.GuarantorPolicyNote,
                p.LeaseRegime,
                p.AllowsRenewal,
                p.NonPermanentReason,
                p.AcceptedPeriodicities,
                p.Images,
                p.Amenities,
                Landlord = landlord,
                Tenant = tenant,
                ModeratedByAdmin = moderatedByAdmin,
                BlockedByAdmin = blockedByAdmin,
            });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PropertiesRead));

        g.MapPost("/{id:guid}/moderate", async (Guid id, [FromBody] ModerateRequest req, LeasingDbContext leasing, IStripeAccountService accounts, CatalogDbContext db, IdentityDbContext identityDb, IAuditLogService audit, IPermissionService permissions, HttpContext ctx) =>
        {
            var p = await db.Properties.FirstOrDefaultAsync(x => x.Id == id);
            if (p is null) return Results.NotFound();
            var status = (req.Status ?? "").ToLowerInvariant();
            if (status is not ("approved" or "rejected" or "pending"))
                return Results.BadRequest(new { error = "Status inválido (approved|rejected|pending)." });
            var perm = status == "approved" ? PermissionCodes.PropertiesApprove
                     : status == "rejected" ? PermissionCodes.PropertiesReject
                     : PermissionCodes.PropertiesEdit;
            var adminId = GetAdminId(ctx);
            if (!await permissions.HasPermissionAsync(adminId, perm)) return Results.Forbid();
            if (status == "approved" && await identityDb.Users.AsNoTracking().AnyAsync(u =>
                u.Id == p.LandlordId && (u.IsSuspended || u.AnonymizedAt != null)))
                return Results.Conflict(new { error = "A conta do senhorio não permite publicar anúncios." });
            if (p.ModerationVersion != req.ModerationVersion)
                return Results.Conflict(new { error = "O anúncio ou a decisão mudou. Atualiza a página e revê a versão atual." });
            var reviewing = p.ModerationStatus is "flagged" or "rejected";
            if (reviewing && status == "pending")
                return Results.Conflict(new { error = "É necessária uma decisão explícita sobre este anúncio." });
            if (reviewing && status == "approved" && p.ReviewRequestedAt == null)
                return Results.Conflict(new { error = "O senhorio ainda não pediu a publicação desta versão." });
            if (status == "rejected" && (string.IsNullOrWhiteSpace(req.RejectionNotice) || req.RejectionNotice.Length > 1000))
                return Results.BadRequest(new { error = "Indica ao senhorio o motivo da rejeição (até 1000 caracteres)." });
            var before = JsonSerializer.Serialize(new { p.ModerationStatus, p.ModerationReason, p.IsPublic, p.RentDeclarationId,
                p.ModerationVersion, p.ReviewRequestedAt });
            if (status == "approved")
            {
                // Admin approval publishes the listing: the same legal publication gate applies
                // (energy certificate + usage license; DL 101-D/2020, CC art. 1070.º).
                try
                {
                    if (p.IsBlocked) return Results.BadRequest(new { error = "Imóvel bloqueado." });
                    if (p.IsUnderMaintenance) return Results.Conflict(new { error = "Aguarda pela conclusão da atualização do anúncio." });
                    if (p.AdditionalOwners > 0 && !p.AuthorityComplete)
                        return Results.BadRequest(new { Error = "Faltam autorizações de outros titulares." });
                    PropertyPublicationValidator.ValidatePublication(p);
                    var setup = await PropertySetup.PolicyAsync(leasing);
                    if (setup.PayoutAtPublication && !await PropertySetup.ReadyAsync(accounts, p.LandlordId, p.Id))
                        return Results.BadRequest(new { error = "Falta uma conta de recebimento ativa." });
                    if (setup.Requirement(p.LeaseRegime, true)?.Issue(p.OwnershipVerificationStatus,
                        p.OwnershipVerifiedByAdminId.HasValue ? p.OwnershipVerifiedAt : null, p.OwnershipReadAt,
                        p.OwnershipReadSource, p.OwnershipReadConfidence, DateTime.UtcNow) is { } issue)
                        return Results.BadRequest(new { error = issue });
                    var record = await DeclarationEvidence.CurrentAsync(db, id, p.RentDeclarationId);
                    if (record == null || record.LandlordId != p.LandlordId || !DeclarationEvidence.IsIntact(record))
                        return Results.BadRequest(new { error = "O senhorio tem de confirmar uma declaração de arrendamento válida antes da publicação." });
                    if (req.DeclarationId != record.Id)
                        return Results.BadRequest(new { error = "A declaração mudou. Atualiza a página e confirma os dados." });
                    if (reviewing && string.IsNullOrWhiteSpace(req.Reason))
                        return Results.BadRequest(new { error = "Indica o motivo da aprovação do anúncio sinalizado." });
                }
                catch (InvalidOperationException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }
            p.IsPublic = status == "approved";
            p.ModerationStatus = status;
            p.RejectionNotice = status == "rejected" ? req.RejectionNotice!.Trim() : null;
            p.ModerationReason = p.RejectionNotice ?? req.Reason?.Trim();
            p.ModeratedAt = DateTime.UtcNow;
            p.ModeratedByAdminId = adminId;
            p.ModerationVersion = Guid.NewGuid();
            p.ReviewRequestedAt = null;
            p.ReviewNote = null;
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException)
            {
                return Results.Conflict(new { error = "O anúncio mudou durante a revisão. Atualiza a página." });
            }
            await audit.WriteAsync(adminId, $"property.moderate.{status}", "Property", id.ToString(), before, JsonSerializer.Serialize(new { p.ModerationStatus, p.ModerationReason, p.IsPublic, p.RentDeclarationId, p.ModerationVersion }), p.ModerationReason, ctx);
            return Results.NoContent();
        }).RequireAuthorization(AdminModuleExtensions.AdminPolicy);

        g.MapPost("/{id:guid}/block", async (Guid id, [FromBody] BlockRequest req, CatalogDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            var p = await db.Properties.FirstOrDefaultAsync(x => x.Id == id);
            if (p is null) return Results.NotFound();
            if (p.IsBlocked) return Results.BadRequest(new { error = "Já bloqueado." });
            var before = JsonSerializer.Serialize(new { p.IsBlocked, p.IsPublic });
            if (string.IsNullOrWhiteSpace(req.Reason))
                return Results.BadRequest(new { error = "Indica o motivo do bloqueio." });
            p.ModerationVersion = Guid.NewGuid();
            p.IsBlocked = true;
            p.BlockedAt = DateTime.UtcNow;
            p.BlockedByAdminId = GetAdminId(ctx);
            p.BlockReason = req.Reason;
            p.IsPublic = false;
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "property.block", "Property", id.ToString(), before, JsonSerializer.Serialize(new { p.IsBlocked, p.IsPublic }), req.Reason, ctx);
            return Results.NoContent();
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PropertiesBlock));

        g.MapPost("/{id:guid}/unblock", async (Guid id, CatalogDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            var p = await db.Properties.FirstOrDefaultAsync(x => x.Id == id);
            if (p is null) return Results.NotFound();
            if (!p.IsBlocked) return Results.BadRequest(new { error = "Não está bloqueado." });
            var before = JsonSerializer.Serialize(new { p.IsBlocked });
            p.ModerationVersion = Guid.NewGuid();
            p.IsBlocked = false;
            p.BlockedAt = null;
            p.BlockedByAdminId = null;
            p.BlockReason = null;
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "property.unblock", "Property", id.ToString(), before, JsonSerializer.Serialize(new { p.IsBlocked }), null, ctx);
            return Results.NoContent();
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PropertiesBlock));

        g.MapPost("/{id:guid}/feature", async (Guid id, [FromBody] FeatureRequest req, CatalogDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            var p = await db.Properties.FirstOrDefaultAsync(x => x.Id == id);
            if (p is null) return Results.NotFound();
            var before = JsonSerializer.Serialize(new { p.IsFeatured });
            p.IsFeatured = req.Featured;
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), req.Featured ? "property.feature" : "property.unfeature", "Property", id.ToString(), before, JsonSerializer.Serialize(new { p.IsFeatured }), null, ctx);
            return Results.NoContent();
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PropertiesEdit));

        g.MapPost("/{id:guid}/verify-ownership", async (Guid id, CatalogDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            var p = await db.Properties.FirstOrDefaultAsync(x => x.Id == id);
            if (p is null) return Results.NotFound(new { error = "Imóvel não encontrado." });

            var req = await TryReadVerifyRequestAsync(ctx);
            var adminId = GetAdminId(ctx);
            var before = JsonSerializer.Serialize(new
            {
                OwnershipVerificationStatus = p.OwnershipVerificationStatus.ToString(),
                p.OwnershipVerifiedAt,
                p.OwnershipVerifiedByAdminId,
                p.AdditionalOwners, p.AuthorityRevision, p.AuthorityComplete, p.ExtractedHolderCount,
                p.OwnershipVerificationWarning
            });

            if (req?.AdditionalOwners is int corrected)
            {
                if (corrected is < 0 or > 100 || string.IsNullOrWhiteSpace(req.Reason) || p.IsPublic || p.TenantId.HasValue)
                    return Results.BadRequest(new { error = "Indica o motivo e um número de 0 a 100. Só podes corrigir anúncios privados sem inquilino." });

                // Manual correction cannot authorize a rental or reuse the previous roster.
                p.AdditionalOwners = corrected;
                p.ExtractedHolderCount = null;
                p.ExpectedHolderIndexes = null;
                p.AuthorityComplete = false;
                p.AuthorityRevision = Guid.NewGuid();
                p.AuthorityConcurrency = Guid.NewGuid();
                p.RentDeclarationId = null;
                p.ReviewRequestedAt = null;
                p.ReviewNote = null;
            }
            p.ModerationVersion = Guid.NewGuid();
            p.OwnershipVerificationStatus = OwnershipVerificationStatus.Verified;
            p.OwnershipVerifiedAt = DateTime.UtcNow;
            p.OwnershipVerifiedByAdminId = adminId;
            p.OwnershipVerificationWarning = null;
            p.UpdatedAt = DateTime.UtcNow;

            await db.SaveChangesAsync();

            var after = JsonSerializer.Serialize(new
            {
                OwnershipVerificationStatus = p.OwnershipVerificationStatus.ToString(),
                p.OwnershipVerifiedAt,
                p.OwnershipVerifiedByAdminId,
                p.AdditionalOwners, p.AuthorityRevision, p.AuthorityComplete, p.ExtractedHolderCount,
                p.OwnershipVerificationWarning
            });

            await audit.WriteAsync(adminId, "property.verify_ownership", "Property", id.ToString(), before, after, req?.Reason, ctx);

            return Results.Ok(new
            {
                p.Id,
                OwnershipVerificationStatus = p.OwnershipVerificationStatus.ToString(),
                p.OwnershipVerifiedAt,
                p.OwnershipVerifiedByAdminId
            });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PropertiesEdit));
    }
}
