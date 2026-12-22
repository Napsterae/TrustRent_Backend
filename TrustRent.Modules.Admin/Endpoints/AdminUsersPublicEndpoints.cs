using Microsoft.Extensions.DependencyInjection;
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
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Communications.Contracts.Database;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Shared.Security;

namespace TrustRent.Modules.Admin.Endpoints;

public static partial class AdminUsersPublicEndpoints
{
    private static Guid GetAdminId(HttpContext ctx) =>
        Guid.Parse(ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? ctx.User.FindFirst("sub")!.Value);

    public record SuspendRequest(string Reason, bool ShareReason = false);
    public record AnonymizeRequest(string Reason);

    public static void MapAdminUsersPublicEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/users");

        g.MapGet("/", async ([FromQuery] string? q, [FromQuery] bool? suspended, [FromQuery] int page, [FromQuery] int pageSize, IdentityDbContext db) =>
        {
            page = page < 1 ? 1 : page;
            pageSize = pageSize < 1 ? 25 : (pageSize > 200 ? 200 : pageSize);
            var query = db.Users.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(q))
            {
                var like = $"%{q.Trim().ToLower()}%";
                query = query.Where(u => EF.Functions.ILike(u.Email, like) || EF.Functions.ILike(u.Name, like));
            }
            if (suspended.HasValue) query = query.Where(u => u.IsSuspended == suspended.Value);
            var total = await query.CountAsync();
            var items = await query
                .OrderByDescending(u => u.CreatedAt)
                .Skip((page - 1) * pageSize).Take(pageSize)
                .Select(u => new
                {
                    u.Id, u.Name, u.Email, u.IsSuspended, u.SuspendedAt, u.SuspendedReason,
                    u.AnonymizedAt, u.IsIdentityVerified, u.IsNoDebtVerified, u.TrustScore, u.CreatedAt
                })
                .ToListAsync();
            return Results.Ok(new { items, page, pageSize, totalCount = total });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.UsersRead));

        g.MapGet("/{id:guid}", async (Guid id, IdentityDbContext db) =>
        {
            var u = await db.Users.AsNoTracking()
                .Where(x => x.Id == id)
                .Select(x => new
                {
                    x.Id,
                    x.Name,
                    x.Email,
                    x.Nif,
                    x.Address,
                    x.PostalCode,
                    x.PhoneCountryCode,
                    x.PhoneNumber,
                    x.ProfilePictureUrl,
                    x.IsIdentityVerified,
                    x.IdentityExpiryDate,
                    x.IsNoDebtVerified,
                    x.NoDebtExpiryDate,
                    x.IsAddressVerified,
                    x.AddressVerifiedAt,
                    x.TrustScore,
                    x.CreatedAt,
                    x.StripeCustomerId,
                    x.IsSuspended,
                    x.SuspendedAt,
                    x.SuspendedReason,
                    x.AnonymizedAt
                })
                .FirstOrDefaultAsync();
            return u is null ? Results.NotFound() : Results.Ok(u);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.UsersRead));

        g.MapPost("/{id:guid}/suspend", async (Guid id, [FromBody] SuspendRequest req, IdentityDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            var u = await db.Users.FirstOrDefaultAsync(x => x.Id == id);
            if (u is null) return Results.NotFound();
            if (u.IsSuspended) return Results.BadRequest(new { error = "Já suspenso." });
            if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length > 500)
                return Results.BadRequest(new { error = "Indica o motivo da suspensão em até 500 caracteres." });
            var before = JsonSerializer.Serialize(new { u.IsSuspended, u.SuspendedReason });
            u.IsSuspended = true;
            u.SuspendedAt = DateTime.UtcNow;
            u.SuspendedReason = req.Reason.Trim();
            u.SuspensionNotice = req.ShareReason ? u.SuspendedReason : null;
            u.SuspendedByAdminId = GetAdminId(ctx);
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "user.suspend", "User", id.ToString(), before, JsonSerializer.Serialize(new { u.IsSuspended, u.SuspendedReason }), req.Reason, ctx);
            return Results.NoContent();
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.UsersSuspend));

        g.MapPost("/{id:guid}/unsuspend", async (Guid id, IdentityDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            var u = await db.Users.FirstOrDefaultAsync(x => x.Id == id);
            if (u is null) return Results.NotFound();
            if (u.AnonymizedAt.HasValue) return Results.Conflict(new { error = "Não é possível reativar um perfil removido." });
            if (!u.IsSuspended) return Results.BadRequest(new { error = "Não está suspenso." });
            var before = JsonSerializer.Serialize(new { u.IsSuspended });
            u.IsSuspended = false;
            u.SuspendedAt = null;
            u.SuspensionNotice = null;
            u.SuspendedReason = null;
            u.SuspendedByAdminId = null;
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "user.unsuspend", "User", id.ToString(), before, JsonSerializer.Serialize(new { u.IsSuspended }), null, ctx);
            return Results.NoContent();
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.UsersUnsuspend));

        g.MapPost("/{id:guid}/anonymize", async (Guid id, [FromBody] AnonymizeRequest req, IdentityDbContext db,
            AdminDbContext admin, LeasingDbContext leasing, IAuditLogService audit, HttpContext ctx) =>
        {
            await using var tx = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(ctx.RequestAborted) : null;
            if (tx != null)
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""SELECT 1 FROM identity."Users" WHERE "Id" = {id} FOR UPDATE""", ctx.RequestAborted);
            var u = await db.Users.FirstOrDefaultAsync(x => x.Id == id);
            if (u is null) return Results.NotFound();
            if (u.AnonymizedAt.HasValue) return Results.BadRequest(new { error = "Já anonimizado." });
            if (string.IsNullOrWhiteSpace(req.Reason)) return Results.BadRequest(new { error = "Indica o motivo." });
            if (await ReviewBeforeRemovalAsync(id, admin, leasing, audit, ctx) is { } review) return review;
            var before = JsonSerializer.Serialize(new { u.IsSuspended, u.IsIdentityVerified, u.IsPhoneNumberVerified });
            var catalog = ctx.RequestServices.GetRequiredService<CatalogDbContext>();
            await catalog.ClearDiscoveryAsync(id, ctx.RequestAborted);
            var anonId = $"deleted-{id:N}";
            u.Name = "Utilizador Anónimo";
            u.Email = $"{anonId}@removed.invalid";
            u.EmailBlindIndex = EncryptionHelperV2.ComputeBlindIndex(EncryptionHelperV2.NormalizeEmail(u.Email));
            u.Nif = null;
            u.NifBlindIndex = null;
            u.CitizenCardNumber = null;
            u.CitizenCardNumberBlindIndex = null;
            u.Address = null;
            u.PostalCode = null;
            u.PhoneCountryCode = null;
            u.PhoneNumber = null;
            u.PhoneNumberBlindIndex = null;
            u.IsPhoneNumberVerified = false;
            u.PhoneNumberVerifiedAt = null;
            u.PendingPhoneNumber = null;
            u.PendingPhoneSince = null;
            u.PendingPhoneCountryCode = null;
            u.PendingPhoneContactPlatform = null;
            u.TelegramChatId = null;
            u.TelegramUsername = null;
            u.TelegramPendingVerificationToken = null;
            u.TelegramPendingExpectedPhoneNumber = null;
            u.TelegramPendingVerificationError = null;
            u.TelegramPendingVerificationExpiresAt = null;
            u.TelegramLinkedAt = null;
            u.EmailNotificationsEnabled = u.WhatsAppNotificationsEnabled = false;
            u.PasswordHash = string.Empty;
            u.IsIdentityVerified = u.IsAddressVerified = u.IsNoDebtVerified = false;
            u.AddressVerifiedAt = u.IdentityExpiryDate = u.NoDebtExpiryDate = null;
            u.TrustScore = TrustRent.Modules.Identity.Services.TrustScorePolicy.Baseline;
            u.StripeCustomerId = null;
            u.ProfilePictureUrl = null;
            u.AnonymizedAt = DateTime.UtcNow;
            u.AnonymizedByAdminId = GetAdminId(ctx);
            u.IsSuspended = true;
            u.SuspendedAt = u.SuspendedAt ?? DateTime.UtcNow;
            u.SuspensionNotice = null;
            u.SuspendedReason = "Perfil removido (RGPD)";
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "user.anonymize", "User", id.ToString(), before, null, req.Reason, ctx);
            if (tx != null) await tx.CommitAsync(ctx.RequestAborted);
            return Results.Ok(new { message = "Identificadores do perfil removidos. Os restantes registos exigem análise separada." });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.UsersAnonymize));

        // Admin review package. Check third-party rights before releasing any free text.
        // Aggregates the user's personal data across Identity, Catalog, Leasing and Admin
        // (consents + audit) into a structured JSON package. Blind-indexed fields are never
        // exposed raw: they are reported as "indexed": true markers instead.
        g.MapGet("/{id:guid}/rgpd-export", async (Guid id, IdentityDbContext idb, CatalogDbContext cdb, LeasingDbContext ldb, AdminDbContext adb, CommunicationsDbContext communications, IAuditLogService audit, HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            var u = await idb.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (u is null) return Results.NotFound(new { error = "Utilizador não encontrado." });

            var profile = new
            {
                u.Id,
                u.Name,
                u.Email,
                emailIndexed = !string.IsNullOrEmpty(u.EmailBlindIndex),
                u.Nif,
                nifIndexed = !string.IsNullOrEmpty(u.NifBlindIndex),
                u.CitizenCardNumber,
                citizenCardIndexed = !string.IsNullOrEmpty(u.CitizenCardNumberBlindIndex),
                u.Address,
                u.PostalCode,
                u.ProfilePictureUrl,
                u.StripeCustomerId,
                u.TrustScore,
                u.CreatedAt,
                u.IsSuspended,
                u.SuspendedAt,
                u.SuspendedReason,
                u.AnonymizedAt
            };

            var contact = new
            {
                u.PhoneCountryCode,
                u.PhoneNumber,
                phoneIndexed = !string.IsNullOrEmpty(u.PhoneNumberBlindIndex),
                u.PhoneContactPlatform,
                u.IsPhoneNumberVerified,
                u.PhoneNumberVerifiedAt,
                u.PendingPhoneCountryCode,
                u.PendingPhoneNumber,
                u.PendingPhoneContactPlatform,
                u.TelegramChatId,
                u.TelegramUsername,
                u.TelegramLinkedAt,
                // Stored as a SHA256 hash — exposed only as an "indexed" marker.
                telegramPendingVerificationTokenIndexed = !string.IsNullOrEmpty(u.TelegramPendingVerificationToken),
                u.EmailNotificationsEnabled,
                u.WhatsAppNotificationsEnabled
            };

            var verifications = new
            {
                u.IsIdentityVerified,
                u.IdentityExpiryDate,
                u.IsNoDebtVerified,
                u.NoDebtExpiryDate,
                u.IsAddressVerified,
                u.AddressVerifiedAt
            };

            var applications = await cdb.Applications.AsNoTracking()
                .Where(a => a.TenantId == id || a.CoTenantUserId == id)
                .OrderBy(a => a.CreatedAt)
                .Select(a => new
                {
                    a.Id,
                    a.PropertyId,
                    Role = a.TenantId == id ? "Tenant" : "CoTenant",
                    Status = a.Status.ToString(),
                    a.DurationMonths,
                    TenantNif = a.TenantId == id ? a.TenantNif : null,
                    Message = a.TenantId == id ? a.Message : null,
                    ShareProfile = a.TenantId == id ? (bool?)a.ShareProfile : null,
                    a.WantsVisit,
                    IncomeRangeLabel = a.TenantId == id && a.IncomeRange != null ? a.IncomeRange.Label : null,
                    CoTenantIncomeRangeLabel = a.CoTenantUserId == id && a.CoTenantIncomeRange != null ? a.CoTenantIncomeRange.Label : null,
                    IsIncomeValidationRequested = a.TenantId == id ? (bool?)a.IsIncomeValidationRequested : null,
                    IncomeValidatedAt = a.TenantId == id ? a.IncomeValidatedAt : null,
                    IsCoTenantIncomeValidationRequested = a.CoTenantUserId == id ? (bool?)a.IsCoTenantIncomeValidationRequested : null,
                    CoTenantIncomeValidatedAt = a.CoTenantUserId == id ? a.CoTenantIncomeValidatedAt : null,
                    EmploymentType = a.TenantId == id ? a.EmploymentType : null,
                    EmployerName = a.TenantId == id ? a.EmployerName : null,
                    a.IsGuarantorRequired,
                    GuarantorRequirementStatus = a.GuarantorRequirementStatus.ToString(),
                    a.LeaseId,
                    a.CreatedAt,
                    a.UpdatedAt
                })
                .ToListAsync();

            var properties = await cdb.Properties.AsNoTracking()
                .Where(p => p.LandlordId == id)
                .OrderBy(p => p.CreatedAt)
                .Select(p => new
                {
                    p.Id,
                    p.Title,
                    p.Price,
                    p.PropertyType,
                    p.Typology,
                    p.District,
                    p.Municipality,
                    p.Parish,
                    p.Street,
                    p.DoorNumber,
                    p.PostalCode,
                    p.IsPublic,
                    p.ModerationStatus,
                    p.IsBlocked,
                    p.CreatedAt
                })
                .ToListAsync();

            var leases = await ldb.Leases.AsNoTracking()
                .Where(l => l.TenantId == id || l.LandlordId == id || l.CoTenantId == id || l.GuarantorUserId == id)
                .OrderBy(l => l.StartDate)
                .Select(l => new
                {
                    l.Id,
                    l.PropertyId,
                    Role = l.TenantId == id ? "Tenant"
                        : l.LandlordId == id ? "Landlord"
                        : l.CoTenantId == id ? "CoTenant" : "Guarantor",
                    l.StartDate,
                    l.EndDate,
                    l.DurationMonths,
                    l.MonthlyRent,
                    l.Deposit,
                    l.AdvanceRentMonths,
                    l.LeaseRegime,
                    l.HousingPurpose,
                    l.ContractType,
                    Status = l.Status.ToString(),
                    l.TaxDocumentSubmitted, l.TaxDeclaredAt, TaxDocumentSimulated = l.TaxRegistrationReference != null && l.TaxRegistrationReference.StartsWith("DEV-"),
                    l.TaxRegistrationDate,
                    TaxRegistrationReference = l.LandlordId == id ? l.TaxRegistrationReference : null,
                    l.MutualThrough, l.FinalRent, l.ManagementEndedAt,
                    // Mora / arrears-related state (Arts. 1041.º, 1083.º, 1084.º CC)
                    l.LateSince,
                    l.BreachCureUsed,
                    l.BreachCureUsedAt,
                    l.RegisteredLatePaymentNoticeSentAt,
                    l.CreatedAt
                })
                .ToListAsync();

            var payments = await ldb.Payments.AsNoTracking()
                .Where(p => p.TenantId == id || p.LandlordId == id)
                .OrderBy(p => p.CreatedAt)
                .Select(p => new
                {
                    p.Id,
                    p.LeaseId,
                    Role = p.TenantId == id ? "Tenant" : "Landlord",
                    Type = p.Type.ToString(),
                    p.Amount,
                    PlatformFee = p.LandlordId == id ? (decimal?)p.PlatformFee : null,
                    LandlordAmount = p.LandlordId == id ? (decimal?)p.LandlordAmount : null,
                    ActivationDiscount = p.LandlordId == id ? (decimal?)p.ActivationDiscount : null,
                    p.BillingMonth, p.RentDueOn, p.InitiatedAt, p.RefundedAmount, p.RequiresReconciliation,
                    p.RentAmount,
                    p.DepositAmount,
                    p.AdvanceRentAmount,
                    p.Currency,
                    Status = p.Status.ToString(),
                    p.MarkedLateAt,
                    p.PaidAt,
                    p.CreatedAt
                })
                .ToListAsync();

            var leaseIds = leases.Select(l => l.Id).ToList();
            var terminationRequests = await ldb.LeaseTerminationRequests.AsNoTracking()
                .Where(t => t.RequestedById == id || leaseIds.Contains(t.LeaseId))
                .OrderBy(t => t.RequestedAt)
                .Select(t => new
                {
                    t.Id,
                    t.LeaseId,
                    RequestedByMe = t.RequestedById == id,
                    t.TerminationType,
                    Reason = t.RequestedById == id ? t.Reason : null,
                    t.RequestedAt,
                    t.Status,
                    t.ProcessedAt,
                    t.IndemnificationAmount,
                    t.CureDeadline,
                    t.CuredAt
                })
                .ToListAsync();

            var noticeDeliveries = await ldb.NoticeDeliveries.AsNoTracking()
                .Where(d => d.ActorId == id || d.RecipientId == id)
                .OrderBy(d => d.RecordedAt)
                .Select(d => new
                {
                    d.CommunicationId, d.Communication.LeaseId, d.Communication.CommunicationType,
                    DeclaredByMe = d.ActorId == id, d.Revision, d.RecordedAt, d.Method, d.ServedOn,
                    Reference = d.ActorId == id ? d.Reference : null,
                    DeliveredContent = d.ActorId == id ? d.DeliveredContent : null,
                    ContentHash = d.ActorId == id ? d.ContentHash : null,
                    Declaration = d.ActorId == id ? d.Declaration : null,
                    RecipientDeclaration = d.ActorId == id ? d.RecipientDeclaration : null,
                    CorrectionReason = d.ActorId == id ? d.CorrectionReason : null
                }).ToListAsync();

            var platformTermsAcceptances = await communications.PlatformTermsAcceptances.AsNoTracking()
                .Where(a => a.UserId == id)
                .OrderBy(a => a.AcceptedAt)
                .Select(a => new { a.Version, a.AcceptedAt, a.ContentHash, a.BodyHtml })
                .ToListAsync();

            var consents = await adb.ConsentRecords.AsNoTracking()
                .Where(c => c.OpenedByUserId == id)
                .OrderBy(c => c.CreatedAt)
                .Select(c => new
                {
                    c.Id,
                    c.ConsentStatus,
                    c.PurposesJson,
                    c.Mechanism,
                    c.BannerVersion,
                    c.PrivacyPolicyVersion,
                    c.Language,
                    c.CreatedAt
                })
                .ToListAsync();

            var adminAuditEntries = await adb.AuditLogs.AsNoTracking()
                .Where(a => a.EntityType == "User" && a.EntityId == id.ToString())
                .OrderBy(a => a.CreatedAt)
                .Select(a => new { a.Id, a.Action, a.CreatedAt })
                .ToListAsync();

            var rentalEvidence = await RentalEvidenceAsync(id, cdb, ldb, ctx.RequestAborted);
            var sections = new[] { "rentalEvidence", "profile", "contact", "verifications", "applications", "properties", "leases", "payments", "terminationRequests", "noticeDeliveries", "platformTermsAcceptances", "consents", "adminAuditEntries" };

            await audit.WriteAsync(GetAdminId(ctx), "user.rgpd_export", "User", id.ToString(), null,
                JsonSerializer.Serialize(new { sections }), null, ctx);

            return Results.Ok(new
            {
                format = "trustrent-rgpd-export/v2",
                rentalEvidence,
                generatedAt = DateTime.UtcNow,
                subject = new { u.Id, u.Name, u.Email },
                profile,
                contact,
                verifications,
                applications,
                properties,
                leases,
                payments,
                terminationRequests,
                noticeDeliveries,
                platformTermsAcceptances,
                consents,
                adminAuditEntries
            });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.UsersRgpdExport));
    }
}

