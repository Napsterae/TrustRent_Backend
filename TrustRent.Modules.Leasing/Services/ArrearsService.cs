using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

/// <summary>
/// Motor legal de rendas em atraso (mora) — CC arts. 1041.º, 1083.º e 1084.º.
///
/// Regras implementadas:
/// - Período de tolerância (Art. 1041.º n.º 2 CC): renda paga até 8 dias após o vencimento
///   extingue a penalidade e o direito de resolução; após o 8.º dia o contrato entra em mora.
/// - Indemnização legal de 20% (Art. 1041.º n.º 1 CC) sobre as rendas em mora — configurável
///   (Lease:LatePaymentIndemnityEnabled, por defeito ON) para computação/exibição.
/// - Art. 1041.º n.º 4 CC: com rendas + indemnização em atraso, o senhorio pode recusar
///   rendas subsequentes (exposto como indicador LandlordMayRefuseSubsequentRent).
/// - Art. 1083.º n.º 2 a) CC: ≥3 meses de rendas em mora = justa causa de resolução.
/// - Art. 1084.º CC: sanação da resolução extrajudicial pagando as rendas em atraso dentro
///   de 1 mês — usável UMA vez por contrato (Lease.BreachCureUsed). A indemnização legal de
///   20% (Art. 1041.º n.º 1 CC) é calculada e apresentada a título informativo.
///
/// Convenções do mapa de mora:
/// - Períodos de cobrança = meses civis; vencimento no dia do mês do início do contrato
///   (ajustado a meses curtos, como o MonthlyRentCollectionJob).
/// - Os primeiros (1 + AdvanceRentMonths) meses são pré-pagos pelo pagamento inicial
///   (renda do mês corrente + rendas antecipadas) e ficam fora do mapa.
/// - Um mês está pago quando existem pagamentos MonthlyRent Succeeded que correspondem ao
///   período (por IdempotencyKey yyyy-MM, para suportar retries em meses seguintes, ou por
///   CreatedAt no período). Em contratos com co-inquilino e partilha (TenantSharePercentage),
///   todas as partes com quota > 0% têm de ter pagamento Succeeded (suporta 50/50, 100/0 e 0/100).
/// </summary>
public partial class ArrearsService : IArrearsService
{
    private readonly LeasingDbContext _db;
    private readonly INotificationService _notificationService;
    private readonly ILogger<ArrearsService> _logger;

    private readonly int _graceDays;
    private readonly decimal _indemnityPercent;
    private readonly bool _indemnityEnabled;
    private readonly int _resolutionArrearsMonths;
    private readonly int _cureDays;

