using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public record FinanceMovement(Guid Id, Guid LeaseId, DateOnly Date, string Label, string State,
    decimal Rent = 0, decimal Deposit = 0, decimal Fee = 0, decimal Expense = 0, decimal Offset = 0,
    string? Details = null, bool HasProof = false, bool CanClose = false, bool CanAccept = false,
    DateOnly? Period = null, bool Advance = false);

public record RepairBalance(Guid LeaseId, decimal Earned, decimal Used, decimal Reserved)
{
    public decimal Available => Math.Max(0, Earned - Used - Reserved);
    public bool Review => Earned < Used + Reserved;
}

public record FinanceStatement(List<FinanceMovement> Lines, List<RepairBalance> Balances);

public static class FinanceLedger
{
    public const string External = "Renda fora da plataforma";
    public static readonly string[] Categories = ["Reparação", "Condomínio", "Seguro", "Água", "Eletricidade", "Gás", "Impostos", "Outras despesas"];
    public static bool Closed(Lease lease) => lease.Status is LeaseStatus.ManagementEnded or LeaseStatus.Expired or LeaseStatus.TerminatedEarly;
    public static bool Visible(Lease lease, Guid actor, bool owner) =>
        owner ? lease.LandlordId == actor : lease.TenantId == actor || lease.CoTenantId == actor;

    public static Guid? SourcePayment(Payment p)
    {
        if (p.ExitOriginalId != null) return p.ExitOriginalId;
        return p.StripePaymentIntentId.StartsWith("refund_", StringComparison.Ordinal) &&
            Guid.TryParseExact(p.StripePaymentIntentId[7..], "N", out var id) ? id : null;
    }

    public static FinanceMovement ReviewedLine(Payment payment, bool owner, IReadOnlyDictionary<Guid, Payment> payments)
    {
        var line = PaymentLine(payment, owner);
        if (payment.Type is PaymentType.MonthlyRent or PaymentType.InitialPayment || line.State != "Confirmado")
            return line;

        // A successful reversal can arrive before Stripe reconciles its original charge.
        if (SourcePayment(payment) is not Guid id || !payments.TryGetValue(id, out var source) ||
            source.LeaseId != payment.LeaseId || source.TenantId != payment.TenantId ||
            source.LandlordId != payment.LandlordId ||
            source.Type is not (PaymentType.InitialPayment or PaymentType.MonthlyRent) ||
            source.RefundedAmount < -payment.Amount || PaymentLine(source, true).State != "Confirmado" ||
            payment.PlatformFee < 0 && (source.FeeRefunded != -payment.PlatformFee || source.PlatformFee < source.FeeRefunded))
            return line with { State = "Conferir" };
        return line;
    }

    public static FinanceMovement PaymentLine(Payment p, bool owner)
    {
        var refund = p.Type is PaymentType.MonthlyRentRefund or PaymentType.DepositRefund or PaymentType.MutualExitRefund;
        var date = p.ProviderConfirmedAt ?? p.PaidAt;
        var state = p.Status switch
        {
            PaymentStatus.Pending or PaymentStatus.Processing => "Em processamento",
            PaymentStatus.Failed => "Falhou",
            _ => "Confirmado"
        };
        if (p.RequiresReconciliation || p.DisputedAmount != 0 || p.DisputeDebits != 0 ||
            p.DisputeStatus is not (null or "won" or "warning_closed") || p.Currency != "eur" ||
            state == "Confirmado" && (date == null ||
                (refund ? p.Amount >= 0 || p.PlatformFee > 0 || p.PlatformFee < p.Amount :
                    p.Amount < 0 || p.PlatformFee < 0 || p.PlatformFee > p.Amount - p.DepositAmount ||
                    p.AmountReceived.HasValue && p.AmountReceived != p.Amount ||
                    p.DepositAmount < 0 || p.AdvanceRentAmount < 0 ||
                    (p.Type == PaymentType.InitialPayment
                        ? p.RentAmount + p.DepositAmount + p.AdvanceRentAmount != p.Amount
                        : p.DepositAmount != 0 || p.AdvanceRentAmount != 0 || p.RentAmount != 0 && p.RentAmount != p.Amount))))
            state = "Conferir";
        var label = p.Type switch
        {
            PaymentType.InitialPayment => "Pagamento inicial",
            PaymentType.MonthlyRent => "Renda mensal",
            PaymentType.DepositRefund => "Devolução da caução",
            PaymentType.MutualExitRefund => "Devolução por cessação",
            _ => "Devolução de renda"
        };
        var deposit = p.Type == PaymentType.DepositRefund ? p.Amount : p.DepositAmount;
        return new(p.Id, p.LeaseId, NoticeDeliveryRules.LocalDate(date ?? p.CreatedAt), label, state,
            p.Amount - deposit, deposit, owner ? p.PlatformFee : 0, Offset: p.RepairOffset, Period: p.BillingMonth);
    }

