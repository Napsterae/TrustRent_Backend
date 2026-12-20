using System.Globalization;
using System.Text.Json;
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
        if (lease.MutualThrough is DateOnly last)
        {
            var due = DateOnly.FromDateTime(DueDate(lease, period));
            if (due > last || due == lease.FinalRentStart && lease.FinalRent == 0) return false;
        }
        var index = MonthIndex(lease, period);
        var end = lease.FinalRentStart is DateOnly final
            ? MonthIndex(lease, final.ToDateTime(TimeOnly.MinValue)) + 1 : MonthIndex(lease, lease.EndDate);
        if (index < FirstRegularIndex(lease) || index >= end) return false;
        if (lease.AdvanceAtStart == true || lease.AdvanceRentMonths == 0) return true;
        // A renewal must not turn a prepaid period into arrears or apply the same credit again.
        var initialEnd = lease.AdvanceAtStart != null && lease.DurationMonths > 0 ? lease.DurationMonths : end;
        return index < initialEnd - lease.AdvanceRentMonths || index >= initialEnd;
    }

    public static decimal PeriodRent(Lease lease, DateTime period, decimal regularRent) =>
        lease.FinalRentStart == DateOnly.FromDateTime(DueDate(lease, period)) && lease.FinalRent.HasValue
            ? lease.FinalRent.Value : regularRent;

    public static DateTime DueDate(Lease lease, DateTime period) =>
        new(period.Year, period.Month, Math.Min(lease.StartDate.Day, DateTime.DaysInMonth(period.Year, period.Month)),
            0, 0, 0, DateTimeKind.Utc);

    public static void SetAllocation(Payment payment, Lease lease, DateTime period)
    {
        var initial = payment.Type == PaymentType.InitialPayment;
        var due = initial ? lease.StartDate : DueDate(lease, period);
        payment.BillingMonth = new DateOnly(due.Year, due.Month, 1);
        payment.RentDueOn = DateOnly.FromDateTime(due);
        payment.AdvanceMonths = initial ? lease.AdvanceRentMonths : 0;
        if (payment.AdvanceMonths is > 0)
        {
            var end = lease.DurationMonths > 0 ? lease.DurationMonths : MonthIndex(lease, lease.EndDate);
            var offset = lease.AdvanceAtStart == true ? 1 : end - lease.AdvanceRentMonths;
            if (offset > 0) payment.FirstAdvanceMonth = payment.BillingMonth.Value.AddMonths(offset);
        }
    }

    [GeneratedRegex(@"^(?<month>[0-9]{4}-[0-9]{2})(?:_r[0-9]+)?(?:_voluntary)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex PeriodPattern();

    // Never use attempt creation, collection, or webhook dates to infer a rent period.
    public static DateTime? BillingPeriod(Payment payment)
    {
        if (payment.Type is not (PaymentType.InitialPayment or PaymentType.MonthlyRent)) return null;
        if (payment.BillingMonth is { } stored)
            return stored.Day == 1 ? stored.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) : null;
        if (payment.Type != PaymentType.MonthlyRent) return null;

        var key = payment.IdempotencyKey ?? "";
        var prefix = $"rent_{payment.LeaseId}_{payment.TenantId}_";
        var legacy = $"monthly-{payment.LeaseId}-";
        string? month = null;
        if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            month = PeriodPattern().Match(key[prefix.Length..]).Groups["month"].Value;
        else if (key.StartsWith(legacy, StringComparison.OrdinalIgnoreCase))
            month = key[legacy.Length..];
        else if (key.StartsWith("rent_", StringComparison.OrdinalIgnoreCase)) return null;

        if (!string.IsNullOrWhiteSpace(payment.Metadata))
        {
            try
            {
                using var json = JsonDocument.Parse(payment.Metadata);
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                bool Matches(string property, Guid id) => root.TryGetProperty(property, out var value)
                    && value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var found) && id == found;
                if ((root.TryGetProperty("trustrent_lease_id", out _) && !Matches("trustrent_lease_id", payment.LeaseId)) ||
                    (root.TryGetProperty("trustrent_tenant_id", out _) && !Matches("trustrent_tenant_id", payment.TenantId)))
                    return null;
                if (root.TryGetProperty("billing_period", out var period))
                {
                    if (period.ValueKind != JsonValueKind.String || (month != null && period.GetString() != month)) return null;
                    if (month == null && (!Matches("trustrent_lease_id", payment.LeaseId) ||
                        !Matches("trustrent_tenant_id", payment.TenantId))) return null;
                    month = period.GetString();
                }
            }
            catch (JsonException) { return null; }
        }
        return DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null;
    }

    public static bool UnassignedReceipt(Payment p) => p.Type == PaymentType.MonthlyRent &&
        p.Status != PaymentStatus.Failed && BillingPeriod(p) == null;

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
