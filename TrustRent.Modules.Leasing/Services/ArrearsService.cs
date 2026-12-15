using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

/// <summary>Rent arrears and breach evidence under CC arts. 1041, 1083 and 1084.</summary>
public class ArrearsService : IArrearsService
{
    private readonly LeasingDbContext _db;
    private readonly INotificationService _notificationService;
    private readonly ILogger<ArrearsService> _logger;

    private readonly int _graceDays;
    private readonly decimal _indemnityPercent;
    private readonly bool _indemnityEnabled;
    private readonly int _resolutionArrearsMonths;
    private readonly int _frequencyWindowMonths;
    private readonly int _frequencyMaxEvents;
    private readonly int _frequencyNoticeThreshold;

    public ArrearsService(
        LeasingDbContext db,
        INotificationService notificationService,
        IConfiguration configuration,
        ILogger<ArrearsService> logger)
    {
        _db = db;
        _notificationService = notificationService;
        _logger = logger;

        _graceDays = configuration.GetValue("Lease:RentGraceDays", 8);
        _indemnityPercent = configuration.GetValue("Lease:LatePaymentIndemnityPercent", 20m);
        _indemnityEnabled = configuration.GetValue("Lease:LatePaymentIndemnityEnabled", true);
        _resolutionArrearsMonths = configuration.GetValue("Lease:BreachResolutionArrearsMonths", 3);
        _frequencyWindowMonths = configuration.GetValue("Lease:LateFrequencyWindowMonths", 12);
        _frequencyMaxEvents = configuration.GetValue("Lease:LateFrequencyMaxEvents", 4);
        _frequencyNoticeThreshold = configuration.GetValue("Lease:LateFrequencyNoticeThreshold", 3);
    }

    // ===================================================================
    // Mapa de mora (arrears ledger)
    // ===================================================================

    public async Task<ArrearsLedgerDto?> GetArrearsLedgerAsync(Guid leaseId)
    {
        var lease = await _db.Leases.Include(l => l.Disputes).FirstOrDefaultAsync(l => l.Id == leaseId);
        if (lease == null) return null;

        var payments = await GetMonthlyPaymentsAsync(leaseId);
        var ledger = ComputeLedger(lease, payments, DateTime.UtcNow.Date, await GetIncreasesAsync(leaseId));
        await ExcludeSystemNoticesAsync(ledger);

        var pending = await _db.LeaseTerminationRequests
            .Where(r => r.LeaseId == leaseId && r.TerminationType == "BreachResolution" &&
                (r.Status == "Pending" || r.Status == "NeedsReview"))
            .OrderByDescending(r => r.RequestedAt)
            .FirstOrDefaultAsync();

        if (pending != null)
        {
            var effectiveDeadline = lease.BreachCureUsed ? null : pending.CureDeadline;
            ledger.CanCure = pending.Status == "Pending" && !pending.DisputedAt.HasValue && effectiveDeadline >= DateTime.UtcNow;
            ledger.CureDeadline = effectiveDeadline;
            ledger.PendingBreachResolution = new BreachResolutionInfoDto
            {
                Id = pending.Id,
                RequestedAt = pending.RequestedAt,
                CureDeadline = effectiveDeadline,
                Status = pending.Status
            };
        }

        return ledger;
    }

