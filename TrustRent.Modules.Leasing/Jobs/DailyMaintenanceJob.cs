using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;
using PaymentStatus = TrustRent.Modules.Leasing.Models.PaymentStatus;
using PaymentType = TrustRent.Modules.Leasing.Models.PaymentType;

namespace TrustRent.Modules.Leasing.Jobs;

public interface IDailyMaintenanceJob
{
    Task ExecuteAsync();
}

public class DailyMaintenanceJob : IDailyMaintenanceJob
{
    private readonly LeasingDbContext _db;
    private readonly IReviewService _reviewService;
    private readonly INotificationService _notificationService;
    private readonly IStripePaymentService _paymentService;
    private readonly IMonthlyRentCollectionJob _monthlyRentCollectionJob;
    private readonly IArrearsService? _arrearsService;
    private readonly ILogger<DailyMaintenanceJob> _logger;
    private readonly IConfiguration _configuration;

    // Optional parameter preserved for unit-test compatibility; DI always injects IArrearsService.
    public DailyMaintenanceJob(
        LeasingDbContext db,
        IReviewService reviewService,
        INotificationService notificationService,
        IStripePaymentService paymentService,
        IMonthlyRentCollectionJob monthlyRentCollectionJob,
        ILogger<DailyMaintenanceJob> logger,
        IConfiguration configuration,
        IArrearsService? arrearsService = null)
    {
        _db = db;
        _reviewService = reviewService;
        _notificationService = notificationService;
        _paymentService = paymentService;
        _monthlyRentCollectionJob = monthlyRentCollectionJob;
        _logger = logger;
        _configuration = configuration;
        _arrearsService = arrearsService;
    }

    public async Task ExecuteAsync()
    {
        _logger.LogInformation("Daily maintenance job started at {Time}", DateTime.UtcNow);

        // G19: Rent collection runs at 6 AM (standalone Hangfire job), daily maintenance at 7 AM.
        // ProcessLeaseExpirations checks for current-month rent before expiring (G10).
        // No need to re-run rent collection here — the 6 AM job + idempotency handles it.

        await ProcessLeaseExpirations();
        await ProcessStuckAwaitingPaymentLeases();
        await ProcessLeaseRenewalNotifications();
        await ProcessQuarterlyLeaseReviews();
        await ProcessClosedTicketReviews();
        await _reviewService.ProcessExpiredReviewsAsync();
        await ProcessRenewalDecisions();
        await ProcessTerminationRequests();
        await ProcessHousingNeedReminders();
        await ProcessRentIncreases();
        await ProcessTaxRegistrationAlertsAsync();

        // ── Mora e resolução por incumprimento (Arts. 1041.º/1083.º/1084.º CC) ──
        await ProcessLateRentStates();
        await ProcessBreachResolutions();

        // G6: Send proactive card expiry warnings (only runs on the 1st of each month)
        await ProcessExpiringPaymentMethods();

        _logger.LogInformation("Daily maintenance job completed at {Time}", DateTime.UtcNow);
    }

    /// <summary>
    /// G19: Collect due rent before processing lease expirations.
    /// Delegates to MonthlyRentCollectionJob which handles day-of-month matching
    /// and split-payment edge cases.
    /// </summary>
    private async Task ProcessDueRentCollection()
    {
        try
        {
            await _monthlyRentCollectionJob.ExecuteAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during pre-expiration rent collection");
        }
    }

    /// <summary>
    /// Expire leases that have passed their end date.
    /// </summary>
    private async Task ProcessLeaseExpirations()
    {
        var expiredLeases = await _db.Leases
            .Where(l => l.Status == LeaseStatus.Active && l.EndDate <= DateTime.UtcNow)
            .ToListAsync();

        foreach (var lease in expiredLeases)
        {
            // G10: Before expiring, check if the current month's rent was collected.
            // If not, attempt collection first so the last month's rent is not lost.
            var today = DateTime.UtcNow.Date;
            var currentMonthStart = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var hasCurrentMonthPayment = await _db.Payments.AnyAsync(p =>
                p.LeaseId == lease.Id && p.Type == PaymentType.MonthlyRent
                && p.CreatedAt >= currentMonthStart
                && (p.Status == PaymentStatus.Succeeded
                    || p.Status == PaymentStatus.Processing
                    || p.Status == PaymentStatus.Pending));

            if (!hasCurrentMonthPayment)
            {
                _logger.LogWarning("Lease {LeaseId} expiring without current month rent collected — attempting collection", lease.Id);
                try
                {
                    await _paymentService.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, today);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to collect last month rent for expiring lease {LeaseId}", lease.Id);
                }
            }

            lease.Status = LeaseStatus.Expired;
            lease.UpdatedAt = DateTime.UtcNow;

            await _notificationService.SendNotificationAsync(
                lease.LandlordId, "LeaseExpired",
                "O seu contrato de arrendamento expirou.", lease.Id);
            await _notificationService.SendNotificationAsync(
                lease.TenantId, "LeaseExpired",
                "O seu contrato de arrendamento expirou.", lease.Id);

            _logger.LogInformation("Lease {LeaseId} expired", lease.Id);
        }

