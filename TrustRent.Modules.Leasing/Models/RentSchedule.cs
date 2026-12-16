using System.Text.RegularExpressions;

namespace TrustRent.Modules.Leasing.Models;

public static partial class RentSchedule
{
    public static int MonthIndex(Lease lease, DateTime date) =>
        (date.Year - lease.StartDate.Year) * 12 + date.Month - lease.StartDate.Month;

    public static int FirstRegularIndex(Lease lease) => 1 + (lease.AdvanceAtStart == true ? lease.AdvanceRentMonths : 0);

    public static string? Allocation(Lease lease)
    {
        if (lease.AdvanceRentMonths <= 0) return null;
        if (lease.AdvanceAtStart == true)
            return lease.AdvanceRentMonths == 1 ? "Segundo mês do arrendamento" : "Segundo e terceiro meses do arrendamento";
        return lease.AdvanceRentMonths == 1 ? "Último mês do prazo inicial" : "Últimos dois meses do prazo inicial";
    }

    public static bool IsBillable(Lease lease, DateTime period)
    {
        var index = MonthIndex(lease, period);
        var end = MonthIndex(lease, lease.EndDate);
        if (index < FirstRegularIndex(lease) || index >= end) return false;
        if (lease.AdvanceAtStart == true || lease.AdvanceRentMonths == 0) return true;
        // A renewal must not turn a prepaid period into arrears or apply the same credit again.
        var initialEnd = lease.AdvanceAtStart != null && lease.DurationMonths > 0 ? lease.DurationMonths : end;
        return index < initialEnd - lease.AdvanceRentMonths || index >= initialEnd;
    }

    public static DateTime DueDate(Lease lease, DateTime period) =>
        new(period.Year, period.Month, Math.Min(lease.StartDate.Day, DateTime.DaysInMonth(period.Year, period.Month)),
            0, 0, 0, DateTimeKind.Utc);

    [GeneratedRegex(@"_(\d{4})-(\d{2})(?:_|$)", RegexOptions.CultureInvariant)]
    private static partial Regex PeriodPattern();

    public static DateTime BillingPeriod(Payment payment)
    {
        var match = PeriodPattern().Match(payment.IdempotencyKey ?? "");
        if (match.Success && int.TryParse(match.Groups[1].Value, out var year) && year > 0
            && int.TryParse(match.Groups[2].Value, out var month) && month is >= 1 and <= 12)
            return new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc);

        return new DateTime(payment.CreatedAt.Year, payment.CreatedAt.Month, 1, 0, 0, 0, DateTimeKind.Utc);
    }

    public static IReadOnlyList<(Guid TenantId, decimal Amount)> GetExpectedPayers(Lease lease, decimal totalAmount)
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
}
