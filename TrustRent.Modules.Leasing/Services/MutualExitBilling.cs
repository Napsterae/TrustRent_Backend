using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public record ExitRentPeriod(DateOnly Start, DateOnly LastDay, int OccupiedDays, int Days);
public record ExitRentQuote(string Mode, int Revision, DateOnly Through, ExitRentPeriod Period,
    decimal PeriodRent, decimal FinalRent, decimal PaidForPeriod, decimal UnusedAdvances,
    decimal LaterMonthlyPayments, decimal Outstanding, decimal ExcessForPeriod);

public static class MutualExitBilling
{
    // The departure day is included. Clamp each anniversary from the original start, never from February.
    public static ExitRentPeriod Period(Lease lease, DateOnly through)
    {
        var start = DateOnly.FromDateTime(lease.StartDate);
        if (through < start || through >= DateOnly.FromDateTime(lease.EndDate) ||
            through.Year == 9999 && through.Month == 12)
            throw new InvalidOperationException("Indica um dia dentro do arrendamento, anterior ao fim previsto.");
        var month = (through.Year - start.Year) * 12 + through.Month - start.Month;
        if (start.AddMonths(month) > through) month--;
        var from = start.AddMonths(month);
        var next = start.AddMonths(month + 1);
        return new(from, next.AddDays(-1), through.DayNumber - from.DayNumber + 1, next.DayNumber - from.DayNumber);
    }

    public static ExitRentQuote Quote(Lease lease, AdvanceRentPolicy rule, DateOnly through,
        decimal? agreedRent, IEnumerable<Payment> ledger)
    {
        if (lease.Status != LeaseStatus.Active || lease.ManagementEndedAt.HasValue)
            throw new InvalidOperationException("O arrendamento não está ativo.");
        var period = Period(lease, through);
        var month = new DateOnly(period.Start.Year, period.Start.Month, 1);
        const string review = "Confere o histórico de pagamentos antes de propor o acerto.";
        var charges = ledger.Where(p => p.LeaseId == lease.Id &&
            p.Type is PaymentType.InitialPayment or PaymentType.MonthlyRent && p.Status != PaymentStatus.Failed).ToList();
        var initial = charges.Where(p => p.Type == PaymentType.InitialPayment).ToList();
        if (initial.Count != 1 || charges.Any(p => p.Status != PaymentStatus.Succeeded ||
            p.RequiresReconciliation || p.Currency != "eur" || p.RefundedAmount != 0 ||
            p.DisputedAmount != 0 || p.DisputeDebits != 0 || p.TransferReversed != 0 ||
            p.AmountReceived.HasValue && p.AmountReceived != p.Amount ||
            p.RentAmount <= 0 || p.RentAmount + p.DepositAmount + p.AdvanceRentAmount != p.Amount ||
            p.LandlordId != lease.LandlordId || p.TenantId != lease.TenantId && p.TenantId != lease.CoTenantId ||
            RentSchedule.BillingPeriod(p) == null))
            throw new InvalidOperationException(review);

        var first = initial[0];
        var firstMonth = new DateOnly(lease.StartDate.Year, lease.StartDate.Month, 1);
        if (first.TenantId != lease.TenantId || first.BillingMonth != firstMonth ||
            first.AdvanceMonths.GetValueOrDefault() != lease.AdvanceRentMonths ||
            first.AdvanceRentAmount != first.RentAmount * lease.AdvanceRentMonths ||
            lease.AdvanceRentMonths > 0 && (first.FirstAdvanceMonth == null ||
                first.FirstAdvanceMonth.Value.Day != 1 || first.FirstAdvanceMonth <= firstMonth))
            throw new InvalidOperationException(review);

        var paid = month == firstMonth ? first.RentAmount : 0m;
        decimal later = 0, unused = 0;
        for (var i = 0; i < lease.AdvanceRentMonths; i++)
        {
            var allocated = first.FirstAdvanceMonth!.Value.AddMonths(i);
            if (allocated == month) paid += first.RentAmount;
            if (allocated > month) unused += first.RentAmount;
        }
        var rent = paid > 0 ? paid : lease.MonthlyRent;
        var monthly = charges.Where(p => p.Type == PaymentType.MonthlyRent)
            .GroupBy(p => DateOnly.FromDateTime(RentSchedule.BillingPeriod(p)!.Value));
        foreach (var group in monthly)
        {
            if (group.Key < month) continue;
            // A future offset cannot be refunded as cash by reversing a Stripe charge.
            if (group.Key > month && group.Any(p => p.RepairOffset > 0)) throw new InvalidOperationException(review);
            if (group.Select(p => p.TenantId).Distinct().Count() != group.Count() ||
                group.Sum(p => p.RentAmount + p.RepairOffset) > lease.MonthlyRent ||
                !RentSchedule.IsBillable(lease, group.Key.ToDateTime(TimeOnly.MinValue)))
                throw new InvalidOperationException(review);
            if (group.Key == month) paid += group.Sum(p => p.RentAmount + p.RepairOffset);
            else later += group.Sum(p => p.RentAmount);
        }
        if (rent <= 0 || paid > rent || rule.MutualExitMode != "AgreedAmount" && agreedRent.HasValue)
            throw new InvalidOperationException(review);
        var due = rule.MutualExitMode switch
        {
            "Prorate" => decimal.Round(rent * period.OccupiedDays / period.Days, 2, MidpointRounding.AwayFromZero),
            "AgreedAmount" when agreedRent is decimal amount && amount >= 0 && amount <= rent &&
                decimal.Round(amount, 2) == amount => amount,
            "AgreedAmount" => throw new InvalidOperationException("Indica o valor acordado entre zero e a renda do período."),
            "PaidPeriodEnd" when through == period.LastDay && paid == rent => rent,
            "PaidPeriodEnd" => throw new InvalidOperationException("Escolhe o último dia de um período integralmente pago."),
            _ => throw new InvalidOperationException("Regra de acerto indisponível.")
        };

        var excess = Math.Max(0, paid - due);
        var finalCharges = charges.Where(p => p.Type == PaymentType.MonthlyRent &&
            RentSchedule.BillingPeriod(p) == month.ToDateTime(TimeOnly.MinValue)).ToArray();
        if (finalCharges.Length > 0)
        {
            var shares = RentSchedule.GetExpectedPayers(lease, due);
            if (finalCharges.Any(p => p.RepairOffset > shares.SingleOrDefault(x => x.TenantId == p.TenantId).Amount))
                throw new InvalidOperationException(review);
            excess = finalCharges.Sum(p => Math.Max(0, p.RentAmount + p.RepairOffset -
                shares.SingleOrDefault(x => x.TenantId == p.TenantId).Amount));
        }

        // Keep separate balances. Earlier debts, deposits and service credits are not part of this calculation.
        return new(rule.MutualExitMode, rule.Revision, through, period, rent, due, paid, unused, later,
            Math.Max(0, due - paid + excess), excess);
    }
}
