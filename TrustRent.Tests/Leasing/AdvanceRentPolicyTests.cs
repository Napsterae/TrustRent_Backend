using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Tests.Leasing;

public class AdvanceRentPolicyTests
{
    [Theory]
    [InlineData(true, 0, "011111")]
    [InlineData(true, 1, "001111")]
    [InlineData(true, 2, "000111")]
    [InlineData(false, 2, "011100")]
    [InlineData(null, 2, "011100")]
    public void NoDoubleCollectionAcrossRenewal(bool? beginning, int advances, string expected)
    {
        var start = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        var lease = new Lease { StartDate = start, EndDate = start.AddMonths(6), DurationMonths = 6,
            AdvanceAtStart = beginning, AdvanceRentMonths = advances };
        string Schedule(int count) => string.Concat(Enumerable.Range(0, count)
            .Select(i => RentSchedule.IsBillable(lease, start.AddMonths(i)) ? "1" : "0"));
        Assert.Equal(expected + "0", Schedule(7));
        if (beginning == null) return; // Existing contracts retain their original final-month convention.
        lease.EndDate = lease.EndDate.AddMonths(6);
        Assert.Equal(expected + "1111110", Schedule(13));
    }
}
