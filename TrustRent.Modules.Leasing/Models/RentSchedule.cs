using System.Text.RegularExpressions;

namespace TrustRent.Modules.Leasing.Models;

public static partial class RentSchedule
{
    // The initial payment covers the start month. Clause 4-A credits the final
    // months of the fixed term. An open-ended lease has no known last month.
    public static bool IsBillable(Lease lease, DateTime period)
    {
        var month = new DateTime(period.Year, period.Month, 1);
        var first = new DateTime(lease.StartDate.Year, lease.StartDate.Month, 1);
        var end = new DateTime(lease.EndDate.Year, lease.EndDate.Month, 1);
        return month > first && month < end.AddMonths(-Math.Max(0, lease.AdvanceRentMonths));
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
