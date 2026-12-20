using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Catalog.Services;

/// <summary>
/// GDPR art. 5(1)(e) (storage limitation) retention purge for rejected rental applications.
///
/// Rationale — GDPR erasure vs legal/audit retention:
/// - Once an application is rejected and the post-rejection dispute/appeal window has elapsed
///   (configurable via <c>Retention:RejectedApplicantRetentionDays</c>, default 30 days),
///   TrustRent no longer has a lawful basis to hold the rejected applicant's personal
///   identifiers (NIF, user link), presentation text, proposed visit schedule, income
///   validation artifacts (salary range, employer name/NIF, payslip counts), co-tenant
///   details, or guarantor guest PII.
/// - Because no lease or fiscal contract is formed for a rejected application, fiscal
///   retention duties (DL 160/2006 / Código do IRS) do not require keeping applicant PII.
/// - However, platform accountability and anti-discrimination auditability (Lei 93/2017)
///   require retaining a minimal non-identifying audit skeleton: application <c>Id</c>,
///   <c>PropertyId</c>, decision (<c>Status = Rejected</c>), timestamps (<c>CreatedAt</c>,
///   <c>UpdatedAt</c>, <c>RejectedAt</c>, <c>DataPurgedAt</c>), and scrubbed lifecycle
///   action headers plus the GDPR purge audit entry.
/// </summary>
public class RejectedApplicantRetentionService : IRejectedApplicantRetentionService
{
    public const int DefaultRetentionDays = 30;
    public const string RetentionConfigKey = "Retention:RejectedApplicantRetentionDays";

    private readonly CatalogDbContext _db;
    private readonly ILogger<RejectedApplicantRetentionService> _logger;
    private readonly IConfiguration? _configuration;
    private readonly ISystemAuditLogService? _auditLogService;

    public RejectedApplicantRetentionService(
        CatalogDbContext db,
        ILogger<RejectedApplicantRetentionService> logger,
        IConfiguration? configuration = null,
        ISystemAuditLogService? auditLogService = null)
    {
        _db = db;
        _logger = logger;
        _configuration = configuration;
        _auditLogService = auditLogService;
    }

    public int GetRetentionDays()
    {
        var raw = _configuration?[RetentionConfigKey];
        return int.TryParse(raw, out var days) && days >= 1 ? days : DefaultRetentionDays;
    }

    public async Task<int> PurgeRejectedApplicantsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var retentionDays = GetRetentionDays();
        var cutoff = now.AddDays(-retentionDays);

        var candidates = await _db.Applications
            .Include(a => a.History)
            .Include(a => a.CoTenantInvites)
            .Include(a => a.Guarantors)
            .Where(a => a.Status == ApplicationStatus.Rejected
                        && a.DataPurgedAt == null
                        && (a.RejectedAt ?? a.UpdatedAt ?? a.CreatedAt) <= cutoff)
            .ToListAsync(ct);

        if (candidates.Count == 0)
            return 0;

        var auditRecords = new List<(Guid ApplicationId, string BeforeJson, string AfterJson)>(candidates.Count);

        foreach (var app in candidates)
        {
            var beforeJson = JsonSerializer.Serialize(new
            {
                app.Id,
                app.PropertyId,
                Status = app.Status.ToString(),
                HadTenantNif = app.TenantNif != null,
                HadMessage = !string.IsNullOrEmpty(app.Message),
                HadIncomeValidation = app.IncomeRangeId.HasValue || app.EmployerName != null || app.EmployerNif != null,
                HadCoTenant = app.CoTenantUserId.HasValue || app.CoTenantIncomeRangeId.HasValue,
                GuarantorCount = app.Guarantors.Count,
                CoTenantInviteCount = app.CoTenantInvites.Count,
                HistoryCount = app.History.Count
            });

            PurgeApplicationPersonalData(app, now, retentionDays);

            var afterJson = JsonSerializer.Serialize(new
            {
                app.Id,
                app.PropertyId,
                Status = app.Status.ToString(),
                app.RejectedAt,
                app.DataPurgedAt,
                Purged = true
            });

            auditRecords.Add((app.Id, beforeJson, afterJson));
        }

        var purgedIds = candidates.Select(app => app.Id).ToArray();
        _db.TrustExchanges.RemoveRange(await _db.TrustExchanges.Where(e => purgedIds.Contains(e.ApplicationId)).ToListAsync(ct));
        _db.TrustExchangeEvents.RemoveRange(await _db.TrustExchangeEvents.Where(e => purgedIds.Contains(e.ApplicationId)).ToListAsync(ct));
        await _db.SaveChangesAsync(ct);

        var reason = $"GDPR art. 5(1)(e) rejected-applicant purge ({retentionDays}d window)";
        foreach (var (applicationId, beforeJson, afterJson) in auditRecords)
        {
            _logger.LogInformation(
                "Purged personal data and income-validation artifacts for rejected application {ApplicationId} (retention window: {RetentionDays} days)",
                applicationId,
                retentionDays);

            if (_auditLogService != null)
            {
                await _auditLogService.WriteAsync(
                    action: "application.gdpr_purge",
                    entityType: "Application",
                    entityId: applicationId.ToString(),
                    beforeJson: beforeJson,
                    afterJson: afterJson,
                    reason: reason,
                    ct: ct);
            }
        }

