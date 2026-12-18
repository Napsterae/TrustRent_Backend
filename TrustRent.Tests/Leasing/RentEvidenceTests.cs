using System.Text.Json;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Tests.Leasing;

public class RentEvidenceTests
{
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 11)]
    public void InitialAndMonthlyAllocationsAreIndependentOfTheCollectionDate(bool atStart, int advanceMonth)
    {
        var lease = new Lease { StartDate = new DateTime(2028, 1, 31, 0, 0, 0, DateTimeKind.Utc),
            DurationMonths = 12, AdvanceRentMonths = 2, AdvanceAtStart = atStart };
        var first = new Payment { Type = PaymentType.InitialPayment };
        RentSchedule.SetAllocation(first, lease, lease.StartDate);
        Assert.Equal(new DateOnly(2028, 1, 31), first.RentDueOn);
        Assert.Equal(new DateOnly(2028, advanceMonth, 1), first.FirstAdvanceMonth);
        Assert.Equal(2, first.AdvanceMonths);
        var rent = new Payment { Type = PaymentType.MonthlyRent, CreatedAt = lease.StartDate.AddMonths(3) };
        RentSchedule.SetAllocation(rent, lease, lease.StartDate.AddMonths(1));
        Assert.Equal(new DateOnly(2028, 2, 29), rent.RentDueOn);
        Assert.Equal(new DateOnly(2028, 2, 1), rent.BillingMonth);
        Assert.Equal(0, rent.AdvanceMonths);
        Assert.Null(rent.FirstAdvanceMonth);
    }

    [Fact]
    public void LegacyPeriodNeedsConsistentEvidenceForTheSamePayerAndLease()
    {
        var row = new Payment { Type = PaymentType.MonthlyRent, LeaseId = Guid.NewGuid(), TenantId = Guid.NewGuid(),
            CreatedAt = new DateTime(2027, 3, 10, 0, 0, 0, DateTimeKind.Utc) };
        var expected = new DateTime(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        string Metadata(string month) => JsonSerializer.Serialize(new
        {
            trustrent_lease_id = row.LeaseId, trustrent_tenant_id = row.TenantId, billing_period = month
        });
        Assert.Null(RentSchedule.BillingPeriod(row));
        row.IdempotencyKey = $"rent_{row.LeaseId}_{Guid.NewGuid()}_2027-02";
        Assert.Null(RentSchedule.BillingPeriod(row));
        row.IdempotencyKey = $"rent_{row.LeaseId}_{row.TenantId}_2027-02_r2_voluntary";
        Assert.Equal(expected, RentSchedule.BillingPeriod(row));
        row.Metadata = Metadata("2027-03");
        Assert.Null(RentSchedule.BillingPeriod(row));
        row.IdempotencyKey = null;
        row.Metadata = Metadata("2027-02");
        Assert.Equal(expected, RentSchedule.BillingPeriod(row));
        row.Metadata = Metadata("2027-13");
        Assert.Null(RentSchedule.BillingPeriod(row));
        row.Metadata = "{";
        Assert.Null(RentSchedule.BillingPeriod(row));
    }
}