    /// <summary>
    /// Cálculo puro do mapa de mora. Um mês vencido conta como "não pago"; entra em mora
    /// quando o período de tolerância (Art. 1041.º n.º 2 CC) expira sem pagamento.
    /// </summary>
    public ArrearsLedgerDto ComputeLedger(Lease lease, IReadOnlyList<Payment> monthlyPayments, DateTime asOfUtc,
        IReadOnlyList<RentIncreaseRequest>? increases = null)
    {
        var asOf = asOfUtc.Date;
        var isSplitConfigured = lease.CoTenantId.HasValue && lease.TenantSharePercentage.HasValue;
        var history = increases?.Where(r => r.Applied && r.LeaseId == lease.Id).OrderBy(r => r.EffectiveDate).ToList();
        var settled = monthlyPayments.Where(p => p.Status == PaymentStatus.Succeeded
            && (p.PaidAt ?? p.CreatedAt).Date <= asOf).ToLookup(RentSchedule.BillingPeriod);

        var ledger = new ArrearsLedgerDto
        {
            LeaseId = lease.Id,
            GraceDays = _graceDays,
            IndemnityPercent = _indemnityPercent,
            IndemnityEnabled = _indemnityEnabled,

            CureUsed = lease.BreachCureUsed,
            CureUsedAt = lease.BreachCureUsedAt
        };

        foreach (var (year, month) in EnumerateBillableMonths(lease, asOf))
        {
            var periodStart = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc);
            var dueDate = RentSchedule.DueDate(lease, periodStart);
            if (dueDate > asOf || !RentSchedule.IsBillable(lease, periodStart) || RentDisputePolicy.Held(lease, dueDate)) continue;

            // The first subsequent increase records the rate before that increase.
            var rent = history?.FirstOrDefault(r => r.EffectiveDate.Date > dueDate)?.CurrentRent ?? lease.MonthlyRent;
            var expectedPayers = RentSchedule.GetExpectedPayers(lease, rent);
            var periodSucceeded = settled[periodStart].OrderByDescending(p => p.PaidAt ?? p.CreatedAt).ToList();
            var outstanding = isSplitConfigured
                ? expectedPayers.Where(payer => !periodSucceeded.Any(p => p.TenantId == payer.TenantId))
                    .Sum(payer => payer.Amount)
                : periodSucceeded.Count == 0 ? rent : 0m;
            var paid = outstanding == 0;
            var latestSucceeded = periodSucceeded.FirstOrDefault();

            // Art. 1083.º n.º 4 e n.º 6 CC: um período conta como "atraso" quando a tolerância expirou
            // sem pagamento integral — incluindo períodos pagos só depois de a tolerância expirar.
            var graceDeadline = dueDate.AddDays(_graceDays);
            var paidByGrace = isSplitConfigured
                ? expectedPayers.All(payer => periodSucceeded.Any(p =>
                    p.TenantId == payer.TenantId && (p.PaidAt ?? p.CreatedAt).Date <= graceDeadline))
                : periodSucceeded.Any(p => (p.PaidAt ?? p.CreatedAt).Date <= graceDeadline);
            var isLateEvent = !paidByGrace && asOf > graceDeadline;

            // Art. 1041.º n.º 2 CC: pagamento dentro da tolerância extingue a penalidade.
            // Dia 8 após o vencimento ainda extingue; a partir do dia 9 há mora.
            var isLate = !paid && asOf > dueDate.AddDays(_graceDays);
            var daysOverdue = paid ? 0 : (asOf - dueDate).Days;

            ledger.Periods.Add(new ArrearsPeriodDto
            {
                Year = year,
                Month = month,
                DueDate = dueDate,
                AmountDue = outstanding,
                Paid = paid,
                PaidAt = paid ? latestSucceeded?.PaidAt : null,
                DaysOverdue = daysOverdue,
                IsLate = isLate
            });

            if (!paid)
            {
                ledger.CumulativeUnpaidMonths++;
                ledger.UnpaidMonths.Add(new UnpaidMonthDto
                {
                    Period = $"{year:D4}-{month:D2}",
                    Year = year,
                    Month = month,
                    DueDate = dueDate,
                    Amount = outstanding,
                    DaysOverdue = daysOverdue,
                    IsLate = isLate
                });

                if (isLate)
                {
                    ledger.LateUnpaidMonths++;
                    ledger.TotalArrearsAmount += outstanding;
                }
            }

            if (isLateEvent && graceDeadline > asOf.AddMonths(-_frequencyWindowMonths))
            {
                ledger.LateEvents.Add(new ArrearsLateEventDto
                {
                    Period = $"{year:D4}-{month:D2}",
                    Year = year,
                    Month = month,
                    DueDate = dueDate,
                    GraceDeadline = graceDeadline,
                    PaidAt = paid ? (latestSucceeded?.PaidAt ?? latestSucceeded?.CreatedAt) : null,
                    StillUnpaid = !paid
                });
            }
        }

        // Sequência atual de meses consecutivos sem pagamento, contada do mês mais recente.
        for (var i = ledger.Periods.Count - 1; i >= 0; i--)
        {
            if (ledger.Periods[i].Paid) break;
            ledger.ConsecutiveMissedMonths++;
        }

        ledger.IsLate = ledger.LateUnpaidMonths > 0;
        ledger.LateSince = ledger.UnpaidMonths.FirstOrDefault(m => m.IsLate)?.DueDate.AddDays(_graceDays + 1);

        // Art. 1041.º n.º 1 CC: indemnização de 20% sobre as rendas em mora (configurável).
        ledger.IndemnityAmount = _indemnityEnabled
            ? Math.Round(ledger.TotalArrearsAmount * _indemnityPercent / 100m, 2, MidpointRounding.AwayFromZero)
            : 0m;

        // Art. 1041.º n.º 3 CC: com rendas + indemnização em atraso, o senhorio pode
        // recusar rendas subsequentes.
        ledger.LandlordMayRefuseSubsequentRent = ledger.IsLate;

        // Art. 1083.º n.º 3 CC: ≥3 meses de rendas em mora = justa causa de resolução.
        ledger.IsResolutionEligible = ledger.UnpaidMonths.Any(m =>
            m.IsLate && m.DueDate.AddMonths(_resolutionArrearsMonths) <= asOf);