    [GeneratedRegex(@"_(\d{4})-(\d{2})(?:_|$)", RegexOptions.CultureInvariant)]
    private static partial Regex IdempotencyPeriodRegex();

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
        _cureDays = configuration.GetValue("Lease:BreachCureDays", 30);
    }

    // ===================================================================
    // Mapa de mora (arrears ledger)
    // ===================================================================

    public async Task<ArrearsLedgerDto?> GetArrearsLedgerAsync(Guid leaseId)
    {
        var lease = await _db.Leases.FirstOrDefaultAsync(l => l.Id == leaseId);
        if (lease == null) return null;

        var payments = await GetMonthlyPaymentsAsync(leaseId);
        var ledger = ComputeLedger(lease, payments, DateTime.UtcNow.Date);

        var pending = await _db.LeaseTerminationRequests
            .Where(r => r.LeaseId == leaseId && r.TerminationType == "BreachResolution" && r.Status == "Pending")
            .OrderByDescending(r => r.RequestedAt)
            .FirstOrDefaultAsync();

        if (pending != null)
        {
            var effectiveDeadline = !lease.BreachCureUsed
                ? (DateTime?)(pending.CureDeadline ?? pending.RequestedAt.AddDays(_cureDays))
                : null;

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
    public ArrearsLedgerDto ComputeLedger(Lease lease, IReadOnlyList<Payment> monthlyPayments, DateTime asOfUtc)
    {
        var asOf = asOfUtc.Date;
        var isSplitConfigured = lease.CoTenantId.HasValue && lease.TenantSharePercentage.HasValue;
        var expectedPayers = GetExpectedPayers(lease, lease.MonthlyRent);

        var ledger = new ArrearsLedgerDto
        {
            LeaseId = lease.Id,
            GraceDays = _graceDays,
            IndemnityPercent = _indemnityPercent,
            IndemnityEnabled = _indemnityEnabled,
            LateSince = lease.LateSince,
            CureUsed = lease.BreachCureUsed,
            CureUsedAt = lease.BreachCureUsedAt
        };

        foreach (var (year, month) in EnumerateBillableMonths(lease, asOf))
        {
            var periodStart = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc);
            var periodEnd = periodStart.AddMonths(1);
            var dueDay = Math.Min(lease.StartDate.Day, DateTime.DaysInMonth(year, month));
            var dueDate = new DateTime(year, month, dueDay, 0, 0, 0, DateTimeKind.Utc);

            // Ainda não venceu ou o contrato já terminou antes do vencimento — não entra no mapa.
            if (dueDate > asOf || dueDate >= lease.EndDate.Date) continue;

            var periodSucceeded = monthlyPayments
                .Where(p => p.Status == PaymentStatus.Succeeded
                    && BelongsToBillingPeriod(p, year, month, periodStart, periodEnd))
                .OrderByDescending(p => p.PaidAt ?? p.CreatedAt)
                .ToList();

            var paid = isSplitConfigured
                ? expectedPayers.All(payer => periodSucceeded.Any(p => p.TenantId == payer.TenantId))
                : periodSucceeded.Count > 0;

            var latestSucceeded = periodSucceeded.FirstOrDefault();

            // Art. 1041.º n.º 2 CC: pagamento dentro da tolerância extingue a penalidade.
            // Dia 8 após o vencimento ainda extingue; a partir do dia 9 há mora.
            var isLate = !paid && asOf > dueDate.AddDays(_graceDays);
            var daysOverdue = isLate ? (asOf - dueDate).Days : 0;

            ledger.Periods.Add(new ArrearsPeriodDto
            {
                Year = year,
                Month = month,
                DueDate = dueDate,
                AmountDue = lease.MonthlyRent,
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
                    Amount = lease.MonthlyRent,
                    DaysOverdue = daysOverdue,
                    IsLate = isLate
                });

                if (isLate)
                {
                    ledger.LateUnpaidMonths++;
                    ledger.TotalArrearsAmount += lease.MonthlyRent;
                }
            }
        }

        // Sequência atual de meses consecutivos sem pagamento, contada do mês mais recente.
        for (var i = ledger.Periods.Count - 1; i >= 0; i--)
        {
            if (ledger.Periods[i].Paid) break;
            ledger.ConsecutiveMissedMonths++;
        }

        ledger.IsLate = ledger.LateUnpaidMonths > 0;

        // Art. 1041.º n.º 1 CC: indemnização de 20% sobre as rendas em mora (configurável).
        ledger.IndemnityAmount = _indemnityEnabled
            ? Math.Round(ledger.TotalArrearsAmount * _indemnityPercent / 100m, 2, MidpointRounding.AwayFromZero)
            : 0m;

        // Art. 1041.º n.º 4 CC: com rendas + indemnização em atraso, o senhorio pode
        // recusar rendas subsequentes.
        ledger.LandlordMayRefuseSubsequentRent = ledger.IsLate;

        // Art. 1083.º n.º 2 a) CC: ≥3 meses de rendas em mora = justa causa de resolução.
        ledger.IsResolutionEligible = ledger.LateUnpaidMonths >= _resolutionArrearsMonths;

        return ledger;
    }

    private static IReadOnlyList<(Guid TenantId, decimal Amount)> GetExpectedPayers(Lease lease, decimal totalAmount)
    {
        if (!lease.CoTenantId.HasValue || !lease.TenantSharePercentage.HasValue)
            return new[] { (lease.TenantId, totalAmount) };

        var sharePct = Math.Clamp(lease.TenantSharePercentage.Value, 0m, 100m);
        if (sharePct >= 100m)
            return new[] { (lease.TenantId, totalAmount) };
        if (sharePct <= 0m)
            return new[] { (lease.CoTenantId.Value, totalAmount) };

        var tenantAmount = Math.Round(totalAmount * (sharePct / 100m), 2, MidpointRounding.AwayFromZero);
        var coTenantAmount = totalAmount - tenantAmount;
        return new[]
        {
            (lease.TenantId, tenantAmount),
            (lease.CoTenantId.Value, coTenantAmount)
        };
    }

    private static bool BelongsToBillingPeriod(Payment payment, int year, int month, DateTime periodStart, DateTime periodEnd)
    {
        if (!string.IsNullOrEmpty(payment.IdempotencyKey))
        {
            var match = IdempotencyPeriodRegex().Match(payment.IdempotencyKey);
            if (match.Success
                && int.TryParse(match.Groups[1].Value, out var keyYear)
                && int.TryParse(match.Groups[2].Value, out var keyMonth))
            {
                return keyYear == year && keyMonth == month;
            }
        }

        return payment.CreatedAt >= periodStart && payment.CreatedAt < periodEnd;
    }

    /// <summary>
    /// Meses de cobrança do contrato: do mês seguinte aos meses pré-pagos pelo pagamento
    /// inicial (1 mês corrente + AdvanceRentMonths) até ao mês de referência.
    /// </summary>
    private static IEnumerable<(int Year, int Month)> EnumerateBillableMonths(Lease lease, DateTime asOf)
    {
        var first = new DateTime(lease.StartDate.Year, lease.StartDate.Month, 1)
            .AddMonths(1 + Math.Max(0, lease.AdvanceRentMonths));
        var last = new DateTime(asOf.Year, asOf.Month, 1);

        var cursor = first;
        while (cursor <= last)
        {
            yield return (cursor.Year, cursor.Month);
            cursor = cursor.AddMonths(1);
        }
    }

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

        var activeLeases = await _db.Leases
            .Where(l => l.Status == LeaseStatus.Active && l.EndDate > asOf)
            .ToListAsync();

        var leaseIds = activeLeases.Select(l => l.Id).ToList();
        var payments = await _db.Payments
            .Where(p => leaseIds.Contains(p.LeaseId) && p.Type == PaymentType.MonthlyRent)
            .ToListAsync();

        var pendingBreachRequests = await _db.LeaseTerminationRequests
            .Where(r => leaseIds.Contains(r.LeaseId)
                && r.TerminationType == "BreachResolution"
                && r.Status == "Pending")
            .ToListAsync();

        var changed = false;

        foreach (var lease in activeLeases)
        {
            var leasePayments = payments.Where(p => p.LeaseId == lease.Id).ToList();
            var ledger = ComputeLedger(lease, leasePayments, asOf);

            // Deteção automática de sanação: se as rendas em atraso foram pagas via Stripe
            // dentro do prazo de 1 mês e o direito de sanação ainda não foi usado, sanar.
            var pendingBreach = pendingBreachRequests
                .Where(r => r.LeaseId == lease.Id)
                .OrderByDescending(r => r.RequestedAt)
                .FirstOrDefault();

            if (pendingBreach != null
                && !lease.BreachCureUsed
                && ledger.LateUnpaidMonths == 0
                && (!pendingBreach.CureDeadline.HasValue || now <= pendingBreach.CureDeadline.Value))
            {
                await MarkBreachCuredAsync(
                    lease, pendingBreach, lease.TenantId, now,
                    "system", null,
                    "Sanação automática (Art. 1084.º CC): rendas em atraso regularizadas dentro do prazo de 1 mês.");
                changed = true;
            }

            if (ledger.IsLate)
            {
                // Início da mora: dia seguinte ao fim da tolerância do primeiro mês em mora.
                var moraStart = ledger.Periods.Where(p => p.IsLate).Min(p => p.DueDate).AddDays(_graceDays + 1);

                if (lease.LateSince == null)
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
                    await _notificationService.SendNotificationAsync(lease.LandlordId, "RentLate", message, lease.Id);
                }

                // Marca as tentativas de pagamento dos períodos em mora.
                foreach (var period in ledger.Periods.Where(p => p.IsLate))
                {
                    var periodStart = new DateTime(period.Year, period.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                    var periodEnd = periodStart.AddMonths(1);

                    foreach (var payment in leasePayments.Where(p =>
                        p.Status != PaymentStatus.Succeeded
                        && p.MarkedLateAt == null
                        && BelongsToBillingPeriod(p, period.Year, period.Month, periodStart, periodEnd)))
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
        string? reason, string? requesterIpAddress, string? requesterUserAgent, bool isAdmin = false)
    {
        var lease = await _db.Leases.FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        if (!isAdmin && requestedBy != lease.LandlordId)
            throw new UnauthorizedAccessException("Apenas o senhorio pode resolver o contrato por incumprimento (Art. 1083.º CC).");

        if (lease.Status != LeaseStatus.Active)
            throw new InvalidOperationException("Apenas contratos ativos podem ser resolvidos por incumprimento.");

        var hasPending = await _db.LeaseTerminationRequests
            .AnyAsync(r => r.LeaseId == leaseId && r.TerminationType == "BreachResolution" && r.Status == "Pending");
        if (hasPending)
            throw new InvalidOperationException("Já existe uma resolução por incumprimento pendente para este contrato.");

        var payments = await GetMonthlyPaymentsAsync(leaseId);
        var ledger = ComputeLedger(lease, payments, DateTime.UtcNow.Date);

        if (!ledger.IsResolutionEligible)
            throw new InvalidOperationException(
                $"Nos termos do Art. 1083.º n.º 2 a) do Código Civil, a resolução por incumprimento exige " +
                $"pelo menos {_resolutionArrearsMonths} meses de rendas em mora. Atualmente há {ledger.LateUnpaidMonths} " +
                $"mês(es) em mora (período de tolerância de {_graceDays} dias, Art. 1041.º n.º 2 CC).");

        var now = DateTime.UtcNow;
        var cureDeadline = lease.BreachCureUsed ? (DateTime?)null : now.AddDays(_cureDays);
        var effectiveTerminationDate = cureDeadline ?? now;

        // Prova documental do incumprimento: meses, valores e datas do mapa de mora.
        var evidence = new
        {
            ComputedAt = now,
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
            IndemnificationAmount = ledger.IndemnityAmount,
            IndemnificationRequired = ledger.IndemnityAmount > 0,
            IndemnificationReason = ledger.IndemnityAmount > 0
                ? $"Indemnização legal de {ledger.IndemnityPercent:F0}% sobre rendas em mora (Art. 1041.º n.º 1 CC)."
                : null,
            CureDeadline = cureDeadline,
            ArrearsEvidence = JsonSerializer.Serialize(evidence),
            RequesterIpAddress = requesterIpAddress,
            RequesterUserAgent = requesterUserAgent
        };
        _db.LeaseTerminationRequests.Add(request);

        var cureHistoryClause = cureDeadline.HasValue
            ? $"Prazo de sanação até {cureDeadline.Value:dd/MM/yyyy} (Art. 1084.º CC)."
            : "Direito de sanação já utilizado anteriormente neste contrato (Art. 1084.º CC).";

        _db.LeaseHistories.Add(new LeaseHistory
        {
            LeaseId = leaseId,
            ActorId = requestedBy,
            Action = "BreachResolutionRequested",
            Message = $"Resolução por incumprimento comunicada (Art. 1083.º n.º 2 a) CC): " +
                $"{ledger.LateUnpaidMonths} meses de rendas em mora, {ledger.TotalArrearsAmount:F2}€ em atraso. " +
                cureHistoryClause
        });

        var cureNoticeClause = cureDeadline.HasValue
            ? $"Sanação (Art. 1084.º CC): o inquilino pode evitar a resolução regularizando as rendas em atraso " +
              $"até {cureDeadline.Value:dd/MM/yyyy}. Este direito de sanação só pode ser usado uma vez no contrato. " +
              $"Sem sanação, a resolução produz efeitos a partir de {cureDeadline.Value:dd/MM/yyyy}."
            : "O direito de sanação já foi utilizado anteriormente neste contrato (Art. 1084.º CC) e não pode ser exercido novamente.";

        var content = $"Resolução do contrato por incumprimento (Art. 1083.º n.º 2 a) do Código Civil). " +
            $"O senhorio comunica a resolução do contrato com fundamento em {ledger.LateUnpaidMonths} meses de rendas em mora " +
            $"({ledger.TotalArrearsAmount:F2}€ em atraso). " +
            (ledger.IndemnityAmount > 0
                ? $"É devida indemnização legal de {ledger.IndemnityPercent:F0}% ({ledger.IndemnityAmount:F2}€), Art. 1041.º n.º 1 CC. "
                : string.Empty) +
            cureNoticeClause;

        _db.LegalCommunicationLogs.Add(new LegalCommunicationLog
        {
            LeaseId = leaseId,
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

        var tenantNotification = cureDeadline.HasValue
            ? $"O senhorio comunicou a resolução do contrato por incumprimento ({ledger.LateUnpaidMonths} meses de renda em atraso). " +
              $"Podes sanar a resolução pagando as rendas em atraso até {cureDeadline.Value:dd/MM/yyyy} (Art. 1084.º CC)."
            : $"O senhorio comunicou a resolução do contrato por incumprimento ({ledger.LateUnpaidMonths} meses de renda em atraso). " +
              "O direito de sanação já foi utilizado neste contrato (Art. 1084.º CC).";

        await _notificationService.SendNotificationAsync(lease.TenantId, "BreachResolution", tenantNotification, leaseId);

        var landlordNotification = cureDeadline.HasValue
            ? $"Resolução por incumprimento registada. Sem sanação do inquilino até {cureDeadline.Value:dd/MM/yyyy}, " +
              "o contrato termina nessa data."
            : "Resolução por incumprimento registada (direito de sanação já utilizado anteriormente neste contrato).";

        await _notificationService.SendNotificationAsync(lease.LandlordId, "BreachResolution", landlordNotification, leaseId);

        _logger.LogInformation("Breach resolution requested for lease {LeaseId} by {ActorRole} {ActorId} — {Months} months in mora",
            leaseId, isAdmin ? "admin" : "landlord", requestedBy, ledger.LateUnpaidMonths);

        return request;
    }

    public async Task CureBreachResolutionAsync(Guid leaseId, Guid requestedBy,
        string? requesterIpAddress, string? requesterUserAgent,
        bool isAdmin = false, string? confirmationNote = null)
    {
        var lease = await _db.Leases.FirstOrDefaultAsync(l => l.Id == leaseId)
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

        if (request.CureDeadline.HasValue && now > request.CureDeadline.Value)
            throw new InvalidOperationException(
                $"O prazo de sanação de 1 mês (Art. 1084.º CC) expirou em {request.CureDeadline.Value:dd/MM/yyyy}. " +
                "A resolução mantém-se.");

        var payments = await GetMonthlyPaymentsAsync(leaseId);
        var ledger = ComputeLedger(lease, payments, now.Date);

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
                var periodEnd = periodStart.AddMonths(1);

                foreach (var (payerId, payerAmount) in GetExpectedPayers(lease, unpaid.Amount))
                {
                    var alreadyPaid = payments.Any(p =>
                        p.TenantId == payerId
                        && p.Status == PaymentStatus.Succeeded
                        && BelongsToBillingPeriod(p, unpaid.Year, unpaid.Month, periodStart, periodEnd));
                    if (alreadyPaid) continue;

                    var existing = payments
                        .Where(p => p.TenantId == payerId
                            && p.Status != PaymentStatus.Succeeded
                            && BelongsToBillingPeriod(p, unpaid.Year, unpaid.Month, periodStart, periodEnd))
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
