using TrustRent.Modules.Leasing.Services;
using Hangfire;
using Hangfire.Storage.Monitoring;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;
using System.Text.Json;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Communications.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;
using TrustRent.Shared.Security;
using Stripe;
using TrustRent.Modules.Admin.Contracts.Database;

namespace TrustRent.Modules.Admin.Endpoints;

public static class AdminLeasingEndpoints
{
    private static Guid GetAdminId(HttpContext ctx) =>
        Guid.Parse(ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? ctx.User.FindFirst("sub")!.Value);

    public record AdvanceSettings(int Revision, bool? PermanentAtStart, bool? TemporaryAtStart, string? Reason, int? HandoverDays = null,
        string? ActivationMode = null, int? CreditDays = null, string? LandlordActivationMode = null, int? LandlordCreditDays = null, string? MutualExitMode = null,
        bool? PayoutAtPublication = null, string? PermanentOwnershipStage = null, string? TemporaryOwnershipStage = null,
        string? OwnershipEvidence = null, int? OwnershipValidityDays = null, int? MinimumReadConfidence = null, int? SetupReminderDays = null);
    public record TerminateLeaseRequest(string Reason);
    public record ReasonRequest(string? Reason);

    public static void MapAdminLeasingEndpoints(this IEndpointRouteBuilder app)
    {
        var billing = app.MapGroup("/api/admin/rent-billing");
        billing.MapGet("/", async (LeasingDbContext db) =>
        {
            var rule = await db.AdvanceRentPolicies.AsNoTracking().SingleAsync(p => p.Id == 1);
            return Results.Ok(new { rule.Revision, rule.PermanentAtStart, rule.TemporaryAtStart, rule.HandoverDays, rule.ActivationMode, rule.CreditDays, rule.LandlordActivationMode, rule.LandlordCreditDays, rule.MutualExitMode,
                rule.PayoutAtPublication, rule.PermanentOwnershipStage, rule.TemporaryOwnershipStage, rule.OwnershipEvidence,
                rule.OwnershipValidityDays, rule.MinimumReadConfidence, rule.SetupReminderDays, rule.UpdatedAt });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsRead));

        billing.MapPut("/", async (AdvanceSettings input, LeasingDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            if (input.PermanentAtStart == null || input.TemporaryAtStart == null ||
                string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Length > 500)
                return Results.BadRequest(new { error = "Indica os dois regimes e o motivo da alteração." });
            var rule = await db.AdvanceRentPolicies.SingleAsync(p => p.Id == 1);
            if (rule.Revision != input.Revision) return Results.Conflict();
            var before = JsonSerializer.Serialize(rule);
            if (input.HandoverDays is < 1 or > 90)
                return Results.BadRequest(new { error = "Indica entre 1 e 90 dias para o registo da entrega." });
            if (input.LandlordActivationMode is not (null or "Credit" or "Ask" or "Refund") ||
                input.LandlordCreditDays is < 1 or > 90 || input.ActivationMode is not (null or "Credit" or "Ask" or "Refund") || input.CreditDays is < 1 or > 90)
                return Results.BadRequest(new { error = "Escolhe uma opção de reembolso e um prazo entre 1 e 90 dias." });
            if (input.MutualExitMode is not (null or "Prorate" or "AgreedAmount" or "PaidPeriodEnd"))
                return Results.BadRequest(new { error = "Escolhe uma regra válida para a cessação por acordo." });
            if (input.PermanentOwnershipStage is not (null or "Optional" or "Publication" or "Activation") ||
                input.TemporaryOwnershipStage is not (null or "Optional" or "Publication" or "Activation") ||
                input.OwnershipEvidence is not (null or "Either" or "Tax" or "Registry" or "Manual") ||
                input.OwnershipValidityDays is < 1 or > 730 || input.MinimumReadConfidence is < 0 or > 100 ||
                input.SetupReminderDays is < 0 or > 90)
                return Results.BadRequest(new { error = "Revê o momento de verificação, o documento, os prazos e a confiança da leitura." });
            rule.PayoutAtPublication = input.PayoutAtPublication ?? rule.PayoutAtPublication;
            rule.PermanentOwnershipStage = input.PermanentOwnershipStage ?? rule.PermanentOwnershipStage;
            rule.TemporaryOwnershipStage = input.TemporaryOwnershipStage ?? rule.TemporaryOwnershipStage;
            rule.OwnershipEvidence = input.OwnershipEvidence ?? rule.OwnershipEvidence;
            rule.OwnershipValidityDays = input.OwnershipValidityDays ?? rule.OwnershipValidityDays;
            rule.MinimumReadConfidence = input.MinimumReadConfidence ?? rule.MinimumReadConfidence;
            rule.SetupReminderDays = input.SetupReminderDays ?? rule.SetupReminderDays;
            rule.MutualExitMode = input.MutualExitMode ?? rule.MutualExitMode;
            rule.LandlordActivationMode = input.LandlordActivationMode ?? rule.LandlordActivationMode;
            rule.LandlordCreditDays = input.LandlordCreditDays ?? rule.LandlordCreditDays;
            rule.ActivationMode = input.ActivationMode ?? rule.ActivationMode;
            rule.CreditDays = input.CreditDays ?? rule.CreditDays;
            rule.HandoverDays = input.HandoverDays ?? rule.HandoverDays;
            rule.PermanentAtStart = input.PermanentAtStart.Value;
            rule.TemporaryAtStart = input.TemporaryAtStart.Value;
            rule.UpdatedAt = DateTime.UtcNow;
            rule.UpdatedBy = GetAdminId(ctx);
            rule.Revision++;
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(); }
            await audit.WriteAsync(GetAdminId(ctx), "settings.advance_rent", "AdvanceRentPolicy", "1",
                before, JsonSerializer.Serialize(rule), input.Reason.Trim(), ctx);
            return Results.Ok(new { rule.Revision, rule.PermanentAtStart, rule.TemporaryAtStart, rule.HandoverDays, rule.ActivationMode, rule.CreditDays, rule.LandlordActivationMode, rule.LandlordCreditDays, rule.MutualExitMode,
                rule.PayoutAtPublication, rule.PermanentOwnershipStage, rule.TemporaryOwnershipStage, rule.OwnershipEvidence,
                rule.OwnershipValidityDays, rule.MinimumReadConfidence, rule.SetupReminderDays, rule.UpdatedAt });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsEdit));

        // ===== Applications =====
        var apps = app.MapGroup("/api/admin/applications");