        // Art. 1083.º n.º 4 e n.º 6 CC: contador rolante de atrasos (12 meses) e elegibilidade da
        // resolução por repetição de atrasos — mais de 4 atrasos E aviso escrito por registo (n.º 6).
        ledger.LateEvents12Months = ledger.LateEvents.Count;
        ledger.RegisteredNoticeSentAt = lease.RegisteredLatePaymentNoticeSentAt;
        ledger.FrequencyResolutionEligible =
            ledger.LateEvents12Months > _frequencyMaxEvents
            && lease.RegisteredLatePaymentNoticeSentAt is DateTime notified
            && notified.Date <= asOf
            && ledger.LateEvents.Count(e => e.GraceDeadline < notified.Date) >= _frequencyNoticeThreshold
            && ledger.LateEvents.Any(e => e.GraceDeadline >= notified.Date);

        return ledger;
    }

    private static IEnumerable<(int Year, int Month)> EnumerateBillableMonths(Lease lease, DateTime asOf)
    {
        var first = new DateTime(lease.StartDate.Year, lease.StartDate.Month, 1)
            .AddMonths(1);
        var last = new DateTime(asOf.Year, asOf.Month, 1);

        var cursor = first;
        while (cursor <= last)
        {
            yield return (cursor.Year, cursor.Month);
            cursor = cursor.AddMonths(1);
        }
    }

    private async Task ExcludeSystemNoticesAsync(ArrearsLedgerDto ledger)
    {
        if (ledger.RegisteredNoticeSentAt.HasValue && await _db.LegalCommunicationLogs.AnyAsync(log =>
            log.LeaseId == ledger.LeaseId && log.CommunicationType == "LatePaymentRegisteredNotice"
            && log.SenderIpAddress == "system" && log.SentAt == ledger.RegisteredNoticeSentAt))
        {
            ledger.RegisteredNoticeSentAt = null;
            ledger.FrequencyResolutionEligible = false;
        }
    }

    private async Task<List<RentIncreaseRequest>> GetIncreasesAsync(Guid leaseId) =>
        await _db.RentIncreaseRequests.AsNoTracking().Where(r => r.LeaseId == leaseId && r.Applied)
            .OrderBy(r => r.EffectiveDate).ToListAsync();

    private async Task<List<Payment>> GetMonthlyPaymentsAsync(Guid leaseId)
        => await _db.Payments
            .Where(p => p.LeaseId == leaseId && p.Type == PaymentType.MonthlyRent)
            .ToListAsync();

    // ===================================================================
    // Estados de mora (executado diariamente pelo DailyMaintenanceJob)
    // ===================================================================

    public async Task UpdateLateStatesAsync(DateTime? asOfUtc = null)
    {
        var now = asOfUtc ?? DateTime.UtcNow;
        var asOf = now.Date;

        var activeLeases = await _db.Leases.Include(l => l.Disputes)
            .Where(l => l.Status == LeaseStatus.Active && l.EndDate > asOf)
            .ToListAsync();

        var leaseIds = activeLeases.Select(l => l.Id).ToList();
        var payments = await _db.Payments
            .Where(p => leaseIds.Contains(p.LeaseId) && p.Type == PaymentType.MonthlyRent)
            .ToListAsync();

        var increases = (await _db.RentIncreaseRequests.AsNoTracking()
            .Where(r => leaseIds.Contains(r.LeaseId) && r.Applied).ToListAsync()).ToLookup(r => r.LeaseId);
        var pendingBreachRequests = await _db.LeaseTerminationRequests
            .Where(r => leaseIds.Contains(r.LeaseId)
                && r.TerminationType == "BreachResolution"
                && r.Status == "Pending")
            .ToListAsync();

        var changed = false;

        foreach (var lease in activeLeases)
        {
            var leasePayments = payments.Where(p => p.LeaseId == lease.Id).ToList();
            var ledger = ComputeLedger(lease, leasePayments, asOf, increases[lease.Id].ToList());

            // Deteção automática de sanação: se as rendas em atraso foram pagas via Stripe
            // dentro do prazo de 1 mês e o direito de sanação ainda não foi usado, sanar.
            var pendingBreach = pendingBreachRequests
                .Where(r => r.LeaseId == lease.Id)
                .OrderByDescending(r => r.RequestedAt)
                .FirstOrDefault();

            if (pendingBreach != null && pendingBreach.DisputedAt == null
                && !lease.BreachCureUsed
                && ledger.LateUnpaidMonths == 0
                && pendingBreach.CureDeadline >= now)
            {
                await MarkBreachCuredAsync(
                    lease, pendingBreach, lease.TenantId, now,
                    "system", null,
                    "Sanação automática (Art. 1084.º CC): rendas em atraso regularizadas dentro do prazo de 1 mês.");
                changed = true;
            }

            // An in-app reminder is never evidence of registered delivery.
            if (ledger.LateEvents12Months >= _frequencyNoticeThreshold
                && lease.RegisteredLatePaymentNoticeSentAt == null
                && !await _db.LegalCommunicationLogs.AnyAsync(log => log.LeaseId == lease.Id
                    && log.CommunicationType == "LatePaymentNoticeReminder"))
            {
                const string reminder = "Após o terceiro atraso, se pretende invocar a repetição de atrasos, " +
                    "informe o inquilino dessa intenção por carta registada com aviso de receção " +
                    "(Art. 1083.º n.º 4 e Art. 1083.º n.º 6 do Código Civil). Guarde o comprovativo.";
                _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                {
                    LeaseId = lease.Id, CommunicationType = "LatePaymentNoticeReminder",
                    SenderId = Guid.Empty, RecipientId = lease.LandlordId, Content = reminder,
                    SentAt = now, SenderIpAddress = "system", ContentHash = ComputeSha256(reminder)
                });
                changed = true;
                await _notificationService.SendNotificationAsync(lease.LandlordId,
                    "LatePaymentNoticeReminder", reminder, lease.Id);
            }

            if (ledger.IsLate)
            {
                // Início da mora: dia seguinte ao fim da tolerância do primeiro mês em mora.
                var moraStart = ledger.Periods.Where(p => p.IsLate).Min(p => p.DueDate).AddDays(_graceDays + 1);

                if (lease.LateSince != moraStart)
                {
                    lease.LateSince = moraStart;
                    lease.UpdatedAt = DateTime.UtcNow;
                    changed = true;

                    _logger.LogInformation("Lease {LeaseId} entrou em mora em {MoraStart} (Art. 1041.º CC)",
                        lease.Id, moraStart);

                    var message = $"A renda não foi paga dentro do período de tolerância de {_graceDays} dias " +
                        $"(Art. 1041.º n.º 2 do Código Civil). Rendas em mora: {ledger.LateUnpaidMonths}. " +
                        $"Total em atraso: {ledger.TotalArrearsAmount:F2}€" +
                        (ledger.IndemnityAmount > 0
                            ? $" (indemnização legal de {ledger.IndemnityPercent:F0}%: {ledger.IndemnityAmount:F2}€, Art. 1041.º n.º 1 CC)."
                            : ".");

                    await _notificationService.SendNotificationAsync(lease.TenantId, "RentLate", message, lease.Id);
                    if (lease.GuarantorUserId.HasValue || lease.GuarantorRecordId.HasValue)
                        message += " A fiança exige que notifique o fiador da mora e das quantias em dívida nos 90 dias seguintes ao fim da tolerância (Art. 1041.º, n.os 5 e 6).";
                    await _notificationService.SendNotificationAsync(lease.LandlordId, "RentLate", message, lease.Id);
                }

                // Marca as tentativas de pagamento dos períodos em mora.
                foreach (var period in ledger.Periods.Where(p => p.IsLate))
                {
                    var periodStart = new DateTime(period.Year, period.Month, 1, 0, 0, 0, DateTimeKind.Utc);

                    foreach (var payment in leasePayments.Where(p =>
                        p.Status != PaymentStatus.Succeeded
                        && p.MarkedLateAt == null
                        && RentSchedule.BillingPeriod(p) == periodStart))
                    {
                        payment.MarkedLateAt = DateTime.UtcNow;
                        payment.UpdatedAt = DateTime.UtcNow;
                        changed = true;
                    }
                }
            }
            else if (lease.LateSince != null)
            {
                // Todas as rendas vencidas foram pagas — a mora extingue-se.
                lease.LateSince = null;
                lease.UpdatedAt = DateTime.UtcNow;
                changed = true;

                _logger.LogInformation("Lease {LeaseId} saiu de mora — rendas em atraso regularizadas", lease.Id);
            }
        }

        if (changed)
            await _db.SaveChangesAsync();
    }

    // ===================================================================
    // Resolução por incumprimento (Art. 1083.º CC) e sanação (Art. 1084.º CC)
    // ===================================================================

    public async Task<LeaseTerminationRequest> RequestBreachResolutionAsync(Guid leaseId, Guid requestedBy,
        string? reason, string? requesterIpAddress, string? requesterUserAgent, bool isAdmin = false,
        BreachResolutionGround ground = BreachResolutionGround.ArrearsMonths, BreachNotice? notice = null)
    {
        var lease = await _db.Leases.Include(l => l.Disputes).FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        if (!isAdmin && requestedBy != lease.LandlordId)
            throw new UnauthorizedAccessException("Apenas o senhorio pode resolver o contrato por incumprimento (Art. 1083.º CC).");

        if (lease.Status != LeaseStatus.Active)
            throw new InvalidOperationException("Apenas contratos ativos podem ser resolvidos por incumprimento.");

        var hasPending = await _db.LeaseTerminationRequests
            .AnyAsync(r => r.LeaseId == leaseId && r.TerminationType == "BreachResolution" && (r.Status == "Pending" || r.Status == "NeedsReview"));
        if (hasPending)
            throw new InvalidOperationException("Já existe uma resolução por incumprimento pendente para este contrato.");

        var payments = await GetMonthlyPaymentsAsync(leaseId);
        var ledger = ComputeLedger(lease, payments, DateTime.UtcNow.Date, await GetIncreasesAsync(leaseId));
        await ExcludeSystemNoticesAsync(ledger);

        var isFrequencyGround = ground == BreachResolutionGround.LateFrequency;

        if (isFrequencyGround && !ledger.FrequencyResolutionEligible)
            throw new InvalidOperationException(
                $"Nos termos do Art. 1083.º n.º 4 do Código Civil, a resolução por repetição de atrasos exige " +
                $"mais de {_frequencyMaxEvents} atrasos superiores a {_graceDays} dias em {_frequencyWindowMonths} meses, " +
                $"com aviso escrito por registo (Art. 1083.º n.º 6 CC). Atualmente há {ledger.LateEvents12Months} " +
                $"atraso(s) e o aviso por registo " +
                (ledger.RegisteredNoticeSentAt.HasValue
                    ? "não cumpre os requisitos temporais."
                    : "ainda não foi enviado."));

        if (!isFrequencyGround && !ledger.IsResolutionEligible)
            throw new InvalidOperationException(
                $"Nos termos do Art. 1083.º n.º 3 do Código Civil, a resolução por incumprimento exige " +
                $"pelo menos {_resolutionArrearsMonths} meses de rendas em mora. Atualmente há {ledger.LateUnpaidMonths} " +
                $"mês(es) em mora (período de tolerância de {_graceDays} dias, Art. 1041.º n.º 2 CC).");

        var now = DateTime.UtcNow;

        if (notice == null || string.IsNullOrWhiteSpace(notice.Reference) || notice.Reference.Length > 200
            || notice.ServedOn > DateOnly.FromDateTime(now) || notice.ServedOn < DateOnly.FromDateTime(lease.StartDate))
            throw new InvalidOperationException("Indique a data e a referência do comprovativo de comunicação formal da resolução (Art. 9.º, n.º 7 do NRAU).");

        var served = notice.ServedOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        if (!isFrequencyGround && !ledger.UnpaidMonths.Any(m => m.IsLate && m.DueDate.AddMonths(_resolutionArrearsMonths) <= served)
            || isFrequencyGround && (ledger.RegisteredNoticeSentAt?.Date >= served
                || !ledger.LateEvents.Any(e => e.GraceDeadline >= ledger.RegisteredNoticeSentAt && e.GraceDeadline < served)
                || ledger.LateEvents.Count(e => e.GraceDeadline < served) <= _frequencyMaxEvents))
            throw new InvalidOperationException("O fundamento indicado ainda não se verificava na data da comunicação.");

        // Decisão de implementação: a resolução por repetição de atrasos (Art. 1083.º n.º 4 CC)
        // não abre o prazo de sanação de 1 mês do Art. 1084.º CC — o direito de sanação única por
        // contrato fica reservado ao fundamento de ≥3 meses de rendas em mora (n.º 3).
        var cureDeadline = isFrequencyGround || lease.BreachCureUsed ? (DateTime?)null : served.AddMonths(1).AddDays(1).AddTicks(-10);
        var effectiveTerminationDate = cureDeadline ?? served;

        // Prova documental do incumprimento: meses, valores e datas do mapa de mora
        // (fundamento n.º 3) ou registo de atrasos repetidos (fundamento n.º 4).
        object evidence = isFrequencyGround
            ? (object)new
            {
                Notice = notice,
                ComputedAt = now,
                Ground = ground.ToString(),
                WindowMonths = _frequencyWindowMonths,
                MaxEvents = _frequencyMaxEvents,
                GraceDays = _graceDays,
                LateEvents12Months = ledger.LateEvents12Months,
                RegisteredNoticeSentAt = lease.RegisteredLatePaymentNoticeSentAt,
                Events = ledger.LateEvents.Select(e => new
                {
                    e.Period,
                    e.Year,
                    e.Month,
                    e.DueDate,
                    e.GraceDeadline,
                    e.PaidAt,
                    e.StillUnpaid
                })
            }
            : (object)new
            {
                Notice = notice,
                ComputedAt = now,
                Ground = ground.ToString(),
                GraceDays = _graceDays,
                LateMonths = ledger.LateUnpaidMonths,
                TotalArrears = ledger.TotalArrearsAmount,
                IndemnityPercent = ledger.IndemnityPercent,
                IndemnityAmount = ledger.IndemnityAmount,
                CureEligible = !lease.BreachCureUsed,
                Months = ledger.Periods.Where(p => p.IsLate).Select(p => new
                {
                    Period = $"{p.Year:D4}-{p.Month:D2}",
                    p.Year,
                    p.Month,
                    p.DueDate,
                    p.AmountDue,
                    p.DaysOverdue
                })
            };

        var request = new LeaseTerminationRequest
        {
            LeaseId = leaseId,
            RequestedById = requestedBy,
            TerminationType = "BreachResolution",
            Reason = reason ?? string.Empty,
            RequestedAt = now,
            RequiredNoticeDays = 0,
            EarliestTerminationDate = effectiveTerminationDate,
            ProposedTerminationDate = effectiveTerminationDate,
            IndemnificationAmount = null,
            IndemnificationRequired = false,
            CureDeadline = cureDeadline,
            ArrearsEvidence = JsonSerializer.Serialize(evidence),
            RequesterIpAddress = requesterIpAddress,
            RequesterUserAgent = requesterUserAgent
        };
        _db.LeaseTerminationRequests.Add(request);

        var cureHistoryClause = cureDeadline.HasValue
            ? $"Prazo de sanação até {cureDeadline.Value:dd/MM/yyyy} (Art. 1084.º CC)."
            : isFrequencyGround
                ? "Fundamento por repetição de atrasos — sem prazo de sanação (Art. 1083.º n.º 4 CC)."
                : "Direito de sanação já utilizado anteriormente neste contrato (Art. 1084.º CC).";

        _db.LeaseHistories.Add(new LeaseHistory
        {
            LeaseId = leaseId,
            ActorId = requestedBy,
            Action = "BreachResolutionRequested",
            Message = isFrequencyGround
                ? $"Resolução por incumprimento comunicada (Art. 1083.º n.º 4 CC): {ledger.LateEvents12Months} atrasos " +
                  $"superiores a {_graceDays} dias em {_frequencyWindowMonths} meses, com aviso escrito por registo (Art. 1083.º n.º 6 CC)."
                : $"Resolução por incumprimento comunicada (Art. 1083.º n.º 3 CC): " +
                  $"{ledger.LateUnpaidMonths} meses de rendas em mora, {ledger.TotalArrearsAmount:F2}€ em atraso. " +
                  cureHistoryClause
        });

        var cureNoticeClause = isFrequencyGround
            ? "Fundamento por repetição de atrasos (Art. 1083.º n.º 4 CC): sem prazo de sanação automática. A resolução requer análise."
            : cureDeadline.HasValue
                ? $"Sanação (Art. 1084.º CC): o inquilino pode evitar a resolução regularizando as rendas em atraso " +
                  $"até {cureDeadline.Value:dd/MM/yyyy}. Este direito de sanação só pode ser usado uma vez no contrato. " +
                  $"Sem sanação, o pedido segue para análise."
                : "O direito de sanação já foi utilizado anteriormente neste contrato (Art. 1084.º CC) e não pode ser exercido novamente.";

        var content = isFrequencyGround
            ? $"Resolução do contrato por incumprimento (Art. 1083.º n.º 4 do Código Civil). " +
              $"O senhorio comunica a resolução com fundamento na repetição de atrasos: {ledger.LateEvents12Months} períodos " +
              $"com pagamento para além do período de tolerância de {_graceDays} dias, nos últimos {_frequencyWindowMonths} meses, " +
              $"com aviso escrito por registo enviado após o 3.º atraso (Art. 1083.º n.º 6 CC). " +
              $"A resolução registada requer análise."
            : $"Resolução do contrato por incumprimento (Art. 1083.º n.º 3 do Código Civil). " +
              $"O senhorio comunica a resolução do contrato com fundamento em {ledger.LateUnpaidMonths} meses de rendas em mora " +
              $"({ledger.TotalArrearsAmount:F2}€ em atraso). " +
              cureNoticeClause;

        _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
        {
            LeaseId = leaseId,
            TerminationRequestId = request.Id,
            CommunicationType = "BreachResolutionNotice",
            SenderId = requestedBy,
            RecipientId = lease.TenantId,
            Content = content,
            SentAt = now,
            SenderIpAddress = requesterIpAddress ?? "unknown",
            SenderUserAgent = requesterUserAgent,
            ContentHash = ComputeSha256(content)
        });

        await _db.SaveChangesAsync();

        var tenantNotification = isFrequencyGround
            ? $"O senhorio comunicou a resolução do contrato por incumprimento ({ledger.LateEvents12Months} atrasos de renda " +
              "para além do período de tolerância em 12 meses — Art. 1083.º n.º 4 CC)."
            : cureDeadline.HasValue
                ? $"O senhorio comunicou a resolução do contrato por incumprimento ({ledger.LateUnpaidMonths} meses de renda em atraso). " +
                  $"Podes sanar a resolução pagando as rendas em atraso até {cureDeadline.Value:dd/MM/yyyy} (Art. 1084.º CC)."
                : $"O senhorio comunicou a resolução do contrato por incumprimento ({ledger.LateUnpaidMonths} meses de renda em atraso). " +
                  "O direito de sanação já foi utilizado neste contrato (Art. 1084.º CC).";

        await _notificationService.SendNotificationAsync(lease.TenantId, "BreachResolution", tenantNotification, leaseId);

        var landlordNotification = cureDeadline.HasValue
            ? $"Resolução registada. Prazo de sanação até {cureDeadline.Value:dd/MM/yyyy}. Sem sanação, o pedido segue para análise."
            : "Resolução registada para análise. O estado do arrendamento mantém-se.";

        await _notificationService.SendNotificationAsync(lease.LandlordId, "BreachResolution", landlordNotification, leaseId);

        _logger.LogInformation(
            "Breach resolution ({Ground}) requested for lease {LeaseId} by {ActorRole} {ActorId} — {Months} months in mora, {Events} late events in window",
            leaseId, ground, isAdmin ? "admin" : "landlord", requestedBy, ledger.LateUnpaidMonths, ledger.LateEvents12Months);

        return request;
    }

    public async Task CureBreachResolutionAsync(Guid leaseId, Guid requestedBy,
        string? requesterIpAddress, string? requesterUserAgent,
        bool isAdmin = false, string? confirmationNote = null)
    {
        var lease = await _db.Leases.Include(l => l.Disputes).FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        var isTenant = requestedBy == lease.TenantId || requestedBy == lease.CoTenantId;
        var isLandlord = requestedBy == lease.LandlordId;

        if (!isAdmin && !isTenant && !isLandlord)
            throw new UnauthorizedAccessException("Apenas o inquilino, senhorio ou administrador pode registar a sanação (Art. 1084.º CC).");

        // Art. 1084.º CC: a sanação só pode ser usada UMA vez por contrato.
        if (lease.BreachCureUsed)
            throw new InvalidOperationException(
                "O direito de sanação já foi utilizado neste contrato. Nos termos do Art. 1084.º do Código Civil, " +
                "a sanação da resolução extrajudicial só pode ser usada uma vez por contrato.");

        var request = await _db.LeaseTerminationRequests
            .Where(r => r.LeaseId == leaseId && r.TerminationType == "BreachResolution" && r.Status == "Pending")
            .OrderByDescending(r => r.RequestedAt)
            .FirstOrDefaultAsync()
            ?? throw new InvalidOperationException("Não existe resolução por incumprimento pendente para este contrato.");

        var now = DateTime.UtcNow;

        if (request.DisputedAt.HasValue) throw new InvalidOperationException("A contestação requer análise dos pagamentos e do prazo de sanação.");
        if (!request.CureDeadline.HasValue)
            throw new InvalidOperationException("Esta resolução não admite sanação ao abrigo do Art. 1084.º do Código Civil.");

        if (now > request.CureDeadline.Value)
            throw new InvalidOperationException(
                $"O prazo de sanação de 1 mês (Art. 1084.º CC) expirou em {request.CureDeadline.Value:dd/MM/yyyy}. " +
                "O pedido requer análise.");

        var payments = await GetMonthlyPaymentsAsync(leaseId);
        var increases = await GetIncreasesAsync(leaseId);
        var ledger = ComputeLedger(lease, payments, now.Date, increases);

        if (!isAdmin && !isLandlord)
        {
            // Auto-sanação pelo inquilino exige que todas as rendas em mora estejam liquidadas
            // (rendas ainda dentro do período de tolerância de 8 dias não impedem a sanação — Art. 1084.º CC).
            if (ledger.LateUnpaidMonths > 0)
                throw new InvalidOperationException(
                    $"Para sanar a resolução, todas as rendas em mora têm de estar pagas. " +
                    $"Meses em mora: {ledger.LateUnpaidMonths} ({ledger.TotalArrearsAmount:F2}€).");
        }
        else if (ledger.LateUnpaidMonths > 0)
        {
            // Confirmação explícita pelo senhorio ou administrador (ex. transferência bancária /
            // liquidação fora do Stripe das rendas em mora): registar os períodos em mora como
            // liquidados para manter o mapa de mora consistente.
            // Em contratos com partilha (CoTenantId + TenantSharePercentage), regulariza por
            // parte responsável (pro-rata), incluindo partilhas 100/0, 0/100 e 50/50, para que
            // ComputeLedger não volte a sinalizar mora.
            var confirmer = isAdmin ? "admin" : "landlord";
            foreach (var unpaid in ledger.UnpaidMonths.Where(u => u.IsLate))
            {
                var periodStart = new DateTime(unpaid.Year, unpaid.Month, 1, 0, 0, 0, DateTimeKind.Utc);

                var rent = increases.FirstOrDefault(r => r.EffectiveDate.Date > unpaid.DueDate)?.CurrentRent ?? lease.MonthlyRent;
                foreach (var (payerId, payerAmount) in RentSchedule.GetExpectedPayers(lease, rent))
                {
                    var alreadyPaid = payments.Any(p =>
                        p.TenantId == payerId
                        && p.Status == PaymentStatus.Succeeded
                        && RentSchedule.BillingPeriod(p) == periodStart);
                    if (alreadyPaid) continue;

                    var existing = payments
                        .Where(p => p.TenantId == payerId
                            && p.Status != PaymentStatus.Succeeded
                            && RentSchedule.BillingPeriod(p) == periodStart)
                        .OrderByDescending(p => p.CreatedAt)
                        .FirstOrDefault();

                    if (existing != null)
                    {
                        existing.Status = PaymentStatus.Succeeded;
                        existing.PaidAt = now;
                        existing.UpdatedAt = now;
                    }
                    else
                    {
                        _db.Payments.Add(new Payment
                        {
                            Id = Guid.NewGuid(),
                            LeaseId = leaseId,
                            TenantId = payerId,
                            LandlordId = lease.LandlordId,
                            StripePaymentIntentId = $"manual_cure_{leaseId}_{payerId}_{unpaid.Period}_{Guid.NewGuid():N}",
                            IdempotencyKey = $"rent_{leaseId}_{payerId}_{unpaid.Period}_cure",
                            Type = PaymentType.MonthlyRent,
                            Amount = payerAmount,
                            PlatformFee = 0m,
                            LandlordAmount = payerAmount,
                            RentAmount = payerAmount,
                            Currency = "eur",
                            Status = PaymentStatus.Succeeded,
                            Metadata = JsonSerializer.Serialize(new
                            {
                                cureConfirmation = true,
                                confirmedBy = confirmer,
                                confirmedById = requestedBy,
                                note = confirmationNote
                            }),
                            PaidAt = now,
                            CreatedAt = unpaid.DueDate,
                            UpdatedAt = now
                        });
                    }
                }
            }
        }

        var note = string.IsNullOrWhiteSpace(confirmationNote)
            ? (isAdmin || isLandlord
                ? "Sanação confirmada mediante pagamento das rendas em atraso (Art. 1084.º CC)."
                : "Sanação ao abrigo do Art. 1084.º do CC: rendas em atraso pagas dentro do prazo de 1 mês.")
            : confirmationNote;

        await MarkBreachCuredAsync(lease, request, requestedBy, now, requesterIpAddress, requesterUserAgent, note);

        await _db.SaveChangesAsync();

        _logger.LogInformation("Breach resolution cured for lease {LeaseId} by actor {ActorId} (once-per-contract right consumed)",
            leaseId, requestedBy);
    }

    private async Task MarkBreachCuredAsync(
        Lease lease,
        LeaseTerminationRequest request,
        Guid actorId,
        DateTime now,
        string? ipAddress,
        string? userAgent,
        string note)
    {
        request.Status = "Cured";
        request.CuredAt = now;
        request.ProcessedAt = now;
        request.ProcessedByNote = note;

        lease.BreachCureUsed = true;
        lease.BreachCureUsedAt = now;
        lease.LateSince = null;
        lease.UpdatedAt = now;

        _db.LeaseHistories.Add(new LeaseHistory
        {
            LeaseId = lease.Id,
            ActorId = actorId,
            Action = "BreachCured",
            Message = $"Resolução por incumprimento sanada (Art. 1084.º CC) em {now:dd/MM/yyyy}. " +
                "O direito de sanação foi usado — não pode ser usado novamente neste contrato."
        });

        var content = $"Sanação da resolução por incumprimento (Art. 1084.º do Código Civil). " +
            $"As rendas em atraso foram regularizadas dentro do prazo de 1 mês. O contrato mantém-se em vigor. " +
            "O direito de sanação foi usado e não pode ser usado novamente neste contrato.";

        _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
        {
            LeaseId = lease.Id,
            CommunicationType = "BreachCureNotice",
            SenderId = actorId,
            RecipientId = lease.LandlordId,
            Content = content,
            SentAt = now,
            SenderIpAddress = ipAddress ?? "unknown",
            SenderUserAgent = userAgent,
            ContentHash = ComputeSha256(content)
        });

        await _notificationService.SendNotificationAsync(
            lease.LandlordId, "BreachCured",
            "O inquilino sanou a resolução por incumprimento: as rendas em atraso foram pagas dentro do prazo (Art. 1084.º CC). " +
            "O contrato mantém-se em vigor.",
            lease.Id);
        await _notificationService.SendNotificationAsync(
            lease.TenantId, "BreachCured",
            "A resolução foi sanada e o contrato mantém-se em vigor. Nota: o direito de sanação só pode ser usado uma vez por contrato.",
            lease.Id);
    }

    private static string ComputeSha256(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
