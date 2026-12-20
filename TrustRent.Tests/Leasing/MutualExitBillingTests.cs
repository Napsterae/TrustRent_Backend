using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

public class MutualExitBillingTests
{
    private static readonly DateOnly LastDay = new(2028, 3, 30);
    private readonly Lease lease = new()
    {
        Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), TenantId = Guid.NewGuid(),
        StartDate = new DateTime(2028, 1, 31, 0, 0, 0, DateTimeKind.Utc),
        EndDate = new DateTime(2029, 1, 31, 0, 0, 0, DateTimeKind.Utc),
        DurationMonths = 12, AdvanceAtStart = true, AdvanceRentMonths = 2,
        MonthlyRent = 930, Status = LeaseStatus.Active
    };

    private Payment Initial()
    {
        var payment = new Payment
        {
            LeaseId = lease.Id, TenantId = lease.TenantId, LandlordId = lease.LandlordId,
            Amount = 3790, DepositAmount = 1000, RentAmount = 930, AdvanceRentAmount = 1860,
            Type = PaymentType.InitialPayment, Status = PaymentStatus.Succeeded
        };
        RentSchedule.SetAllocation(payment, lease, lease.StartDate);
        return payment;
    }

    [Fact]
    public void ProratesInclusiveDaysFromClampedAnniversaryAndKeepsDepositOut()
    {
        var rule = new AdvanceRentPolicy { Revision = 8 };
        var q = MutualExitBilling.Quote(lease, rule, new DateOnly(2028, 3, 14), null, [Initial()]);
        Assert.Equal(new DateOnly(2028, 2, 29), q.Period.Start);
        Assert.Equal(LastDay, q.Period.LastDay);
        Assert.Equal((15, 31, 450m, 480m, 930m),
            (q.Period.OccupiedDays, q.Period.Days, q.FinalRent, q.ExcessForPeriod, q.UnusedAdvances));
        rule.MutualExitMode = "PaidPeriodEnd";
        Assert.Equal("Prorate", q.Mode);
        Assert.Equal(8, q.Revision);
        Assert.Equal(0m, q.Outstanding);
    }

    [Fact]
    public void ManualAmountRequiresValidCentsAndExplicitZeroIsDifferentFromOmission()
    {
        var rule = new AdvanceRentPolicy { MutualExitMode = "AgreedAmount" };
        foreach (var amount in new decimal?[] { null, -1, 1.005m, 931 })
            Assert.Throws<InvalidOperationException>(() => MutualExitBilling.Quote(lease, rule, LastDay, amount, [Initial()]));
        var q = MutualExitBilling.Quote(lease, rule, LastDay, 0, [Initial()]);
        Assert.Equal(930m, q.ExcessForPeriod);
        Assert.Equal(930m, q.UnusedAdvances);
        Assert.Throws<InvalidOperationException>(() => MutualExitBilling.Quote(lease, new(), LastDay, 1, [Initial()]));
    }

    [Fact]
    public void PaidPeriodOnlyRequiresBothTheBoundaryAndReconciledPayment()
    {
        var rule = new AdvanceRentPolicy { MutualExitMode = "PaidPeriodEnd" };
        Assert.Throws<InvalidOperationException>(() => MutualExitBilling.Quote(lease, rule, LastDay.AddDays(-1), null, [Initial()]));
        Assert.Equal(930, MutualExitBilling.Quote(lease, rule, LastDay, null, [Initial()]).FinalRent);
        lease.AdvanceAtStart = false;
        Assert.Throws<InvalidOperationException>(() => MutualExitBilling.Quote(lease, rule, LastDay, null, [Initial()]));
        var monthly = new Payment
        {
            LeaseId = lease.Id, TenantId = lease.TenantId, LandlordId = lease.LandlordId,
            Type = PaymentType.MonthlyRent, Amount = 930, RentAmount = 930, Status = PaymentStatus.Succeeded
        };
        RentSchedule.SetAllocation(monthly, lease, lease.StartDate.AddMonths(1));
        var q = MutualExitBilling.Quote(lease, rule, LastDay, null, [Initial(), monthly]);
        Assert.Equal(1860, q.UnusedAdvances);
        monthly.RequiresReconciliation = true;
        Assert.Throws<InvalidOperationException>(() => MutualExitBilling.Quote(lease, rule, LastDay, null, [Initial(), monthly]));
    }
}
