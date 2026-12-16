using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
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
    private readonly ICatalogAccessService? _catalog;
    private readonly IEmailService? _email;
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
        IArrearsService? arrearsService = null, ICatalogAccessService? catalog = null, IEmailService? email = null)
    {
        _db = db;
        _reviewService = reviewService;
        _notificationService = notificationService;
        _paymentService = paymentService;
        _monthlyRentCollectionJob = monthlyRentCollectionJob;
        _logger = logger;
        _configuration = configuration;
        _arrearsService = arrearsService;
        _catalog = catalog;
        _email = email;
    }

    public async Task ExecuteAsync()
    {
        _logger.LogInformation("Daily maintenance job started at {Time}", DateTime.UtcNow);

        await new LeaseBoundaryProcessor(_db, _notificationService, _logger).ProcessAsync(LeaseDecisionPolicy.Today);
        await new LeaseBoundaryProcessor(_db, _notificationService, _logger).RemindTemporaryAsync(LeaseDecisionPolicy.Today);
        await HandoverPolicy.ProcessAsync(_db, DateOnly.FromDateTime(LeaseDecisionPolicy.Today), _notificationService,
            _logger, _catalog, _email);
        await ProcessStuckAwaitingPaymentLeases();
        await ProcessLeaseRenewalNotifications();
        await ProcessQuarterlyLeaseReviews();
        await ProcessClosedTicketReviews();
        await _reviewService.ProcessExpiredReviewsAsync();
        await ProcessHousingNeedReminders();
        await ProcessTaxRegistrationAlertsAsync();

        // ── Mora e resolução por incumprimento (Arts. 1041.º/1083.º/1084.º CC) ──
        await ProcessLateRentStates();
        await ProcessBreachResolutions();

        // G6: Send proactive card expiry warnings (only runs on the 1st of each month)
        await ProcessExpiringPaymentMethods();

        _logger.LogInformation("Daily maintenance job completed at {Time}", DateTime.UtcNow);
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

            if (lease.IsOpenEnded) continue;
            var (landlordDays, tenantDays) = LeaseDecisionPolicy.NoticeDays(lease);
            var legalDeadlineDays = Math.Max(landlordDays, tenantDays);
            var notificationDate = lease.EndDate.AddDays(-(legalDeadlineDays + 14)); // +14 days margin

            if (LeaseDecisionPolicy.Today >= notificationDate.Date && LeaseDecisionPolicy.Today < lease.EndDate.Date)
            {
                var notification = new LeaseRenewalNotification
                {
                    Id = Guid.NewGuid(),
                    LeaseId = lease.Id,
                    TermEnd = lease.EndDate,
                    DeadlineDate = lease.EndDate.AddDays(-legalDeadlineDays),
                    LandlordNoticeDays = landlordDays,
                    TenantNoticeDays = tenantDays
                };

                _db.LeaseRenewalNotifications.Add(notification);

                var landlordMessage = $"O período atual do arrendamento termina em {lease.EndDate:dd/MM/yyyy}. Consulte os prazos e as opções de renovação.";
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
                    Content = landlordMessage,
                    SentAt = DateTime.UtcNow,
                    SenderIpAddress = "system",
                    RenewalNotificationId = notification.Id,
                    ContentHash = ComputeSha256(landlordMessage)
                });

                try { await _db.SaveChangesAsync(); }
                catch (DbUpdateException ex) when (ex.InnerException is PostgresException
                    { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_LeaseRenewalNotifications_LeaseId_TermEnd" })
                {
                    _db.ChangeTracker.Clear();
                    continue;
                }

                foreach (var recipient in new[] { lease.LandlordId, lease.TenantId })
                {
                    try { await _notificationService.SendNotificationAsync(recipient, "LeaseRenewal", landlordMessage, lease.Id); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Renewal reminder failed for {LeaseId}", lease.Id); }
                }
            }
        }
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
            var lease = await _db.Leases.Include(l => l.Disputes).FirstOrDefaultAsync(l => l.Id == request.LeaseId);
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
                $"Data proposta para análise em {request.ProposedTerminationDate:dd/MM/yyyy} (faltam {daysLeft} dias). " +
                $"Indemnização estimada para o inquilino — {indemnity:F2}€ (12 rendas mensais — Art. 1102.º n.º 1 CC).";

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
                $"A data proposta de {request.ProposedTerminationDate:dd/MM/yyyy} por necessidade de habitação requer análise. Indemnização estimada — {indemnity:F2}€.",
                lease.Id);
            await _notificationService.SendNotificationAsync(
                lease.LandlordId, "HousingNeedUpcomingTermination",
                $"A data proposta de {request.ProposedTerminationDate:dd/MM/yyyy} por necessidade de habitação requer análise.",
                lease.Id);

            _logger.LogInformation(
                "HousingNeed reminder sent for lease {LeaseId}, termination {Date}",
                lease.Id, request.ProposedTerminationDate);
        }

        if (upcoming.Count > 0)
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

    // Timely settlement can cure an eligible arrears case. Unresolved cases require review.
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
            var lease = await _db.Leases.Include(l => l.Disputes).FirstOrDefaultAsync(l => l.Id == request.LeaseId);
            if (lease?.Status == LeaseStatus.ManagementEnded) continue;
            if (lease == null || lease.Status != LeaseStatus.Active)
            {
                request.Status = "Cancelled";
                request.ProcessedAt = now;
                request.ProcessedByNote = "Contrato já não está ativo.";
                continue;
            }

            if (_arrearsService != null && !lease.BreachCureUsed && request.CureDeadline.HasValue && request.DisputedAt == null)
            {
                var monthlyPayments = await _db.Payments
                    .Where(p => p.LeaseId == lease.Id && p.Type == PaymentType.MonthlyRent)
                    .ToListAsync();
                var paidInTime = monthlyPayments.Where(p => (p.PaidAt ?? p.CreatedAt) <= request.CureDeadline.Value).ToList();
                var increases = await _db.RentIncreaseRequests.AsNoTracking()
                    .Where(r => r.LeaseId == lease.Id && r.Applied).ToListAsync();
                var ledger = _arrearsService.ComputeLedger(lease, paidInTime, request.CureDeadline.Value.Date, increases);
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

            request.Status = "NeedsReview";
            request.ProcessedByNote = "Verificar o fundamento, os pagamentos, a entrega e os destinatários antes de decidir.";
            _db.LeaseHistories.Add(new LeaseHistory
            {
                LeaseId = lease.Id, ActorId = Guid.Empty, Action = "BreachReview",
                Message = "Resolução por incumprimento remetida para análise. O estado do arrendamento mantém-se."
            });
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
                    var informalContent = $"Aviso fiscal: Registo na AT ainda não confirmado na WeKaza. A Declaração Modelo 2 e o Imposto do Selo de {stampDutyStr}€ (10% de 1 renda, Verba 2 TGIS) são devidos até {deadlineStr} (Portaria 98-A/2015).";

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