    public static IEnumerable<FinanceMovement> Schedule(Lease lease, int year, Guid? payer,
        DateTime today, IEnumerable<RentIncreaseRequest> changes, IReadOnlyList<Payment> payments)
    {
        if (lease.Status != LeaseStatus.Active || lease.ManagementEndedAt != null) yield break;
        var monthly = payments.Where(p => p.Type == PaymentType.MonthlyRent).ToLookup(RentSchedule.BillingPeriod);
        for (var month = 1; month <= 12; month++)
        {
            var period = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc);
            if (!RentSchedule.IsBillable(lease, period)) continue;
            var due = RentSchedule.DueDate(lease, period);
            var held = RentDisputePolicy.Held(lease, due);
            var rent = changes.Where(c => c.Applied && c.EffectiveDate.Date > due)
                .OrderBy(c => c.EffectiveDate).Select(c => (decimal?)c.CurrentRent).FirstOrDefault() ?? lease.MonthlyRent;
            var shares = RentEvidence.Evaluate(lease, due, rent, monthly[period], today, due);
            foreach (var share in shares.Where(s => s.Amount > 0 && (!payer.HasValue || s.TenantId == payer)))
            {
                var state = held ? "Suspensa" : monthly[null].Any(p => RentSchedule.UnassignedReceipt(p) && p.CreatedAt >= period)
                    || share.State == RentShareState.Review ? "Conferir" :
                    share.State == RentShareState.Outstanding ? due > today ? "Prevista" : "Em aberto" : "Coberta";
                yield return new(lease.Id, lease.Id, DateOnly.FromDateTime(due), "Renda prevista", state, share.Amount);
            }
        }
    }

    public static async Task<FinanceStatement> ReadAsync(LeasingDbContext db, List<Lease> leases,
        Guid actor, bool owner, int year, CancellationToken ct)
    {
        var allowed = leases.Where(l => Visible(l, actor, owner)).ToDictionary(l => l.Id);
        var ids = allowed.Keys.ToArray();
        if (ids.Length == 0) return new([], []);
        var payments = await db.Payments.AsNoTracking().Where(p => ids.Contains(p.LeaseId)).ToListAsync(ct);
        var byId = payments.ToDictionary(p => p.Id);
        var byLease = payments.ToLookup(p => p.LeaseId);
        var lines = payments.Where(p => p.LandlordId == allowed[p.LeaseId].LandlordId && (owner || p.TenantId == actor))
            .Select(p => ReviewedLine(p, owner, byId)).ToList();
        var changes = (await db.RentIncreaseRequests.AsNoTracking().Where(r => ids.Contains(r.LeaseId) && r.Applied)
            .ToListAsync(ct)).ToLookup(r => r.LeaseId);
        foreach (var l in allowed.Values)
        {
            lines.AddRange(Schedule(l, year, owner ? null : actor, LeaseDecisionPolicy.Today, changes[l.Id], byLease[l.Id].ToList()));
            if (owner && l.ServicePaidAt is DateTime paid && l.RequiresServiceActivation)
                lines.Add(ActivationLine(l, paid));
        }
        if (owner)
        {
            var credits = await db.ActivationCredits.AsNoTracking().Where(c => ids.Contains(c.SourceLeaseId) &&
                c.LandlordId == actor && c.State == CreditState.Refunded).ToListAsync(ct);
            lines.AddRange(credits.Select(CreditLine));
        }
        var repairs = await (from t in db.Tickets.AsNoTracking()
                             join j in db.RepairInvitations on t.Id equals j.TicketId
                             where ids.Contains(t.LeaseId) && j.Stage == RepairStage.Settled &&
                                (owner ? t.LandlordId == actor : t.TenantId == actor && j.RentCredit > 0)
                             select new { t.LeaseId, j.Id, j.UpdatedAt, j.RentCredit,
                                 SettledAt = db.RepairEvents.Where(ev => ev.InvitationId == j.Id && ev.Action == "received")
                                     .Max(ev => (DateTime?)ev.CreatedAt),
                                 Total = j.Files.Where(f => f.Id == j.InvoiceId).Select(f => (decimal?)f.Total).SingleOrDefault() })
                             .ToListAsync(ct);
        foreach (var j in repairs)
            lines.Add(new(j.Id, j.LeaseId, NoticeDeliveryRules.LocalDate(j.SettledAt ?? j.UpdatedAt),
                j.RentCredit > 0 ? "Reparação paga pelo inquilino" : "Reparação paga pelo senhorio",
                j.Total.HasValue ? "Confirmado" : "Conferir", Expense: owner ? j.Total ?? 0 : j.RentCredit));

        var entries = await db.Set<FinanceEntry>().AsNoTracking()
            .Where(e => ids.Contains(e.LeaseId) && (e.AuthorId == actor || e.RentPeriod != null && (owner || e.PayerId == actor)))
            .ToListAsync(ct);
        foreach (var e in entries)
        {
            var l = allowed[e.LeaseId];
            if (e.PayerId == null && (e.AuthorId != actor || owner != (e.AuthorId == l.LandlordId))) continue;
            var external = e.RentPeriod != null;
            var conflict = external && (!Closed(l) || Overlaps(l, e, byLease[e.LeaseId]));
            var state = e.ClosedAt != null ? "Anulado" : conflict ? "Conferir" :
                external && !e.AcceptedAt.HasValue ? "Por confirmar" : "Confirmado";
            lines.Add(new(e.Id, e.LeaseId, e.OccurredOn, e.Category, state,
                Rent: external ? e.Amount : 0, Expense: external ? 0 : e.Amount, Details: e.Description,
                HasProof: e.HasProof && actor == e.AuthorId && e.ClosedAt == null,
                CanClose: !e.ClosedAt.HasValue && !e.AcceptedAt.HasValue,
                CanAccept: state == "Por confirmar" && actor != e.AuthorId, Period: e.RentPeriod));
        }
        var earned = repairs.ToLookup(j => j.LeaseId);
        var balances = new List<RepairBalance>();
        foreach (var l in allowed.Values)
        {
            var offsets = byLease[l.Id].Where(p => p.Type == PaymentType.MonthlyRent &&
                p.LandlordId == l.LandlordId && (owner || p.TenantId == actor) && p.RepairOffset > 0).ToArray();
            var total = earned[l.Id].Sum(j => j.RentCredit);
            if (total == 0 && offsets.Length == 0) continue;
            balances.Add(new(l.Id, total,
                offsets.Where(p => p.Status is PaymentStatus.Succeeded or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
                    .Sum(p => p.RepairOffset),
                offsets.Where(p => p.Status is PaymentStatus.Pending or PaymentStatus.Processing ||
                    p.Status == PaymentStatus.Failed && p.RequiresReconciliation).Sum(p => p.RepairOffset)));
        }
        return new(lines.Where(l => l.Date.Year == year).OrderByDescending(l => l.Date).ToList(), balances);
    }

    public static FinanceMovement ActivationLine(Lease l, DateTime paid) =>
        new(l.Id, l.Id, NoticeDeliveryRules.LocalDate(paid), "Adiantamento de gestão", "Confirmado",
            Fee: Math.Max(0, ServicePricing.Activation(l) - l.ActivationCreditCents / 100m), Advance: true);

    public static FinanceMovement CreditLine(ActivationCredit c) =>
        new(c.Id, c.SourceLeaseId, NoticeDeliveryRules.LocalDate(c.UpdatedAt), "Devolução do adiantamento", "Confirmado", Fee: -c.Cents / 100m, Advance: true);

    public static bool Overlaps(Lease lease, FinanceEntry e, IEnumerable<Payment> payments) =>
        payments.Any(p => p.LeaseId == e.LeaseId && p.Type == PaymentType.MonthlyRent &&
            (p.Status != PaymentStatus.Failed || p.RequiresReconciliation) &&
            (RentSchedule.BillingPeriod(p) is not DateTime period || DateOnly.FromDateTime(period) == e.RentPeriod &&
                (!lease.CoTenantId.HasValue || !lease.TenantSharePercentage.HasValue || p.TenantId == e.PayerId)));
}