        apps.MapGet("/", async ([FromQuery] string? status, [FromQuery] Guid? partyId, [FromQuery] int page, [FromQuery] int pageSize, CatalogDbContext db) =>
        {
            page = page < 1 ? 1 : page;
            pageSize = pageSize < 1 ? 25 : (pageSize > 200 ? 200 : pageSize);
            var query = db.Applications.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<TrustRent.Shared.Models.ApplicationStatus>(status, true, out var s))
                query = query.Where(a => a.Status == s);
            if (partyId.HasValue)
                query = query.Where(a => a.TenantId == partyId.Value || a.CoTenantUserId == partyId.Value);
            var total = await query.CountAsync();
            var items = await query.OrderByDescending(a => a.CreatedAt)
                .Skip((page - 1) * pageSize).Take(pageSize)
                .Select(a => new { a.Id, a.PropertyId, a.TenantId, a.Status, a.DurationMonths, a.CreatedAt, a.UpdatedAt, a.LeaseId })
                .ToListAsync();
            return Results.Ok(new { items, page, pageSize, totalCount = total });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.ApplicationsRead));

        apps.MapGet("/{id:guid}", async (Guid id, CatalogDbContext db) =>
        {
            var a = await db.Applications.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            return a is null ? Results.NotFound() : Results.Ok(a);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.ApplicationsRead));

        apps.MapPost("/{id:guid}/cancel", async (Guid id, [FromBody] ReasonRequest? req, CatalogDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            var a = await db.Applications.FirstOrDefaultAsync(x => x.Id == id);
            if (a is null) return Results.NotFound();
            var before = JsonSerializer.Serialize(new { a.Status });
            a.Status = TrustRent.Shared.Models.ApplicationStatus.Rejected;
            a.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "application.cancel", "Application", id.ToString(), before, JsonSerializer.Serialize(new { a.Status }), req?.Reason, ctx);
            return Results.NoContent();
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.ApplicationsCancel));

        // ===== Leases =====
        var leases = app.MapGroup("/api/admin/leases");

        leases.MapGet("/", async ([FromQuery] Guid? partyId, [FromQuery] bool? withdrawals, [FromQuery] int page, [FromQuery] int pageSize, LeasingDbContext db) =>
        {
            page = page < 1 ? 1 : page;
            pageSize = pageSize < 1 ? 25 : (pageSize > 200 ? 200 : pageSize);
            var query = db.Leases.AsNoTracking().AsQueryable();
            var pending = db.ManagementDocuments.Where(d => d.Kind == ManagementDocument.Withdrawal && d.ReviewedAt == null);
            if (withdrawals == true)
                query = query.Where(l => pending.Any(d => d.LeaseId == l.Id));
            if (partyId.HasValue)
                query = query.Where(l => l.TenantId == partyId.Value
                    || l.LandlordId == partyId.Value
                    || l.CoTenantId == partyId.Value
                    || l.GuarantorUserId == partyId.Value);
            var total = await query.CountAsync();
            var items = await query.OrderBy(l => pending.Where(d => d.LeaseId == l.Id).Select(d => (DateTime?)d.RecordedAt).FirstOrDefault() ?? DateTime.MaxValue)
                .ThenByDescending(l => l.StartDate).ThenBy(l => l.Id)
                .Skip((page - 1) * pageSize).Take(pageSize)
                .Select(l => new { l.Id, l.PropertyId, l.TenantId, l.LandlordId, l.StartDate, l.EndDate, l.MonthlyRent, l.ContractType, l.TaxDocumentSubmitted, l.TaxDeclaredAt, TaxDocumentSimulated = l.TaxRegistrationReference != null && l.TaxRegistrationReference.StartsWith("DEV-"),
                    WithdrawalAt = pending.Where(d => d.LeaseId == l.Id).Select(d => (DateTime?)d.RecordedAt).FirstOrDefault() })
                .ToListAsync();
            return Results.Ok(new { items, page, pageSize, totalCount = total });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.LeasesRead));

        leases.MapGet("/{id:guid}", async (Guid id, LeasingDbContext db, HttpResponse response) =>
        {
            response.Headers.CacheControl = "private, no-store";
            var l = await db.Leases
                .AsNoTracking()
                .Where(x => x.Id == id)
                .Select(x => new
                {
                    x.Id,
                    x.PropertyId,
                    x.TenantId,
                    x.LandlordId,
                    x.ApplicationId,
                    x.CoTenantId,
                    x.GuarantorUserId, x.GuarantorRecordId, x.GuaranteeLimit, x.GuaranteeThrough,
                    x.RequiredSignaturesCount,
                    x.SignatureProvider,
                    x.ProviderSealCheckedAt,
                    EmbeddedStarted = x.ExternalSigningRequestId != null,
                    x.StartDate,
                    x.EndDate,
                    x.MonthlyRent,
                    x.Deposit,
                    x.ContractType,
                    x.AdvanceAtStart, x.AdvanceRentMonths, x.DurationMonths, x.LeaseRegime,
                    x.TemporaryPurpose, x.ExtensionRequestedBy, x.LandlordHandoverAt, x.TenantHandoverAt,
                    x.CoTenantHandoverAt, x.PropertyReleasedAt,
                    x.HandoverDays, x.HandoverDueOn, x.HandoverPausedOn, x.HandoverAssumedAt,
                    ActivationPrice = TrustRent.Modules.Leasing.Services.ServicePricing.Activation(x.DurationMonths,
                        x.AdvanceAtStart.HasValue && x.ServiceTermsVersion != TrustRent.Modules.Leasing.Services.ServicePricing.Version &&
                        x.LeaseRegime != LeaseRegime.OpenEnded, x.AdvanceRentMonths),
                    x.ActivationMode, x.CreditDays, x.LandlordActivationMode, x.LandlordCreditDays, x.ActivationCreditCents,
                    ActivationSettlements = db.ActivationCredits.Where(c => c.LeaseId == x.Id ||
                        c.SourceLeaseId == x.Id || c.ReservedFor == x.Id)
                        .OrderBy(c => c.CreatedAt).Select(c => new
                        {
                            c.Id, c.SourceLeaseId, c.LeaseId, c.Cents, State = c.State.ToString(), c.ExpiresAt,
                            c.UpdatedAt, c.RefundId, c.ReviewReason
                        }).ToList(),
                    ManagementDocuments = db.ManagementDocuments.Where(d => d.LeaseId == x.Id)
                        .OrderBy(d => d.RecordedAt).Select(d => new
                        {
                            d.Kind, d.LandlordId, d.RecordedAt, d.Body, d.Hash, d.SentAt, d.Attempts,
                            d.ReviewedAt, d.ReviewedBy, d.ReviewReference
                        }).ToList(),
                    x.RequiresServiceActivation, x.ServiceTermsVersion, x.ServiceAcceptedAt, x.ServicePaidAt, x.ManagementEndedAt,
                    ActivationCreditReserved = db.Payments.Where(p => p.LeaseId == x.Id && p.Type == PaymentType.MonthlyRent &&
                        (p.Status == PaymentStatus.Processing || p.Status == PaymentStatus.Pending))
                        .Sum(p => (decimal?)p.ActivationDiscount) ?? 0m,
                    ActivationCreditUsed = db.Payments.Where(p => p.LeaseId == x.Id && p.Type == PaymentType.MonthlyRent &&
                        (p.Status == PaymentStatus.Succeeded || p.Status == PaymentStatus.PartiallyRefunded))
                        .Sum(p => (decimal?)p.ActivationDiscount) ?? 0m,
                    x.TaxDocumentSubmitted, x.TaxDeclaredAt, TaxDocumentSimulated = x.TaxRegistrationReference != null && x.TaxRegistrationReference.StartsWith("DEV-"),
                    x.TaxRegistrationDate,
                    x.TaxRegistrationReference,
                    x.LandlordSigned,
                    x.LandlordSignatureVerified,
                    x.TenantSigned,
                    x.TenantSignatureVerified,
                    Status = x.Status.ToString(),
                    x.CreatedAt,
                    Disputes = x.Disputes.OrderByDescending(d => d.OpenedAt)
                        .Select(d => new { d.Id, d.Kind, d.IssueReason, d.DisputedAmount, d.OpenedAt, d.HoldFrom, d.Proposal, d.ReferredAt,
                            d.Resolution, d.ResolvedAt }).ToList(),
                    RenewalDecisions = db.LeaseRenewalNotifications.Where(n => n.LeaseId == x.Id)
                        .OrderByDescending(n => n.NotifiedAt)
                        .Select(n => new { n.Id, n.TermEnd, n.Outcome, n.DisputedAt, n.Processed,
                            n.LandlordResponse, n.TenantResponse }).ToList(),
                    TerminationDecisions = db.LeaseTerminationRequests.Where(r => r.LeaseId == x.Id)
                        .OrderByDescending(r => r.RequestedAt)
                        .Select(r => new { r.Id, r.Status, r.TerminationType, r.ProposedTerminationDate,
                            r.DisputedAt, r.CureDeadline }).ToList(),
                    RentIncreases = db.RentIncreaseRequests.Where(r => r.LeaseId == x.Id)
                        .OrderByDescending(r => r.RequestedAt)
                        .Select(r => new
                        {
                            r.Id, r.Status, r.CurrentRent, r.ProposedRent, r.RequestedAt, r.ReviewReason,
                            EffectiveDate = r.Status == "Scheduled" || r.Applied ? (DateTime?)r.EffectiveDate : null,
                            ContestationDeadline = r.Status == "Scheduled" ? (DateTime?)r.ContestationDeadline : null
                        }).ToList(),
                    NoticeDeliveries = db.NoticeDeliveries.Where(d => d.Communication.LeaseId == x.Id)
                        .OrderByDescending(d => d.RecordedAt)
                        .Select(d => new
                        {
                            d.CommunicationId, d.Communication.CommunicationType, d.Revision, d.RecordedAt,
                            d.ServedOn, SenderRole = d.ActorId == x.LandlordId ? "Landlord" : "Tenant",
                            Status = "SenderDeclared"
                        }).ToList(),
                    x.AgreementText,
                    ManagementConfirmations = x.TermAcceptances.OrderBy(t => t.AcceptedAt)
                        .Select(t => new { Role = t.Role.ToString(), t.AcceptedAt, t.AcceptedDocumentHash }).ToList(),
                    Signatures = x.Signatures
                        .OrderBy(s => s.SequenceOrder)
                        .Select(s => new
                        {
                            s.Id,
                            s.UserId,
                            s.Role,
                            s.SequenceOrder,
                            s.Signed,
                            s.SignatureVerified,
                            s.SignedAt,
                            s.VerificationError,
                        })
                        .ToList(),
                })
                .FirstOrDefaultAsync();

            return l is null
                ? Results.NotFound(new { error = "Contrato não encontrado." })
                : Results.Ok(l);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.LeasesRead));

        leases.MapGet("/{id:guid}/platform-acceptance", async (Guid id, LeasingDbContext db,
            [FromServices] CommunicationsDbContext communications, HttpResponse response) =>
        {
            response.Headers.CacheControl = "private, no-store";
            var lease = await db.Leases.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id);
            if (lease?.ServiceAcceptedAt == null) return Results.NotFound();
            var record = await communications.PlatformTermsAcceptances.AsNoTracking()
                .Where(a => a.UserId == lease.LandlordId && a.AcceptedAt <= lease.ServiceAcceptedAt.Value)
                .OrderByDescending(a => a.AcceptedAt)
                .Select(a => new { a.Id, a.AcceptanceCycle, a.AcceptedAt, a.Version, a.ContentHash, a.BodyHtml })
                .FirstOrDefaultAsync();
            return Results.Ok(new { record });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.LeasesRead),
            AdminAuthorizationExtensions.PolicyName(PermissionCodes.UsersRead),
            AdminAuthorizationExtensions.PolicyName(PermissionCodes.CommunicationsTemplatesEdit));

        leases.MapPost("/{id:guid}/withdrawal-review", async (Guid id, [FromBody] ReasonRequest request,
            LeasingDbContext db, IAuditLogService audit, HttpContext ctx) =>
        {
            var reference = request.Reason?.Trim();
            if (string.IsNullOrEmpty(reference) || reference.Length > 120 || reference.Any(char.IsControl))
                return Results.BadRequest(new { error = "Indica a referência da análise, até 120 caracteres." });
            var document = await db.ManagementDocuments.FindAsync(id, ManagementDocument.Withdrawal);
            if (document == null) return Results.NotFound();
            if (document.ReviewedAt != null) return Results.Conflict();
            document.ReviewedAt = DateTime.UtcNow;
            document.ReviewedBy = GetAdminId(ctx);
            document.ReviewReference = reference;
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(); }
            await audit.WriteAsync(GetAdminId(ctx), "lease.review_management_withdrawal", "Lease", id.ToString(),
                null, JsonSerializer.Serialize(new { document.ReviewedAt, document.Hash }), reference, ctx);
            return Results.Ok(new { document.ReviewedAt });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.LeasesRead),
            AdminAuthorizationExtensions.PolicyName(PermissionCodes.LeasesEdit));

        // GET /api/admin/leases/{id}/arrears — Arrears ledger (mora) for a lease
        leases.MapGet("/{id:guid}/arrears", async (Guid id, [FromServices] IArrearsService arrearsService) =>
        {
            var ledger = await arrearsService.GetArrearsLedgerAsync(id);
            return ledger is null
                ? Results.NotFound(new { error = "Contrato não encontrado." })
                : Results.Ok(ledger);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.LeasesRead));

        // Record external service of the warning separately from service of the resolution.
        leases.MapPost("/{id:guid}/late-payment-notice", async (Guid id, [FromBody] BreachNotice notice,
            LeasingDbContext db, [FromServices] IArrearsService arrears, IAuditLogService audit, HttpContext ctx) =>
        {
            var lease = await db.Leases.FindAsync(id);
            if (lease == null) return Results.NotFound();
            if (lease.Status != LeaseStatus.Active || string.IsNullOrWhiteSpace(notice.Reference)
                || notice.Reference.Length > 200 || notice.ServedOn > DateOnly.FromDateTime(DateTime.UtcNow))
                return Results.BadRequest(new { error = "Verifique o contrato, a data e a referência do aviso de receção." });

            var ledger = await arrears.GetArrearsLedgerAsync(id);
            var served = notice.ServedOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            if (ledger == null || ledger.PendingBreachResolution != null
                || ledger.LateEvents.Count(e => e.GraceDeadline < served) < 3
                || ledger.RegisteredNoticeSentAt >= served)
                return Results.BadRequest(new { error = "O aviso tem de ser posterior ao terceiro atraso e ao último aviso registado." });

            var before = lease.RegisteredLatePaymentNoticeSentAt;
            lease.RegisteredLatePaymentNoticeSentAt = served;
            lease.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            await audit.WriteAsync(GetAdminId(ctx), "lease.record_late_notice", "Lease", id.ToString(),
                JsonSerializer.Serialize(before), JsonSerializer.Serialize(notice), "Art. 1083.º n.º 6 CC", ctx);
            return Results.Ok(new { lease.RegisteredLatePaymentNoticeSentAt });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.LeasesTerminate));

        // POST /api/admin/leases/{id}/request-breach-resolution — Admin initiates breach resolution (Art. 1083.º CC)
        leases.MapPost("/{id:guid}/request-breach-resolution", async (Guid id, [FromBody] RequestBreachResolutionDto? req, [FromServices] IArrearsService arrearsService, IAuditLogService audit, HttpContext ctx) =>
        {
            var adminId = GetAdminId(ctx);
            var ipAddress = IpHashHelper.Hash(ctx.Connection.RemoteIpAddress?.ToString()) ?? "unknown";
            var userAgent = UserAgentHelper.Simplify(ctx.Request.Headers.UserAgent.ToString());

            try
            {
                if (req?.Ground is not (null or "LateFrequency" or "ArrearsMonths"))
                    return Results.BadRequest(new { error = "Fundamento de resolução inválido." });
                var ground = req?.Ground == "LateFrequency" ? BreachResolutionGround.LateFrequency : BreachResolutionGround.ArrearsMonths;
                var request = await arrearsService.RequestBreachResolutionAsync(
                    id, adminId, req?.Reason, ipAddress, userAgent, isAdmin: true, ground, req?.Notice);

                await audit.WriteAsync(adminId, "lease.request_breach_resolution", "Lease", id.ToString(), null,
                    JsonSerializer.Serialize(new
                    {
                        request.Id,
                        req!.Notice,
                        request.Status,
                        request.CureDeadline,
                        request.ProposedTerminationDate,
                        request.IndemnificationAmount
                    }), req?.Reason, ctx);

                return Results.Ok(new
                {
                    request.Id,
                    request.TerminationType,
                    request.RequestedAt,
                    request.CureDeadline,
                    request.ProposedTerminationDate,
                    request.IndemnificationAmount,
                    request.Status,
                    request.ArrearsEvidence
                });
            }
            catch (KeyNotFoundException e) { return Results.NotFound(new { error = e.Message }); }
            catch (InvalidOperationException e) { return Results.BadRequest(new { error = e.Message }); }
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.LeasesTerminate));

        // POST /api/admin/leases/{id}/confirm-breach-cure — Admin confirms cure payment (Art. 1084.º CC)
        leases.MapPost("/{id:guid}/confirm-breach-cure", async (Guid id, [FromBody] ReasonRequest? req, [FromServices] IArrearsService arrearsService, IAuditLogService audit, HttpContext ctx) =>
        {
            var adminId = GetAdminId(ctx);
            var ipAddress = IpHashHelper.Hash(ctx.Connection.RemoteIpAddress?.ToString()) ?? "unknown";
            var userAgent = UserAgentHelper.Simplify(ctx.Request.Headers.UserAgent.ToString());

            try
            {
                await arrearsService.CureBreachResolutionAsync(
                    id, adminId, ipAddress, userAgent,
                    isAdmin: true, confirmationNote: req?.Reason);

                await audit.WriteAsync(adminId, "lease.confirm_breach_cure", "Lease", id.ToString(), null,
                    JsonSerializer.Serialize(new { cured = true }), req?.Reason, ctx);

                return Results.Ok(new
                {
                    message = "Sanação da resolução por incumprimento confirmada pelo administrador (Art. 1084.º CC)."
                });
            }
            catch (KeyNotFoundException e) { return Results.NotFound(new { error = e.Message }); }
            catch (InvalidOperationException e) { return Results.BadRequest(new { error = e.Message }); }
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsManualMarkPaid));

        // GET /api/admin/leases/overdue — Active leases with unpaid overdue periods,
        // enriched with the arrears ledger (months in mora, Art. 1041.º CC)
        leases.MapGet("/overdue", async (LeasingDbContext db, [FromServices] IArrearsService arrearsService) =>
        {
            var today = DateTime.UtcNow.Date;
            var activeLeases = await db.Leases.Include(l => l.Disputes)
                .Where(l => l.Status == LeaseStatus.Active && l.EndDate > today)
                .ToListAsync();

            var leaseIds = activeLeases.Select(l => l.Id).ToList();
            // Arrears ledger inputs: all monthly rent payments for the active leases
            var monthlyPayments = await db.Payments
                .Where(p => leaseIds.Contains(p.LeaseId) && p.Type == PaymentType.MonthlyRent)
                .ToListAsync();

            var increases = (await db.RentIncreaseRequests.AsNoTracking()
                .Where(r => leaseIds.Contains(r.LeaseId) && r.Applied).ToListAsync()).ToLookup(r => r.LeaseId);
            var paymentsByLease = monthlyPayments.ToLookup(p => p.LeaseId);
            var overdueLeases = activeLeases
                .Select(l =>
                {
                    var ledger = arrearsService.ComputeLedger(
                        l, paymentsByLease[l.Id].ToList(), today, increases[l.Id].ToList());
                    return new
                    {
                        l.Id,
                        l.PropertyId,
                        l.TenantId,
                        l.LandlordId,
                        l.MonthlyRent,
                        l.StartDate,
                        l.EndDate,
                        l.CoTenantId,
                        DaysSinceStart = (today - l.StartDate).Days,
                        OldestUnpaidDate = ledger.UnpaidMonths.FirstOrDefault()?.DueDate,
                        DueDay = ledger.UnpaidMonths.FirstOrDefault()?.DueDate.Day,
                        OutstandingAmount = ledger.UnpaidMonths.Sum(m => m.Amount),
                        ArrearsMonths = ledger.CumulativeUnpaidMonths,
                        LateMonths = ledger.LateUnpaidMonths,
                        ArrearsAmount = ledger.TotalArrearsAmount,
                        IndemnityAmount = ledger.IndemnityAmount,
                        IsResolutionEligible = ledger.IsResolutionEligible,
                        CureUsed = ledger.CureUsed
                    };
                })
                .Where(l => l.OldestUnpaidDate < today)
                .OrderBy(l => l.OldestUnpaidDate)
                .ToList();

            return Results.Ok(new { total = overdueLeases.Count, items = overdueLeases });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.LeasesRead));

        // GET /api/admin/leases/awaiting-payment — Leases stuck in AwaitingPayment
        leases.MapGet("/awaiting-payment", async (LeasingDbContext db, int olderThanDays = 7) =>
        {
            var cutoff = DateTime.UtcNow.AddDays(-olderThanDays);

            var leasesList = await db.Leases
                .Where(l => l.Status == LeaseStatus.AwaitingPayment && l.StartDate < cutoff)
                .OrderBy(l => l.StartDate)
                .Select(l => new
                {
                    l.Id,
                    l.PropertyId,
                    l.TenantId,
                    l.LandlordId,
                    l.MonthlyRent,
                    l.StartDate,
                    l.EndDate,
                    DaysWaiting = (DateTime.UtcNow - l.StartDate).Days
                })
                .ToListAsync();

            return Results.Ok(new { total = leasesList.Count, items = leasesList });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.LeasesRead));

        // ===== Payments =====
        var payments = app.MapGroup("/api/admin/payments");

        payments.MapGet("/", async ([FromQuery] string? status, [FromQuery] Guid? partyId, [FromQuery] Guid? leaseId, [FromQuery] int page, [FromQuery] int pageSize, LeasingDbContext db) =>
        {
            page = page < 1 ? 1 : page;
            pageSize = pageSize < 1 ? 25 : (pageSize > 200 ? 200 : pageSize);
            var query = db.Payments.AsNoTracking().AsQueryable();
            if (leaseId.HasValue) query = query.Where(p => p.LeaseId == leaseId.Value);
            if (status == "review") query = query.Where(p => p.RequiresReconciliation);
            if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<TrustRent.Modules.Leasing.Models.PaymentStatus>(status, true, out var s))
                query = query.Where(p => p.Status == s);
            if (partyId.HasValue)
                query = query.Where(p => p.TenantId == partyId.Value || p.LandlordId == partyId.Value);
            var total = await query.CountAsync();
            var items = await query.OrderByDescending(p => p.CreatedAt)
                .Skip((page - 1) * pageSize).Take(pageSize)
                .Select(p => new { p.Id, p.LeaseId, p.TenantId, p.LandlordId, p.Type, p.Amount, p.Status, p.CreatedAt, p.PaidAt, p.StripePaymentIntentId, p.RequiresReconciliation, p.DisputeStatus, p.RefundedAmount, p.RetryAttempt })
                .ToListAsync();
            return Results.Ok(new { items, page, pageSize, totalCount = total });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsRead));

        // G15: Payment collection statistics for admin dashboard
        payments.MapGet("/stats", async (LeasingDbContext db) =>
        {
            var thirtyDaysAgo = DateTime.UtcNow.AddDays(-30);

            var succeededCount = await db.Payments
                .Where(p => p.Type == PaymentType.MonthlyRent &&
                    (p.Status == PaymentStatus.Succeeded || p.Status == PaymentStatus.PartiallyRefunded) && p.PaidAt >= thirtyDaysAgo)
                .CountAsync();
            var failedCount = await db.Payments
                .Where(p => p.Type == PaymentType.MonthlyRent && p.Status == PaymentStatus.Failed && p.CreatedAt >= thirtyDaysAgo)
                .CountAsync();
            var totalCollected30d = await db.Payments
                .Where(p => p.Type == PaymentType.MonthlyRent &&
                    (p.Status == PaymentStatus.Succeeded || p.Status == PaymentStatus.PartiallyRefunded) && p.PaidAt >= thirtyDaysAgo)
                .SumAsync(p => (decimal?)(p.Amount - p.RefundedAmount)) ?? 0;
            var totalPending = await db.Payments
                .Where(p => p.Type == PaymentType.MonthlyRent && (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Processing))
                .CountAsync();
            var refundedCount = await db.Payments
                .Where(p => p.Type == PaymentType.MonthlyRent && (p.Status == PaymentStatus.Refunded || p.Status == PaymentStatus.PartiallyRefunded))
                .CountAsync();

            var totalAttempts = succeededCount + failedCount;
            var collectionRate = totalAttempts > 0 ? (decimal)succeededCount / totalAttempts * 100 : 0;

            return Results.Ok(new
            {
                totalCollected30d,
                totalPending,
                succeededCount,
                failedCount,
                refundedCount,
                collectionRate = Math.Round(collectionRate, 1)
            });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsRead));

        // GET /api/admin/payments/{id} — Full payment detail with lease info and retry history
        payments.MapGet("/{id:guid}", async (Guid id, LeasingDbContext db) =>
        {
            var payment = await db.Payments.FindAsync(id);
            if (payment == null) return Results.NotFound();

            var lease = await db.Leases.AsNoTracking().FirstOrDefaultAsync(l => l.Id == payment.LeaseId);

            // Operators can trace a deposit back to its original charge without seeing inspection evidence.
            object? depositCase = null;
            if (payment.Type == PaymentType.DepositRefund || payment.Type == PaymentType.InitialPayment && payment.DepositAmount > 0)
            {
                var origins = await db.Payments.AsNoTracking().Where(p => p.LeaseId == payment.LeaseId &&
                    p.Type == PaymentType.InitialPayment && p.DepositAmount > 0 &&
                    (p.Status == PaymentStatus.Succeeded || p.Status == PaymentStatus.Refunded ||
                     p.Status == PaymentStatus.PartiallyRefunded))
                    .Select(p => p.Id).Take(2).ToListAsync();
                var proposal = await db.DepositSettlements.AsNoTracking().SingleOrDefaultAsync(d =>
                    d.LeaseId == payment.LeaseId && d.SupersededAt == null);
                depositCase = new
                {
                    OriginalId = origins.Count == 1 ? (Guid?)origins[0] : null,
                    Deductions = proposal?.Deductions,
                    Accepted = lease != null && proposal != null && DepositPolicy.Agreed(lease, proposal),
                    Retained = proposal?.RetentionConfirmedAt,
                    Blocked = await HandoverPolicy.UnderReviewAsync(db, payment.LeaseId),
                    Transfers = await db.Payments.AsNoTracking().Where(p => p.LeaseId == payment.LeaseId &&
                        p.Type == PaymentType.DepositRefund).OrderByDescending(p => p.CreatedAt)
                        .Select(p => new { p.Id, p.Status, Amount = -p.Amount, p.FailedRefundVerifiedAt, p.CreatedAt }).ToListAsync()
                };
            }

            // Find retry history — all payments for the same lease+tenant+billing period
            var periodStart = RentSchedule.BillingPeriod(payment);
            var attempts = await db.Payments.AsNoTracking()
                .Where(p => p.LeaseId == payment.LeaseId && p.TenantId == payment.TenantId
                    && p.Type == PaymentType.MonthlyRent)
                .OrderBy(p => p.CreatedAt).ToListAsync();
            var retryHistory = attempts.Where(p => periodStart != null && payment.Type == PaymentType.MonthlyRent
                    && RentSchedule.BillingPeriod(p) == periodStart)
                .Select(p => new { p.Id, p.Status, p.Amount, p.RetryAttempt, p.FailureReason, p.CreatedAt, p.PaidAt })
                .ToList();

            return Results.Ok(new
            {
                payment.Id,
                payment.LeaseId,
                payment.TenantId,
                payment.LandlordId,
                payment.StripePaymentIntentId,
                payment.Type,
                payment.Amount,
                payment.ActivationDiscount, payment.DepositAmount, payment.AdvanceRentAmount,
                payment.RefundedAmount, payment.FeeRefunded, payment.TransferReversed, payment.StripeTransferId,
                payment.DisputedAmount, payment.DisputeDebits, payment.DisputeStatus, payment.RequiresReconciliation,
                DepositCase = depositCase,
                BillingPeriodStart = periodStart,
                payment.RentDueOn, payment.FirstAdvanceMonth, payment.AdvanceMonths, payment.AmountReceived,
                BillingPeriodEnd = periodStart?.AddMonths(1).AddDays(-1),
                payment.PlatformFee,
                payment.LandlordAmount,
                payment.RentAmount,
                payment.Status,
                payment.FailureReason,
                payment.RetryAttempt,
                payment.InitiatedAt, payment.ProviderConfirmedAt, payment.WebhookReceivedAt,
                payment.PaidAt,
                payment.CreatedAt,
                payment.UpdatedAt,
                payment.IdempotencyKey,
                Lease = lease == null ? null : new
                {
                    lease.Id,
                    lease.PropertyId,
                    lease.TenantId,
                    lease.LandlordId,
                    lease.MonthlyRent,
                    lease.Status,
                    lease.StartDate,
                    lease.EndDate,
                    lease.CoTenantId,
                    lease.TenantSharePercentage
                },
                RetryHistory = retryHistory
            });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsRead));

        // POST /api/admin/payments/{id}/reconcile — Sync payment status with Stripe
        payments.MapPost("/{id:guid}/reconcile", async (Guid id, LeasingDbContext db, IStripePaymentService paymentService) =>
        {
            var payment = await db.Payments.FindAsync(id);
            if (payment == null) return Results.NotFound();

            if (!payment.StripePaymentIntentId.StartsWith("pi_", StringComparison.Ordinal))
                return Results.BadRequest("Concilia a cobrança original com uma referência Stripe válida.");

            try
            {
                var previousStatus = payment.Status;
                var stripeStatus = await paymentService.ReconcileIntentAsync(payment.StripePaymentIntentId);
                return Results.Ok(new
                {
                    PreviousStatus = previousStatus.ToString(),
                    StripeStatus = stripeStatus,
                    CurrentStatus = payment.Status.ToString(),
                    Updated = previousStatus != payment.Status,
                    payment.Id,
                    payment.StripePaymentIntentId
                });
            }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
            catch (StripeException)
            {
                return Results.BadRequest("Erro ao comunicar com o Stripe. Verifica o ID do pagamento e tenta novamente.");
            }
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsViewStripe));

        // GET /api/admin/payments/failed — Failed payments with lease context
        payments.MapGet("/failed", async (LeasingDbContext db, int page = 1, int pageSize = 25) =>
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 200);
            var query = db.Payments
                .Where(p => p.Status == PaymentStatus.Failed && p.Type == PaymentType.MonthlyRent)
                .OrderByDescending(p => p.UpdatedAt ?? p.CreatedAt);

            var total = await query.CountAsync();
            var items = await query
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(p => new
                {
                    p.Id,
                    p.LeaseId,
                    p.TenantId,
                    p.LandlordId,
                    p.Amount,
                    p.FailureReason,
                    p.RetryAttempt,
                    p.CreatedAt,
                    p.UpdatedAt,
                    p.StripePaymentIntentId
                })
                .ToListAsync();

            // Enrich with lease info
            var leaseIds = items.Select(p => p.LeaseId).Distinct().ToList();
            var leases = await db.Leases
                .Where(l => leaseIds.Contains(l.Id))
                .ToDictionaryAsync(l => l.Id);

            var result = items.Select(p => new
            {
                p.Id,
                p.LeaseId,
                p.TenantId,
                p.LandlordId,
                p.Amount,
                p.FailureReason,
                p.RetryAttempt,
                p.CreatedAt,
                p.UpdatedAt,
                p.StripePaymentIntentId,
                LeaseInfo = leases.TryGetValue(p.LeaseId, out var lease) ? new
                {
                    lease.PropertyId,
                    lease.MonthlyRent,
                    lease.Status,
                    lease.StartDate,
                    lease.EndDate
                } : null,
                IsExhausted = p.RetryAttempt >= 3
            });

            return Results.Ok(new { totalCount = total, page, pageSize, items = result });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsRead));

        // POST /api/admin/payments/{id}/retry — Admin-triggered retry of failed monthly rent payment
        payments.MapPost("/{id:guid}/retry", async (Guid id, LeasingDbContext db, AdminDbContext adminDb, IStripePaymentService paymentService, HttpContext ctx) =>
        {
            var payment = await db.Payments.FindAsync(id);
            if (payment == null) return Results.NotFound();
            if (payment.Type != PaymentType.MonthlyRent) return Results.BadRequest("Only monthly rent payments can be retried.");
            if (payment.Status != PaymentStatus.Failed) return Results.BadRequest("Only failed payments can be retried.");

            if (RentSchedule.BillingPeriod(payment) is not DateTime month)
                return Results.Conflict("Período da renda por confirmar. Verifique o pagamento antes de repetir a cobrança.");
            var nextAttempt = payment.RetryAttempt + 1;
            var customAmount = payment.RentAmount > 0 ? (decimal?)payment.RentAmount : null;

            try
            {
                var result = await paymentService.CreateMonthlyRentPaymentAsync(
                    payment.LeaseId, payment.TenantId, month, nextAttempt, customAmount);

                if (result == null)
                    return Results.Conflict("A cobrança não foi iniciada. Verifique a renda e as suspensões.");
                // Update the original failed payment's RetryAttempt so the failed-payments list
                // reflects the correct attempt count and exhaustion status.
                payment.RetryAttempt = nextAttempt;
                payment.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();

                adminDb.PaymentOperations.Add(new PaymentOperation
                {
                    Id = Guid.NewGuid(),
                    PaymentId = payment.Id,
                    LeaseId = payment.LeaseId,
                    AdminUserId = GetAdminId(ctx),
                    OperationType = AdminPaymentOperationType.Retry,
                    Amount = payment.Amount,
                    Currency = "EUR",
                    IdempotencyKey = $"retry-{payment.Id}-{Guid.NewGuid():n}",
                    Status = AdminPaymentOperationStatus.Succeeded,
                    CreatedAt = DateTime.UtcNow
                });
                await adminDb.SaveChangesAsync();

                return Results.Ok(result);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(ex.Message);
            }
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsManualCharge));

        // GET /api/admin/payments/{id}/operations — Admin operations audit trail
        payments.MapGet("/{id:guid}/operations", async (Guid id, AdminDbContext adminDb) =>
        {
            var operations = await adminDb.PaymentOperations
                .Where(op => op.PaymentId == id)
                .OrderByDescending(op => op.CreatedAt)
                .Select(op => new
                {
                    op.Id,
                    op.PaymentId,
                    op.AdminUserId,
                    OperationType = op.OperationType.ToString(),
                    op.Amount,
                    op.Reason,
                    op.CreatedAt,
                    op.Status,
                    op.Error
                })
                .ToListAsync();

            return Results.Ok(operations);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsRead));

        // GET /api/admin/payments/{id}/scheduled-retries — Scheduled Hangfire retries for this payment
        payments.MapGet("/{id:guid}/scheduled-retries", async (Guid id, LeasingDbContext db, HttpContext ctx) =>
        {
            var payment = await db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (payment == null) return Results.NotFound();

            var monitoring = ctx.RequestServices.GetRequiredService<Hangfire.Storage.IMonitoringApi>();
            var scheduledJobs = monitoring.ScheduledJobs(0, 1000);
            var matchingJobs = scheduledJobs
                .Where(j => j.Value.Job.Method.Name == "RetryRentAsync"
                    && j.Value.Job.Args.Count >= 4
                    && j.Value.Job.Args[0]?.ToString() == payment.LeaseId.ToString())
                .Select(j => new
                {
                    jobId = j.Key,
                    scheduledAt = j.Value.EnqueueAt,
                    methodName = j.Value.Job.Method.Name,
                })
                .ToList();

            return Results.Ok(matchingJobs);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsRead));

        // DELETE /api/admin/payments/{id}/scheduled-retries — Cancel scheduled retries for this payment
        payments.MapDelete("/{id:guid}/scheduled-retries", async (Guid id, LeasingDbContext db, HttpContext ctx) =>
        {
            var payment = await db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (payment == null) return Results.NotFound();

            var monitoring = ctx.RequestServices.GetRequiredService<Hangfire.Storage.IMonitoringApi>();
            var backgroundJobClient = ctx.RequestServices.GetRequiredService<IBackgroundJobClient>();

            var scheduledJobs = monitoring.ScheduledJobs(0, 1000);
            var matchingJobs = scheduledJobs
                .Where(j => j.Value.Job.Method.Name == "RetryRentAsync"
                    && j.Value.Job.Args.Count >= 4
                    && j.Value.Job.Args[0]?.ToString() == payment.LeaseId.ToString())
                .ToList();

            foreach (var job in matchingJobs)
            {
                backgroundJobClient.Delete(job.Key);
            }

            return Results.Ok(new { deleted = matchingJobs.Count });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsManualCharge));

        // POST /api/admin/payments/{id}/resend-notification — Resend payment notification to tenant and landlord
        payments.MapPost("/{id:guid}/resend-notification", async (Guid id, LeasingDbContext db, INotificationService notification, IConfiguration config) =>
        {
            var payment = await db.Payments.FindAsync(id);
            if (payment == null) return Results.NotFound();

            var amount = payment.Amount.ToString("F2", System.Globalization.CultureInfo.GetCultureInfo("pt-PT")) + " €";
            var frontendUrl = config["Frontend:BaseUrl"] ?? "http://localhost:5173";
            var paymentUrl = $"{frontendUrl?.TrimEnd('/')}/payments/{payment.Id}";

            var message = payment.Status switch
            {
                TrustRent.Modules.Leasing.Models.PaymentStatus.Succeeded => $"Confirmação: pagamento de {amount} confirmado. Detalhes em: {paymentUrl}",
                TrustRent.Modules.Leasing.Models.PaymentStatus.Failed => $"Aviso: pagamento de {amount} falhou. Detalhes em: {paymentUrl}",
                TrustRent.Modules.Leasing.Models.PaymentStatus.Pending => $"Aviso: pagamento de {amount} requer autenticação. Detalhes em: {paymentUrl}",
                _ => $"Atualização do pagamento de {amount}. Detalhes em: {paymentUrl}"
            };

            await notification.SendNotificationAsync(payment.TenantId, "payment", message, payment.Id);
            await notification.SendNotificationAsync(payment.LandlordId, "payment", message, payment.Id);

            return Results.Ok(new { sent = true });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsRead));

        // GET /api/admin/payments/methods/expiring — Payment methods expiring in next 60 days
        payments.MapGet("/methods/expiring", async (LeasingDbContext db) =>
        {
            var now = DateTime.UtcNow;
            var twoMonthsLater = now.AddMonths(2);

            var methods = await db.TenantPaymentMethods
                .Where(pm => pm.CardExpMonth.HasValue && pm.CardExpYear.HasValue)
                .ToListAsync();

            var expiring = methods
                .Where(pm =>
                {
                    var expiryDate = new DateTime(pm.CardExpYear!.Value, pm.CardExpMonth!.Value, 1).AddMonths(1).AddDays(-1);
                    return expiryDate >= now && expiryDate <= twoMonthsLater;
                })
                .Select(pm => new
                {
                    pm.Id,
                    pm.UserId,
                    pm.DisplayName,
                    pm.CardBrand,
                    pm.CardLast4,
                    pm.CardExpMonth,
                    pm.CardExpYear,
                    pm.IsDefault,
                    ExpiryDate = new DateTime(pm.CardExpYear!.Value, pm.CardExpMonth!.Value, 1).AddMonths(1).AddDays(-1)
                })
                .ToList();

            return Results.Ok(new { total = expiring.Count, items = expiring });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsRead));

        // ===== Stripe Accounts =====
        var stripeAccounts = app.MapGroup("/api/admin/stripe/accounts");

        stripeAccounts.MapGet("/", async ([FromQuery] int page, [FromQuery] int pageSize, LeasingDbContext db) =>
        {
            page = page < 1 ? 1 : page;
            pageSize = pageSize < 1 ? 25 : (pageSize > 200 ? 200 : pageSize);
            var total = await db.StripeAccounts.CountAsync();
            var items = await db.StripeAccounts.AsNoTracking()
                .OrderByDescending(a => a.CreatedAt)
                .Skip((page - 1) * pageSize).Take(pageSize)
                .Select(a => new { a.Id, a.UserId, a.StripeAccountId, a.ChargesEnabled, a.PayoutsEnabled, a.IsOnboardingComplete, a.IsDefault, a.PropertyId, a.CreatedAt })
                .ToListAsync();
            return Results.Ok(new { items, page, pageSize, totalCount = total });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsManageStripeAccounts));

        stripeAccounts.MapGet("/{id:guid}/user", async (Guid id, LeasingDbContext db) =>
        {
            var account = await db.StripeAccounts.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id);
            if (account is null) return Results.NotFound();
            return Results.Ok(new {
                account.Id, account.StripeAccountId, account.ChargesEnabled, account.PayoutsEnabled,
                account.IsOnboardingComplete, account.IsDefault, account.PropertyId, account.CreatedAt,
                userId = account.UserId
            });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsManageStripeAccounts));

        stripeAccounts.MapPost("/{id:guid}/refresh", async (Guid id, IStripeAccountService stripeAccountService) =>
        {
            try
            {
                await stripeAccountService.RefreshAccountStatusAsync(id);
                var updated = await stripeAccountService.GetAccountByIdAsync(id);
                return Results.Ok(updated);
            }
            catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsManageStripeAccounts));

        // GET /api/admin/stripe/accounts/unhealthy — Stripe accounts with issues
        stripeAccounts.MapGet("/unhealthy", async (LeasingDbContext db) =>
        {
            var accounts = await db.StripeAccounts
                .Where(a => !a.ChargesEnabled || !a.PayoutsEnabled || !a.IsOnboardingComplete)
                .OrderBy(a => a.CreatedAt)
                .Select(a => new
                {
                    a.Id,
                    a.UserId,
                    a.StripeAccountId,
                    a.ChargesEnabled,
                    a.PayoutsEnabled,
                    a.IsOnboardingComplete,
                    a.IsDefault,
                    a.PropertyId,
                    a.CreatedAt
                })
                .ToListAsync();

            return Results.Ok(new { total = accounts.Count, items = accounts });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsManageStripeAccounts));

        // ===== Users =====
        var users = app.MapGroup("/api/admin/users");

        // GET /api/admin/users/{userId}/payment-methods — User's saved payment methods
        users.MapGet("/{userId:guid}/payment-methods", async (Guid userId, LeasingDbContext db) =>
        {
            var methods = await db.TenantPaymentMethods
                .Where(pm => pm.UserId == userId)
                .OrderByDescending(pm => pm.IsDefault)
                .ThenByDescending(pm => pm.CreatedAt)
                .Select(pm => new
                {
                    pm.Id,
                    pm.UserId,
                    pm.Type,
                    pm.DisplayName,
                    pm.CardBrand,
                    pm.CardLast4,
                    pm.CardExpMonth,
                    pm.CardExpYear,
                    pm.IsDefault,
                    pm.CreatedAt
                })
                .ToListAsync();

            return Results.Ok(methods);
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsRead));

        // ===== Webhooks =====
        var webhooks = app.MapGroup("/api/admin/webhooks");

        // GET /api/admin/webhooks — Paginated list of webhook events, filterable by type and date
        webhooks.MapGet("/", async ([FromQuery] string? type, [FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] int page, [FromQuery] int pageSize, AdminDbContext adminDb) =>
        {
            page = page < 1 ? 1 : page;
            pageSize = pageSize < 1 ? 25 : (pageSize > 200 ? 200 : pageSize);

            var query = adminDb.WebhookEvents.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(type))
                query = query.Where(w => w.EventType == type);
            if (from.HasValue)
                query = query.Where(w => w.CreatedAt >= from.Value);
            if (to.HasValue)
                query = query.Where(w => w.CreatedAt <= to.Value);

            var total = await query.CountAsync();
            var items = await query
                .OrderByDescending(w => w.CreatedAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(w => new
                {
                    w.Id,
                    w.StripeEventId,
                    w.EventType,
                    w.Status,
                    w.Error,
                    w.PayloadSummary,
                    w.CreatedAt,
                    w.ProcessedAt
                })
                .ToListAsync();

            return Results.Ok(new { items, page, pageSize, totalCount = total });
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsRead));

        // POST /api/admin/webhooks/{id}/replay — Replay a specific webhook event
        webhooks.MapPost("/{id:guid}/replay", async (Guid id, AdminDbContext adminDb, IStripePaymentService paymentService, IStripeAccountService accountService) =>
        {
            var webhookEvent = await adminDb.WebhookEvents.FindAsync(id);
            if (webhookEvent == null) return Results.NotFound();

            webhookEvent.Status = "processing";
            await adminDb.SaveChangesAsync();

            try
            {
                var objectId = webhookEvent.PayloadSummary ?? string.Empty;

                if (!await StripePaymentEvents.DispatchAsync(webhookEvent.EventType, objectId, paymentService, accountService,
                    webhookEvent.ProviderCreatedAt, webhookEvent.CreatedAt))
                {
                    webhookEvent.Status = "failed";
                    webhookEvent.Error = $"Tipo de evento desconhecido: {webhookEvent.EventType}";
                    await adminDb.SaveChangesAsync();
                    return Results.BadRequest(new { error = webhookEvent.Error });
                }
                webhookEvent.Error = null;
                webhookEvent.Status = "processed";
                webhookEvent.ProcessedAt = DateTime.UtcNow;
                await adminDb.SaveChangesAsync();

                return Results.Ok(new { id = webhookEvent.Id, status = webhookEvent.Status });
            }
            catch (Exception ex)
            {
                webhookEvent.Status = "failed";
                webhookEvent.Error = ex.Message;
                await adminDb.SaveChangesAsync();

                return Results.Ok(new { id = webhookEvent.Id, status = webhookEvent.Status, error = ex.Message });
            }
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsManualCharge));
    }
}