        return candidates.Count;
    }

    private void PurgeApplicationPersonalData(Application app, DateTime now, int retentionDays)
    {
        var originalTenantId = app.TenantId;
        var originalCoTenantUserId = app.CoTenantUserId;

        // Keep skeleton: Id, PropertyId, Status (Rejected), CreatedAt, UpdatedAt, RejectedAt, DataPurgedAt.
        // Erase applicant identifiers, presentation text, scheduling data, and income-validation artifacts.
        app.TenantId = Guid.Empty;
        app.TenantNif = null;
        app.Message = string.Empty;
        app.ShareProfile = false;
        app.TenantProposedDates = string.Empty;
        app.LandlordProposedDate = null;
        app.FinalVisitDate = null;

        app.IsIncomeValidationRequested = false;
        app.IncomeValidationRequestedAt = null;
        app.IncomeRangeId = null;
        app.IncomeValidatedAt = null;
        app.EmploymentType = null;
        app.IncomeValidationMethod = null;
        app.PayslipsProvidedCount = null;
        app.EmployerName = null;
        app.EmployerNif = null;
        app.EmploymentStartDate = null;

        app.CoTenantUserId = null;
        app.CoTenantJoinedAt = null;
        app.IsCoTenantIncomeValidationRequested = false;
        app.CoTenantIncomeValidationRequestedAt = null;
        app.CoTenantIncomeRangeId = null;
        app.CoTenantIncomeValidatedAt = null;
        app.CoTenantEmploymentType = null;
        app.CoTenantIncomeValidationMethod = null;
        app.CoTenantPayslipsProvidedCount = null;
        app.CoTenantEmployerName = null;
        app.CoTenantEmployerNif = null;
        app.CoTenantEmploymentStartDate = null;

        app.GuarantorId = null;
        app.GuarantorRequestNote = null;
        app.DataPurgedAt = now;

        foreach (var history in app.History)
        {
            if (history.ActorId == originalTenantId
                || (originalCoTenantUserId.HasValue && history.ActorId == originalCoTenantUserId.Value))
            {
                history.ActorId = Guid.Empty;
            }

            // Scrub message/event payload (may hold presentation text, proposed dates, or salary range labels)
            // while keeping the decision action name and timestamp for audit accountability.
            history.Message = null;
            history.EventData = null;
        }

        _db.ApplicationHistories.Add(new ApplicationHistory
        {
            Id = Guid.NewGuid(),
            ApplicationId = app.Id,
            ActorId = Guid.Empty,
            Action = "Dados Pessoais Purgados (RGPD)",
            Message = $"Dados pessoais e comprovativos purgados após {retentionDays} dias da rejeição (RGPD art. 5.º/1/e).",
            CreatedAt = now
        });

        foreach (var invite in app.CoTenantInvites)
        {
            invite.InviterUserId = Guid.Empty;
            invite.InviteeEmail = $"purged-{invite.Id:N}@redacted.local";
            invite.InviteeUserId = null;
            invite.DeclineReason = null;
            invite.CreatedFromIp = null;
            if (invite.Status == CoTenantInviteStatus.Pending)
                invite.Status = CoTenantInviteStatus.Expired;
        }

        foreach (var guarantor in app.Guarantors)
        {
            guarantor.UserId = null;
            guarantor.InvitedByUserId = Guid.Empty;
            guarantor.GuestEmail = $"purged-{guarantor.Id:N}@redacted.local";
            guarantor.GuestEmailBlindIndex = null;
            guarantor.GuestName = null;
            guarantor.GuestPhoneNumber = null;
            guarantor.GuestAddress = null;
            guarantor.GuestPostalCode = null;
            guarantor.GuestAccessToken = GuarantorService.BuildRevokedToken(guarantor.Id);
            guarantor.CreatedFromIp = null;
            guarantor.IdentityMatchEvidenceHash = null;
            guarantor.LandlordRequestNote = null;
            guarantor.RejectionReason = null;
            guarantor.DeclineReason = null;
            guarantor.IncomeRangeId = null;
            guarantor.IncomeValidatedAt = null;
            guarantor.EmploymentType = null;
            guarantor.IncomeValidationMethod = null;
            guarantor.PayslipsProvidedCount = null;
            guarantor.EmployerName = null;
            guarantor.EmployerNif = null;
            guarantor.EmploymentStartDate = null;
            if (guarantor.InviteStatus == GuarantorInviteStatus.Pending
                || guarantor.InviteStatus == GuarantorInviteStatus.Accepted)
            {
                guarantor.InviteStatus = GuarantorInviteStatus.Expired;
            }
        }
    }
}