        if (expiredLeases.Count > 0)
            await _db.SaveChangesAsync();
    }

    /// <summary>
    /// Notify parties of leases stuck in AwaitingPayment beyond the configured timeout.
    /// Does NOT auto-cancel — notifies tenant and landlord so they can take action.
    /// Configurable via Lease:AwaitingPaymentTimeoutDays (default 30).
    /// </summary>
    private async Task ProcessStuckAwaitingPaymentLeases()
    {
        var timeoutDays = _configuration.GetValue<int>("Lease:AwaitingPaymentTimeoutDays", 30);
        var cutoff = DateTime.UtcNow.AddDays(-timeoutDays);

        var stuckLeases = await _db.Leases
            .Where(l => l.Status == LeaseStatus.AwaitingPayment && l.StartDate < cutoff)
            .ToListAsync();

        foreach (var lease in stuckLeases)
        {
            var message = "O contrato ainda não foi ativado. O pagamento inicial deve ser efetuado.";

            await _notificationService.SendNotificationAsync(
                lease.LandlordId, "LeaseActivationReminder", message, lease.Id);
            await _notificationService.SendNotificationAsync(
                lease.TenantId, "LeaseActivationReminder", message, lease.Id);

            _logger.LogInformation("Stuck AwaitingPayment lease {LeaseId} (start {StartDate}) — notified both parties",
                lease.Id, lease.StartDate);
        }

        if (stuckLeases.Count > 0)
            await _db.SaveChangesAsync();
    }

    /// <summary>
    /// Check active leases approaching their end date and send renewal notifications
    /// based on Portuguese law deadlines.
    /// </summary>
    private async Task ProcessLeaseRenewalNotifications()
    {
        var activeLeases = await _db.Leases
            .Where(l => l.Status == LeaseStatus.Active && l.AllowsRenewal)
            .ToListAsync();

        foreach (var lease in activeLeases)
        {
            // Check if we already sent a notification for this lease's current period
            var existingNotification = await _db.LeaseRenewalNotifications
                .AnyAsync(n => n.LeaseId == lease.Id && !n.Processed);

            if (existingNotification) continue;

            var legalDeadlineDays = GetLegalNotificationDays(lease.DurationMonths);
            var notificationDate = lease.EndDate.AddDays(-(legalDeadlineDays + 14)); // +14 days margin

            if (DateTime.UtcNow >= notificationDate && DateTime.UtcNow < lease.EndDate)
            {
                var notification = new LeaseRenewalNotification
                {
                    Id = Guid.NewGuid(),
                    LeaseId = lease.Id,
                    DeadlineDate = lease.EndDate.AddDays(-legalDeadlineDays),
                    LandlordNoticeDays = GetLandlordNoticeDays(lease.DurationMonths),
                    TenantNoticeDays = GetTenantNoticeDays(lease.DurationMonths)
                };

                _db.LeaseRenewalNotifications.Add(notification);

                var landlordMessage = $"O seu contrato de arrendamento termina em {(lease.EndDate - DateTime.UtcNow).Days} dias. Deseja renovar ou cancelar?";
                var tenantMessage = landlordMessage;

                await _notificationService.SendNotificationAsync(
                    lease.LandlordId, "LeaseRenewal", landlordMessage, lease.Id);

                await _notificationService.SendNotificationAsync(
                    lease.TenantId, "LeaseRenewal", tenantMessage, lease.Id);

                // Registar comunicações legais (sistema automático — IP "system")
                _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                {
                    LeaseId = lease.Id,
                    CommunicationType = "RenewalNotification",
                    SenderId = Guid.Empty, // Sistema
                    RecipientId = lease.LandlordId,
                    Content = landlordMessage,
                    SentAt = DateTime.UtcNow,
                    SenderIpAddress = "system",
                    RenewalNotificationId = notification.Id,
                    ContentHash = ComputeSha256(landlordMessage)
                });
                _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                {
                    LeaseId = lease.Id,
                    CommunicationType = "RenewalNotification",
                    SenderId = Guid.Empty,
                    RecipientId = lease.TenantId,
                    Content = tenantMessage,
                    SentAt = DateTime.UtcNow,
                    SenderIpAddress = "system",
                    RenewalNotificationId = notification.Id,
                    ContentHash = ComputeSha256(tenantMessage)
                });

                _logger.LogInformation("Sent renewal notification for lease {LeaseId}, deadline: {Deadline}",
                    lease.Id, notification.DeadlineDate);
            }
        }

        await _db.SaveChangesAsync();
    }

    /// <summary>
    /// Every 3 months from the lease start date, create review pairs for active leases.
    /// </summary>
    private async Task ProcessQuarterlyLeaseReviews()
    {
        var activeLeases = await _db.Leases
            .Where(l => l.Status == LeaseStatus.Active)
            .ToListAsync();

        foreach (var lease in activeLeases)
        {
            var monthsSinceStart = (int)((DateTime.UtcNow - lease.StartDate).TotalDays / 30.44);
            if (monthsSinceStart < 3) continue;

            // Check if it's time for a quarterly review (every 3 months)
            var quartersPassed = monthsSinceStart / 3;
            var nextReviewDate = lease.StartDate.AddMonths(quartersPassed * 3);

            // Only create if we're within the current quarter window (± 7 days)
            if (Math.Abs((DateTime.UtcNow - nextReviewDate).TotalDays) > 7) continue;

            try
            {
                await _reviewService.CreateLeaseReviewPairAsync(lease.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error creating quarterly review for lease {LeaseId}", lease.Id);
            }
        }
    }

    /// <summary>
    /// Create review pairs for recently closed tickets that don't have reviews yet.
    /// </summary>
    private async Task ProcessClosedTicketReviews()
    {
        var closedTickets = await _db.Tickets
            .Where(t => t.Status == TicketStatus.Closed)
            .ToListAsync();

        foreach (var ticket in closedTickets)
        {
            try
            {
                await _reviewService.CreateTicketReviewPairAsync(ticket.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error creating review for ticket {TicketId}", ticket.Id);
            }
        }
    }

    /// <summary>
    /// Process renewal notifications where both parties have responded.
    /// </summary>
    private async Task ProcessRenewalDecisions()
    {
        var pendingDecisions = await _db.LeaseRenewalNotifications
            .Where(n => !n.Processed
                && n.LandlordResponse != null && n.TenantResponse != null)
            .ToListAsync();

        foreach (var notification in pendingDecisions)
        {
            var lease = await _db.Leases.FindAsync(notification.LeaseId);
            if (lease == null) continue;

            if (notification.LandlordResponse == "Renew" && notification.TenantResponse == "Renew")
            {
                // Both want to renew — extend the lease
                var renewalMonths = lease.DurationMonths;

                // Proteção dos 3 anos (Art. 1096.º CC): contratos de habitação permanente
                // com duração < 3 anos devem ser estendidos até perfazer 3 anos totais
                if (lease.LeaseRegime == LeaseRegime.PermanentHousing)
                {
                    var totalMonthsSoFar = (int)((lease.EndDate - lease.CreatedAt).TotalDays / 30.44);
                    if (totalMonthsSoFar < 36)
                    {
                        renewalMonths = Math.Max(renewalMonths, 36 - totalMonthsSoFar);
                    }
                }

                lease.StartDate = lease.EndDate;
                lease.EndDate = lease.EndDate.AddMonths(renewalMonths);
                lease.RenewalDate = DateTime.UtcNow;
                lease.UpdatedAt = DateTime.UtcNow;

                await _notificationService.SendNotificationAsync(
                    lease.LandlordId, "LeaseRenewed",
                    $"O contrato foi renovado até {lease.EndDate:dd/MM/yyyy}.", lease.Id);
                await _notificationService.SendNotificationAsync(
                    lease.TenantId, "LeaseRenewed",
                    $"O contrato foi renovado até {lease.EndDate:dd/MM/yyyy}.", lease.Id);

                _logger.LogInformation("Lease {LeaseId} renewed until {EndDate}", lease.Id, lease.EndDate);
            }
            else
            {
                // At least one party wants to cancel
                // Proteção dos 3 anos (Art. 1097.º/3 CC): apenas o senhorio está bloqueado.
                // O inquilino pode sempre opor-se à renovação (Art. 1098.º CC).
                var totalMonths = (int)((lease.EndDate - lease.CreatedAt).TotalDays / 30.44);
                var tenantCancelled = notification.TenantResponse == "Cancel";
                var landlordCancelledWithinProtection = lease.LeaseRegime == LeaseRegime.PermanentHousing
                    && notification.LandlordResponse == "Cancel"
                    && !tenantCancelled
                    && totalMonths < 36;

                if (landlordCancelledWithinProtection)
                {
                    // Forçar renovação até perfazer 3 anos — senhorio não se pode opor
                    var renewalMonths = Math.Max(lease.DurationMonths, 36 - totalMonths);
                    lease.StartDate = lease.EndDate;
                    lease.EndDate = lease.EndDate.AddMonths(renewalMonths);
                    lease.RenewalDate = DateTime.UtcNow;
                    lease.UpdatedAt = DateTime.UtcNow;

                    await _notificationService.SendNotificationAsync(
                        lease.LandlordId, "LeaseAutoRenewed",
                        $"O contrato foi renovado automaticamente até {lease.EndDate:dd/MM/yyyy} (proteção de 3 anos, Art. 1097.º/3 CC).", lease.Id);
                    await _notificationService.SendNotificationAsync(
                        lease.TenantId, "LeaseAutoRenewed",
                        $"O contrato foi renovado automaticamente até {lease.EndDate:dd/MM/yyyy} (proteção de 3 anos, Art. 1097.º/3 CC).", lease.Id);

                    _logger.LogInformation("Lease {LeaseId} auto-renewed due to 3-year landlord protection until {EndDate}", lease.Id, lease.EndDate);
                }
                else
                {
                    // lease will expire naturally — tenant cancelled, or landlord cancelled after 3 years
                    lease.AllowsRenewal = false;
                    lease.UpdatedAt = DateTime.UtcNow;

                    var cancelledBy = notification.LandlordResponse == "Cancel" ? "senhorio" : "inquilino";

                    await _notificationService.SendNotificationAsync(
                        lease.LandlordId, "LeaseNotRenewed",
                        $"O contrato não será renovado. O {cancelledBy} optou por cancelar.", lease.Id);
                    await _notificationService.SendNotificationAsync(
                        lease.TenantId, "LeaseNotRenewed",
                        $"O contrato não será renovado. O {cancelledBy} optou por cancelar.", lease.Id);

                    _logger.LogInformation("Lease {LeaseId} will not be renewed — {Party} cancelled", lease.Id, cancelledBy);
                }
            }

            notification.Processed = true;
        }

        // Also process overdue notifications where deadline has passed
        var overdueNotifications = await _db.LeaseRenewalNotifications
            .Where(n => !n.Processed && n.DeadlineDate <= DateTime.UtcNow)
            .ToListAsync();

        foreach (var notification in overdueNotifications)
        {
            var lease = await _db.Leases.FindAsync(notification.LeaseId);
            if (lease == null) continue;

            if (notification.LandlordResponse == null && notification.TenantResponse == null)
            {
                // Neither responded — auto-renew if AllowsRenewal
                if (lease.AllowsRenewal)
                {
                    lease.StartDate = lease.EndDate;
                    lease.EndDate = lease.EndDate.AddMonths(lease.DurationMonths);
                    lease.RenewalDate = DateTime.UtcNow;
                    lease.UpdatedAt = DateTime.UtcNow;

                    await _notificationService.SendNotificationAsync(
                        lease.LandlordId, "LeaseAutoRenewed",
                        $"O contrato foi renovado automaticamente até {lease.EndDate:dd/MM/yyyy}.", lease.Id);
                    await _notificationService.SendNotificationAsync(
                        lease.TenantId, "LeaseAutoRenewed",
                        $"O contrato foi renovado automaticamente até {lease.EndDate:dd/MM/yyyy}.", lease.Id);
                }
            }
            else
            {
                // One responded, one didn't
                var anyCancel = notification.LandlordResponse == "Cancel" || notification.TenantResponse == "Cancel";
                if (anyCancel)
                {
                    // Proteção dos 3 anos (Art. 1097.º/3 CC): senhorio não se pode opor antes de 3 anos
                    var totalMonths = (int)((lease.EndDate - lease.CreatedAt).TotalDays / 30.44);
                    var tenantCancelled = notification.TenantResponse == "Cancel";
                    var landlordCancelledWithinProtection = lease.LeaseRegime == LeaseRegime.PermanentHousing
                        && notification.LandlordResponse == "Cancel"
                        && !tenantCancelled
                        && totalMonths < 36;

                    if (landlordCancelledWithinProtection)
                    {
                        // Forçar renovação — senhorio não se pode opor durante 3 anos
                        var renewalMonths = Math.Max(lease.DurationMonths, 36 - totalMonths);
                        lease.StartDate = lease.EndDate;
                        lease.EndDate = lease.EndDate.AddMonths(renewalMonths);
                        lease.RenewalDate = DateTime.UtcNow;
                        lease.UpdatedAt = DateTime.UtcNow;

                        await _notificationService.SendNotificationAsync(
                            lease.LandlordId, "LeaseAutoRenewed",
                            $"O contrato foi renovado automaticamente até {lease.EndDate:dd/MM/yyyy} (proteção de 3 anos, Art. 1097.º/3 CC).", lease.Id);
                        await _notificationService.SendNotificationAsync(
                            lease.TenantId, "LeaseAutoRenewed",
                            $"O contrato foi renovado automaticamente até {lease.EndDate:dd/MM/yyyy} (proteção de 3 anos, Art. 1097.º/3 CC).", lease.Id);

                        _logger.LogInformation("Lease {LeaseId} auto-renewed due to 3-year landlord protection (overdue) until {EndDate}", lease.Id, lease.EndDate);
                    }
                    else
                    {
                        // Tenant cancelled, or landlord cancelled after 3 years — lease expires
                        lease.AllowsRenewal = false;
                        lease.UpdatedAt = DateTime.UtcNow;
                    }
                }
                else if (lease.AllowsRenewal)
                {
                    lease.StartDate = lease.EndDate;
                    lease.EndDate = lease.EndDate.AddMonths(lease.DurationMonths);
                    lease.RenewalDate = DateTime.UtcNow;
                    lease.UpdatedAt = DateTime.UtcNow;
                }
            }

            notification.Processed = true;
        }

        if (pendingDecisions.Count > 0 || overdueNotifications.Count > 0)
            await _db.SaveChangesAsync();
    }

    /// <summary>
    /// Prazos legais de oposição à renovação para o senhorio (Art. 1097.º n.º 1 CC):
    /// ≥ 6 anos (≥ 72 meses): 240 dias; 1 a 6 anos (12–71 meses): 120 dias;
    /// 6 meses a 1 ano (6–11 meses): 60 dias; &lt; 6 meses: 1/3 da duração.
    /// </summary>
    public static int GetLandlordNoticeDays(int durationMonths)
    {
        return durationMonths switch
        {
            < 6 => (int)Math.Ceiling(durationMonths * 30.44 / 3),  // 1/3 da duração
            >= 6 and < 12 => 60,    // 6 meses a 1 ano
            >= 12 and < 72 => 120,  // 1 a 6 anos
            >= 72 => 240,           // 6+ anos
        };
    }

    /// <summary>
    /// Prazos legais de oposição à renovação para o inquilino (Art. 1098.º n.º 1 CC):
    /// ≥ 6 anos (≥ 72 meses): 120 dias; 1 a 6 anos (12–71 meses): 90 dias;
    /// 6 meses a 1 ano (6–11 meses): 60 dias; &lt; 6 meses: 1/3 da duração.
    /// </summary>
    public static int GetTenantNoticeDays(int durationMonths)
    {
        return durationMonths switch
        {
            < 6 => (int)Math.Ceiling(durationMonths * 30.44 / 3),  // 1/3 da duração
            >= 6 and < 12 => 60,    // 6 meses a 1 ano
            >= 12 and < 72 => 90,   // 1 a 6 anos
            >= 72 => 120,           // 6+ anos
        };
    }

    /// <summary>
    /// Retorna o MAIOR dos dois prazos (senhorio e inquilino) para garantir que a notificação
    /// é enviada com antecedência suficiente para ambas as partes.
    /// </summary>
    public static int GetLegalNotificationDays(int durationMonths)
    {
        return Math.Max(GetLandlordNoticeDays(durationMonths), GetTenantNoticeDays(durationMonths));
    }

    /// <summary>
    /// Processa pedidos de denúncia antecipada (EarlyTermination) e de necessidade de habitação
    /// (HousingNeed, Art. 1102.º CC) cuja data proposta de término já passou.
    /// Altera o estado do contrato para TerminatedEarly.
    /// Resoluções por incumprimento (BreachResolution) são processadas pelo
    /// ProcessBreachResolutions — aqui ficam de fora.
    /// </summary>
    private async Task ProcessTerminationRequests()
    {
        var dueRequests = await _db.LeaseTerminationRequests
            .Where(r => r.Status == "Pending"
                && (r.TerminationType == "EarlyTermination" || r.TerminationType == "HousingNeed")
                && r.ProposedTerminationDate <= DateTime.UtcNow)
            .ToListAsync();

        foreach (var request in dueRequests)
        {
            var lease = await _db.Leases.FindAsync(request.LeaseId);
            if (lease == null || lease.Status != LeaseStatus.Active)
            {
                request.Status = "Cancelled";
                request.ProcessedAt = DateTime.UtcNow;
                request.ProcessedByNote = "Contrato já não está ativo.";
                continue;
            }

            var isHousingNeed = request.TerminationType == "HousingNeed";

            lease.Status = LeaseStatus.TerminatedEarly;
            lease.UpdatedAt = DateTime.UtcNow;

            request.Status = "Completed";
            request.ProcessedAt = DateTime.UtcNow;
            request.ProcessedByNote = isHousingNeed
                ? "Denúncia para necessidade de habitação processada automaticamente na data comunicada (Art. 1102.º CC)."
                : "Denúncia antecipada processada automaticamente na data proposta.";

            var completionType = isHousingNeed ? "HousingNeedCompleted" : "EarlyTerminationCompleted";

            var content = isHousingNeed
                ? $"Denúncia para necessidade de habitação concluída (Art. 1102.º do Código Civil). " +
                  $"O contrato de arrendamento (Lease ID: {lease.Id}) terminou em {request.ProposedTerminationDate:dd/MM/yyyy} " +
                  $"por denúncia do senhorio para habitação própria. " +
                  (request.IndemnificationAmount.HasValue && request.IndemnificationAmount.Value > 0
                      ? $"Indemnização devida ao inquilino: {request.IndemnificationAmount.Value:F2}€ (12 rendas mensais — Art. 1102.º n.º 1 CC)."
                      : "Sem indemnização registada.")
                : $"Denúncia antecipada concluída. O contrato de arrendamento (Lease ID: {lease.Id}) " +
                  $"foi terminado antecipadamente em {request.ProposedTerminationDate:dd/MM/yyyy} " +
                  $"por pedido do inquilino (Art. 1098.º CC).";

            _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
            {
                LeaseId = lease.Id,
                CommunicationType = completionType,
                SenderId = Guid.Empty,
                RecipientId = lease.LandlordId,
                Content = content,
                SentAt = DateTime.UtcNow,
                SenderIpAddress = "system",
                ContentHash = ComputeSha256(content)
            });
            _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
            {
                LeaseId = lease.Id,
                CommunicationType = completionType,
                SenderId = Guid.Empty,
                RecipientId = lease.TenantId,
                Content = content,
                SentAt = DateTime.UtcNow,
                SenderIpAddress = "system",
                ContentHash = ComputeSha256(content)
            });

            var completedMessage = isHousingNeed
                ? $"O contrato terminou em {request.ProposedTerminationDate:dd/MM/yyyy} (denúncia para necessidade de habitação — Art. 1102.º CC)."
                : $"O contrato foi terminado antecipadamente em {request.ProposedTerminationDate:dd/MM/yyyy}.";

            await _notificationService.SendNotificationAsync(
                lease.LandlordId, "LeaseTerminatedEarly", completedMessage, lease.Id);
            await _notificationService.SendNotificationAsync(
                lease.TenantId, "LeaseTerminatedEarly", completedMessage, lease.Id);

            _logger.LogInformation("{TerminationType} processed for lease {LeaseId}, effective {Date}",
                request.TerminationType, lease.Id, request.ProposedTerminationDate);
        }

        if (dueRequests.Count > 0)
            await _db.SaveChangesAsync();
    }

    /// <summary>
    /// Art. 1102.º CC: lembrete da terminação por necessidade de habitação (30 dias antes),
    /// com a indemnização de 12 rendas registada no pedido. Idempotente por pedido: só envia se
    /// ainda não existir registo HousingNeedUpcomingTermination associado ao pedido.
    /// </summary>
    private async Task ProcessHousingNeedReminders()
    {
        var now = DateTime.UtcNow;
        var upcoming = await _db.LeaseTerminationRequests
            .Where(r => r.Status == "Pending" && r.TerminationType == "HousingNeed"
                && r.ProposedTerminationDate > now
                && r.ProposedTerminationDate <= now.AddDays(30))
            .ToListAsync();

        foreach (var request in upcoming)
        {
            var lease = await _db.Leases.FindAsync(request.LeaseId);
            if (lease == null || lease.Status != LeaseStatus.Active)
                continue;

            var requestIdToken = request.Id.ToString();
            var alreadyNotified = await _db.LegalCommunicationLogs
                .AnyAsync(l => l.LeaseId == lease.Id
                    && l.CommunicationType == "HousingNeedUpcomingTermination"
                    && (l.TerminationRequestId == request.Id || l.Content.Contains(requestIdToken)));
            if (alreadyNotified)
                continue;

            var daysLeft = Math.Max(0, (request.ProposedTerminationDate - now).Days);
            var indemnity = request.IndemnificationAmount ?? 0m;

            var content = $"Lembrete de terminação por necessidade de habitação (Art. 1102.º CC; Pedido: {request.Id}). " +
                $"O contrato termina em {request.ProposedTerminationDate:dd/MM/yyyy} (faltam {daysLeft} dias). " +
                $"Indemnização devida ao inquilino: {indemnity:F2}€ (12 rendas mensais — Art. 1102.º n.º 1 CC).";

            _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
            {
                LeaseId = lease.Id,
                TerminationRequestId = request.Id,
                CommunicationType = "HousingNeedUpcomingTermination",
                SenderId = Guid.Empty,
                RecipientId = lease.TenantId,
                Content = content,
                SentAt = now,
                SenderIpAddress = "system",
                ContentHash = ComputeSha256(content)
            });
            _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
            {
                LeaseId = lease.Id,
                TerminationRequestId = request.Id,
                CommunicationType = "HousingNeedUpcomingTermination",
                SenderId = Guid.Empty,
                RecipientId = lease.LandlordId,
                Content = content,
                SentAt = now,
                SenderIpAddress = "system",
                ContentHash = ComputeSha256(content)
            });

            await _notificationService.SendNotificationAsync(
                lease.TenantId, "HousingNeedUpcomingTermination",
                $"Lembrete: o contrato termina em {request.ProposedTerminationDate:dd/MM/yyyy} (necessidade de habitação — Art. 1102.º CC). Indemnização devida: {indemnity:F2}€.",
                lease.Id);
            await _notificationService.SendNotificationAsync(
                lease.LandlordId, "HousingNeedUpcomingTermination",
                $"Lembrete: o contrato termina em {request.ProposedTerminationDate:dd/MM/yyyy} (necessidade de habitação — Art. 1102.º CC).",
                lease.Id);

            _logger.LogInformation(
                "HousingNeed reminder sent for lease {LeaseId}, termination {Date}",
                lease.Id, request.ProposedTerminationDate);
        }

        if (upcoming.Count > 0)
            await _db.SaveChangesAsync();
    }

    /// <summary>
    /// Processa aumentos de renda cuja data efetiva já passou e não foram contestados.
    /// Aplica a nova renda ao contrato.
    /// </summary>
    private async Task ProcessRentIncreases()
    {
        var dueIncreases = await _db.RentIncreaseRequests
            .Where(r => r.Status == "Pending" && r.EffectiveDate <= DateTime.UtcNow && !r.Contested)
            .ToListAsync();

        foreach (var request in dueIncreases)
        {
            var lease = await _db.Leases.FindAsync(request.LeaseId);
            if (lease == null || lease.Status != LeaseStatus.Active)
            {
                request.Status = "Cancelled";
                request.ProcessedAt = DateTime.UtcNow;
                continue;
            }

            // Aplicar aumento
            var oldRent = lease.MonthlyRent;
            lease.MonthlyRent = request.ProposedRent;
            lease.UpdatedAt = DateTime.UtcNow;

            request.Status = "Effective";
            request.Applied = true;
            request.ProcessedAt = DateTime.UtcNow;

            var content = $"Atualização de renda aplicada automaticamente. " +
                $"Renda anterior: {oldRent:F2}€. Nova renda: {request.ProposedRent:F2}€ " +
                $"(aumento de {request.IncreasePercentage}%, coeficiente {request.CoefficientApplied}).";

            _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
            {
                LeaseId = lease.Id,
                CommunicationType = "RentIncreaseApplied",
                SenderId = Guid.Empty,
                RecipientId = lease.TenantId,
                Content = content,
                SentAt = DateTime.UtcNow,
                SenderIpAddress = "system",
                ContentHash = ComputeSha256(content)
            });
            _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
            {
                LeaseId = lease.Id,
                CommunicationType = "RentIncreaseApplied",
                SenderId = Guid.Empty,
                RecipientId = lease.LandlordId,
                Content = content,
                SentAt = DateTime.UtcNow,
                SenderIpAddress = "system",
                ContentHash = ComputeSha256(content)
            });

            await _notificationService.SendNotificationAsync(
                lease.LandlordId, "RentIncreaseApplied",
                $"A renda foi atualizada de {oldRent:F2}€ para {request.ProposedRent:F2}€.",
                lease.Id);
            await _notificationService.SendNotificationAsync(
                lease.TenantId, "RentIncreaseApplied",
                $"A renda foi atualizada de {oldRent:F2}€ para {request.ProposedRent:F2}€ a partir de hoje.",
                lease.Id);

            // Art. 1076.º n.º 2 do CC (Lei 56/2023): a caução não pode exceder 2 rendas mensais.
            // Um aumento de renda nunca agrava por si só uma caução conforme, mas apanha contratos
            // legados com caução acima do limite — avisar o senhorio em vez de quebrar o contrato.
            if (LeaseValidator.DepositExceedsCap(lease.MonthlyRent, lease.Deposit))
            {
                var depositCap = LeaseValidator.MaxDepositRentMultiplier * lease.MonthlyRent;
                var warning = $"A caução de {lease.Deposit:F2}€ excede o limite legal de 2 rendas mensais " +
                    $"({depositCap:F2}€) após a atualização da renda (Art. 1076.º n.º 2 do Código Civil, Lei 56/2023). " +
                    "A caução deve ser reduzida para manter o contrato conforme à lei.";

                await _notificationService.SendNotificationAsync(
                    lease.LandlordId, "DepositCapWarning", warning, lease.Id);

                _logger.LogWarning(
                    "Lease {LeaseId}: deposit {Deposit} exceeds legal cap {Cap} (2 x monthly rent) after rent increase to {NewRent}",
                    lease.Id, lease.Deposit, depositCap, lease.MonthlyRent);
            }

            _logger.LogInformation("Rent increase applied for lease {LeaseId}: {OldRent}€ → {NewRent}€",
                lease.Id, oldRent, request.ProposedRent);
        }

        if (dueIncreases.Count > 0)
            await _db.SaveChangesAsync();
    }

    private static string ComputeSha256(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    // ═══════════════════════════════════════════════════════════════════
    // ── Mora e resolução por incumprimento (Arts. 1041.º/1083.º/1084.º CC) ──
    // Região própria do motor legal de rendas em atraso (IArrearsService).
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// Mantém diariamente os estados de mora atualizados: contratos e pagamentos são
    /// marcados em mora quando o período de tolerância (Art. 1041.º n.º 2 CC, 8 dias)
    /// expira sem pagamento, e a mora é limpa quando as rendas são regularizadas.
    /// </summary>
    private async Task ProcessLateRentStates()
    {
        if (_arrearsService == null) return;

        try
        {
            await _arrearsService.UpdateLateStatesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating late rent states (Art. 1041.º CC)");
        }
    }

    /// <summary>
    /// <summary>
    /// Processa resoluções por incumprimento (Art. 1083.º n.º 3 CC) cujo prazo de
    /// sanação de 1 mês (Art. 1084.º CC) expirou sem pagamento: a resolução produz efeitos
    /// e o contrato termina. Se todas as rendas em atraso foram pagas antes da efetivação
    /// e o direito de sanação ainda não foi usado, sana automaticamente em vez de terminar.
    /// </summary>
    private async Task ProcessBreachResolutions()
    {
        var now = DateTime.UtcNow;
        var dueRequests = await _db.LeaseTerminationRequests
            .Where(r => r.TerminationType == "BreachResolution" && r.Status == "Pending"
                && ((r.CureDeadline != null && r.CureDeadline <= now)
                    || (r.CureDeadline == null && r.ProposedTerminationDate <= now)))
            .ToListAsync();

        foreach (var request in dueRequests)
        {
            var lease = await _db.Leases.FindAsync(request.LeaseId);
            if (lease == null || lease.Status != LeaseStatus.Active)
            {
                request.Status = "Cancelled";
                request.ProcessedAt = now;
                request.ProcessedByNote = "Contrato já não está ativo.";
                continue;
            }

            if (_arrearsService != null && !lease.BreachCureUsed)
            {
                var monthlyPayments = await _db.Payments
                    .Where(p => p.LeaseId == lease.Id && p.Type == PaymentType.MonthlyRent)
                    .ToListAsync();
                var ledger = _arrearsService.ComputeLedger(lease, monthlyPayments, now.Date);
                if (ledger.LateUnpaidMonths == 0)
                {
                    request.Status = "Cured";
                    request.CuredAt = now;
                    request.ProcessedAt = now;
                    request.ProcessedByNote = "Sanação automática (Art. 1084.º CC): rendas em atraso regularizadas dentro do prazo.";

                    lease.BreachCureUsed = true;
                    lease.BreachCureUsedAt = now;
                    lease.LateSince = null;
                    lease.UpdatedAt = now;

                    _db.LeaseHistories.Add(new LeaseHistory
                    {
                        LeaseId = lease.Id,
                        ActorId = Guid.Empty,
                        Action = "BreachCured",
                        Message = $"Resolução por incumprimento sanada automaticamente em {now:dd/MM/yyyy} (Art. 1084.º CC)."
                    });

                    await _notificationService.SendNotificationAsync(
                        lease.LandlordId, "BreachCured",
                        "O inquilino sanou a resolução por incumprimento dentro do prazo (Art. 1084.º CC). O contrato mantém-se em vigor.",
                        lease.Id);
                    await _notificationService.SendNotificationAsync(
                        lease.TenantId, "BreachCured",
                        "A resolução foi sanada e o contrato mantém-se em vigor.",
                        lease.Id);
                    continue;
                }
            }

            var effectiveDate = request.CureDeadline ?? request.ProposedTerminationDate;

            lease.Status = LeaseStatus.TerminatedEarly;
            lease.UpdatedAt = now;

            request.Status = "Completed";
            request.ProcessedAt = now;
            request.ProcessedByNote = request.CureDeadline.HasValue
                ? "Resolução por incumprimento efetivada: prazo de sanação de 1 mês (Art. 1084.º CC) expirou sem pagamento das rendas em atraso."
                : "Resolução por incumprimento efetivada: direito de sanação (Art. 1084.º CC) já havia sido utilizado anteriormente.";

            var content = $"Resolução por incumprimento concluída (Art. 1083.º n.º 3 do Código Civil). " +
                $"O contrato de arrendamento (Lease ID: {lease.Id}) foi resolvido pelo senhorio com fundamento " +
                $"em rendas em mora. " +
                $"A resolução produz efeitos a partir de {effectiveDate:dd/MM/yyyy}.";

            _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
            {
                LeaseId = lease.Id,
                CommunicationType = "BreachResolutionCompleted",
                SenderId = Guid.Empty,
                RecipientId = lease.LandlordId,
                Content = content,
                SentAt = now,
                SenderIpAddress = "system",
                ContentHash = ComputeSha256(content)
            });
            _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
            {
                LeaseId = lease.Id,
                CommunicationType = "BreachResolutionCompleted",
                SenderId = Guid.Empty,
                RecipientId = lease.TenantId,
                Content = content,
                SentAt = now,
                SenderIpAddress = "system",
                ContentHash = ComputeSha256(content)
            });

            _db.LeaseHistories.Add(new LeaseHistory
            {
                LeaseId = lease.Id,
                ActorId = Guid.Empty,
                Action = "BreachResolutionCompleted",
                Message = $"Resolução por incumprimento efetivada em {effectiveDate:dd/MM/yyyy} " +
                    "(Arts. 1083.º/1084.º CC)."
            });

            await _notificationService.SendNotificationAsync(
                lease.LandlordId, "LeaseResolvedForBreach",
                $"A resolução por incumprimento produziu efeitos: o contrato terminou em {effectiveDate:dd/MM/yyyy}.",
                lease.Id);
            await _notificationService.SendNotificationAsync(
                lease.TenantId, "LeaseResolvedForBreach",
                $"O contrato foi resolvido por incumprimento (rendas em mora) e terminou em {effectiveDate:dd/MM/yyyy}.",
                lease.Id);

            _logger.LogInformation("Breach resolution completed for lease {LeaseId}, effective {Date}",
                lease.Id, effectiveDate);
        }

        if (dueRequests.Count > 0)
            await _db.SaveChangesAsync();
    }

    /// <summary>
    /// G6: Proactive card expiry warning. Runs daily but only sends notifications on the 1st
    /// of each month to avoid spam. Checks all saved card payment methods and warns if the
    /// card expires in the current month or the next month.
    /// </summary>
    private async Task ProcessExpiringPaymentMethods()
    {
        var today = DateTime.UtcNow.Date;

        // Only run on the 1st of each month to avoid daily notification spam
        if (today.Day != 1) return;

        var expiringMethods = await _db.TenantPaymentMethods
            .Where(pm => pm.CardExpMonth.HasValue && pm.CardExpYear.HasValue)
            .ToListAsync();

        var currentMonth = today.Month;
        var currentYear = today.Year;
        var nextMonth = currentMonth == 12 ? 1 : currentMonth + 1;
        var nextMonthYear = currentMonth == 12 ? currentYear + 1 : currentYear;

        var notifiedCount = 0;

        foreach (var method in expiringMethods)
        {
            var expiresThisMonth = method.CardExpYear == currentYear && method.CardExpMonth == currentMonth;
            var expiresNextMonth = method.CardExpYear == nextMonthYear && method.CardExpMonth == nextMonth;

            if (expiresThisMonth || expiresNextMonth)
            {
                var last4 = method.CardLast4 ?? "—";
                var expDate = $"{method.CardExpMonth:D2}/{method.CardExpYear}";
                var brand = method.CardBrand ?? "cartão";
                var message = expiresThisMonth
                    ? $"O teu {brand} •••• {last4} expira este mês ({expDate}). Atualiza o método de pagamento para evitar falhas na cobrança da renda."
                    : $"O teu {brand} •••• {last4} expira no próximo mês ({expDate}). Atualiza o método de pagamento para evitar falhas na cobrança da renda.";

                await _notificationService.SendNotificationAsync(method.UserId, "payment", message, null);
                notifiedCount++;
            }
        }

        _logger.LogInformation("Processed expiring payment methods: {Total} cards checked, {Notified} notified", expiringMethods.Count, notifiedCount);
    }

    /// <summary>
    /// Calcula o prazo legal de comunicação do contrato na AT (Declaração Modelo 2) e pagamento
    /// do Imposto do Selo: último dia do mês seguinte ao do início do arrendamento (Portaria n.º 98-A/2015).
    /// </summary>
    public static DateTime GetTaxRegistrationDeadline(DateTime leaseStartDate)
    {
        var utcStart = leaseStartDate.Kind == DateTimeKind.Local
            ? leaseStartDate.ToUniversalTime()
            : leaseStartDate;
        var followingMonth = new DateTime(utcStart.Year, utcStart.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
        var lastDay = DateTime.DaysInMonth(followingMonth.Year, followingMonth.Month);
        return new DateTime(followingMonth.Year, followingMonth.Month, lastDay, 0, 0, 0, DateTimeKind.Utc);
    }

    /// <summary>
    /// Calcula o Imposto do Selo devido com a Declaração Modelo 2:
    /// 10% de uma renda mensal (Verba 2 da Tabela Geral do Imposto do Selo — TGIS).
    /// </summary>
    public static decimal CalculateImpostoDoSelo(decimal monthlyRent)
        => Math.Round(monthlyRent * 0.10m, 2, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Alerta senhorios e inquilinos sobre obrigações fiscais de contratos não registados na AT:
    /// - Prazo legal: fim do mês seguinte ao início do contrato (Portaria n.º 98-A/2015), não 30 dias fixos.
    /// - Patamares relativos ao prazo real:
    ///   • T-21 dias: lembrete inicial (sempre alcançável mesmo no intervalo mínimo de 28 dias, ex.: 31 jan → 28 fev).
    ///   • T-7 dias: lembrete urgente.
    ///   • T-0 dias: último dia do prazo legal.
    ///   • Após o prazo (&lt; 0 dias): alerta de prazo expirado ao senhorio (no 1.º dia em atraso detetado e semanalmente)
    ///     + nota informativa única ao inquilino sobre o direito à CLS no Portal das Finanças (Portaria n.º 106/2025/1).
    /// - Todos os alertas ao senhorio incluem o valor do Imposto do Selo (10% de uma renda mensal, Verba 2 TGIS / Portaria n.º 98-A/2015).
    /// - Contratos informais sem registo na AT recebem aviso fiscal persistente diário até regularização.
    /// </summary>
    public async Task ProcessTaxRegistrationAlertsAsync(DateTime? asOfUtc = null)
    {
        var now = (asOfUtc ?? DateTime.UtcNow).ToUniversalTime();
        var today = now.Date;
        var tomorrow = today.AddDays(1);
        var ptCulture = CultureInfo.GetCultureInfo("pt-PT");

        var unregisteredLeases = await _db.Leases
            .Where(l => l.Status == LeaseStatus.Active && !l.IsRegisteredWithTaxAuthority)
            .ToListAsync();

        var logsAdded = false;

        foreach (var lease in unregisteredLeases)
        {
            var deadline = GetTaxRegistrationDeadline(lease.StartDate);
            var stampDuty = CalculateImpostoDoSelo(lease.MonthlyRent);
            var deadlineStr = deadline.ToString("dd/MM/yyyy", ptCulture);
            var stampDutyStr = stampDuty.ToString("F2", ptCulture);
            var daysUntilDeadline = (deadline.Date - today).Days;

            // 1. Alertas ao senhorio relativos ao prazo real (Modelo 2 + Imposto do Selo)
            // Janelas de recuperação (catch-up): se o job falhar o dia exato, dispara na primeira execução dentro da janela.
            (int Days, string Content)? milestone = daysUntilDeadline switch
            {
                <= 21 and > 7 => (21, $"Lembrete fiscal: Submeta a Declaração Modelo 2 na AT até {deadlineStr} (fim do mês seguinte ao início, Portaria 98-A/2015). Imposto do Selo: {stampDutyStr}€ (10% de 1 renda, Verba 2 TGIS)."),
                <= 7 and > 0 => (7, $"⚠️ URGENTE: Faltam 7 dias para o prazo ({deadlineStr}) da Declaração Modelo 2 na AT (Portaria 98-A/2015). Liquide o Imposto do Selo de {stampDutyStr}€ (10% de 1 renda, Verba 2 TGIS)."),
                <= 0 => (0, $"⚠️ ÚLTIMO DIA: Hoje ({deadlineStr}) termina o prazo da Declaração Modelo 2 na AT (Portaria 98-A/2015) e pagamento do Imposto do Selo de {stampDutyStr}€ (10% de 1 renda, Verba 2 TGIS)."),
                _ => null
            };

            if (milestone is var (milestoneDays, content))
            {
                var milestoneType = $"TaxRegistrationAlert_T{milestoneDays}";
                var alreadySentMilestone = await _db.LegalCommunicationLogs
                    .AnyAsync(l => l.LeaseId == lease.Id && l.CommunicationType == milestoneType);

                if (!alreadySentMilestone)
                {
                    await _notificationService.SendNotificationAsync(
                        lease.LandlordId, "TaxRegistrationAlert", content, lease.Id);

                    _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                    {
                        LeaseId = lease.Id,
                        CommunicationType = milestoneType,
                        SenderId = Guid.Empty,
                        RecipientId = lease.LandlordId,
                        Content = content,
                        SentAt = now,
                        SenderIpAddress = "system",
                        ContentHash = ComputeSha256(content)
                    });
                    logsAdded = true;

                    _logger.LogInformation(
                        "Tax registration alert (T-{DaysRemaining}d, deadline {Deadline:yyyy-MM-dd}) sent for lease {LeaseId} to landlord {LandlordId}",
                        milestoneDays, deadline, lease.Id, lease.LandlordId);
                }
            }

            if (daysUntilDeadline < 0)
            {
                var daysOverdue = -daysUntilDeadline;
                var hasAnyOverdueAlert = await _db.LegalCommunicationLogs
                    .AnyAsync(l => l.LeaseId == lease.Id && l.CommunicationType == "TaxRegistrationOverdueAlert");
                var sentOverdueToday = await _db.LegalCommunicationLogs
                    .AnyAsync(l => l.LeaseId == lease.Id
                        && l.CommunicationType == "TaxRegistrationOverdueAlert"
                        && l.SentAt >= today && l.SentAt < tomorrow);

                if (!sentOverdueToday && (!hasAnyOverdueAlert || daysOverdue % 7 == 0))
                {
                    var overdueContent = $"🔴 PRAZO EXPIRADO: O prazo legal ({deadlineStr}, Portaria 98-A/2015) terminou sem registo na AT. Regularize a Declaração Modelo 2 e o Imposto do Selo de {stampDutyStr}€ (10% de 1 renda, Verba 2 TGIS).";

                    await _notificationService.SendNotificationAsync(
                        lease.LandlordId, "TaxRegistrationAlert", overdueContent, lease.Id);

                    _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                    {
                        LeaseId = lease.Id,
                        CommunicationType = "TaxRegistrationOverdueAlert",
                        SenderId = Guid.Empty,
                        RecipientId = lease.LandlordId,
                        Content = overdueContent,
                        SentAt = now,
                        SenderIpAddress = "system",
                        ContentHash = ComputeSha256(overdueContent)
                    });
                    logsAdded = true;

                    _logger.LogInformation(
                        "Overdue tax registration alert ({DaysOverdue}d past {Deadline:yyyy-MM-dd}) sent for lease {LeaseId} to landlord {LandlordId}",
                        daysOverdue, deadline, lease.Id, lease.LandlordId);
                }

                // 4. Informação ao inquilino sobre o direito a auto-declarar a CLS (Portaria n.º 106/2025/1)
                var clsSent = await _db.LegalCommunicationLogs
                    .AnyAsync(l => l.LeaseId == lease.Id && l.CommunicationType == "TenantClsGuidance");

                if (!clsSent)
                {
                    var clsContent = $"Informação fiscal (Portaria 106/2025/1): O prazo para registo do contrato nas Finanças ({deadlineStr}) expirou sem confirmação. Pode comunicar o contrato diretamente via CLS no Portal das Finanças.";

                    await _notificationService.SendNotificationAsync(
                        lease.TenantId, "TenantClsGuidance", clsContent, lease.Id);

                    _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                    {
                        LeaseId = lease.Id,
                        CommunicationType = "TenantClsGuidance",
                        SenderId = Guid.Empty,
                        RecipientId = lease.TenantId,
                        Content = clsContent,
                        SentAt = now,
                        SenderIpAddress = "system",
                        ContentHash = ComputeSha256(clsContent)
                    });
                    logsAdded = true;

                    _logger.LogInformation(
                        "Tenant CLS guidance sent for overdue unregistered lease {LeaseId} to tenant {TenantId}",
                        lease.Id, lease.TenantId);
                }
            }

            // 3. Aviso fiscal persistente para contratos informais sem registo na AT
            if (lease.ContractType == "Informal")
            {
                var informalWarningSentToday = await _db.LegalCommunicationLogs
                    .AnyAsync(l => l.LeaseId == lease.Id
                        && l.CommunicationType == "InformalLeaseFiscalWarning"
                        && l.SentAt >= today && l.SentAt < tomorrow);

                if (!informalWarningSentToday)
                {
                    var informalContent = $"Aviso fiscal: Contrato informal sem registo na AT. A Declaração Modelo 2 e o Imposto do Selo de {stampDutyStr}€ (10% de 1 renda, Verba 2 TGIS) são devidos até {deadlineStr} (Portaria 98-A/2015).";

                    await _notificationService.SendNotificationAsync(
                        lease.LandlordId, "InformalLeaseFiscalWarning", informalContent, lease.Id);

                    _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                    {
                        LeaseId = lease.Id,
                        CommunicationType = "InformalLeaseFiscalWarning",
                        SenderId = Guid.Empty,
                        RecipientId = lease.LandlordId,
                        Content = informalContent,
                        SentAt = now,
                        SenderIpAddress = "system",
                        ContentHash = ComputeSha256(informalContent)
                    });
                    logsAdded = true;

                    _logger.LogInformation(
                        "Persistent informal lease fiscal warning sent for lease {LeaseId} to landlord {LandlordId}",
                        lease.Id, lease.LandlordId);
                }
            }
        }

        if (logsAdded)
            await _db.SaveChangesAsync();
    }
}
