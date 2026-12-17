using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

public class ServicePricingTests
{
    private static Lease NewLease(int months, int advance = 0)
    {
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        return new Lease
        {
            Id = Guid.NewGuid(), StartDate = start, EndDate = start.AddMonths(months),
            DurationMonths = months, AdvanceAtStart = true, AdvanceRentMonths = advance,
            TenantId = Guid.NewGuid(), ServicePaidAt = start, RequiresServiceActivation = true,
            LeaseRegime = LeaseRegime.NonPermanentHousing
        };
    }

    [Theory]
    [InlineData(1, 0, 0, 30)]
    [InlineData(2, 0, 30, 60)]
    [InlineData(3, 0, 30, 90)]
    [InlineData(3, 2, 0, 90)]
    [InlineData(6, 0, 30, 180)]
    [InlineData(6, 1, 30, 180)]
    [InlineData(7, 0, 45, 210)]
    [InlineData(9, 2, 45, 270)]
    [InlineData(10, 0, 60, 300)]
    [InlineData(12, 0, 60, 360)]
    [InlineData(13, 0, 60, 390)]
    [InlineData(36, 0, 60, 1080)]
    public async Task MonthlyReservationsMatchCheckout(int months, int advances, int price, int expectedCost)
    {
        var lease = NewLease(months, advances);
        var plan = ServicePricing.Preview(lease);
        Assert.Equal(price, ServicePricing.Activation(lease));
        Assert.Equal(expectedCost, plan.TotalFees);
        if (months == 12)
            Assert.Equal(new[] { 5m, 5m, 10m }, plan.Discounts.TakeLast(3).Select(x => x.Discount));
        using var db = new LeasingDbContext(new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Add(lease);
        await db.SaveChangesAsync();
        for (var i = 0; i < months; i++)
        {
            var date = lease.StartDate.AddMonths(i);
            if (!RentSchedule.IsBillable(lease, date))
            {
                Assert.Equal(0, await ServicePricing.ReserveMonthlyAsync(db, lease, lease.TenantId, date));
                continue;
            }
            var credit = await ServicePricing.ReserveMonthlyAsync(db, lease, lease.TenantId, date);
            Assert.Equal(plan.Discounts.SingleOrDefault(x => x.Month == i + 1)?.Discount ?? 0, credit);
            db.Add(new Payment { LeaseId = lease.Id, TenantId = lease.TenantId, ActivationDiscount = credit,
                Type = PaymentType.MonthlyRent, Status = PaymentStatus.Succeeded, CreatedAt = date, StripePaymentIntentId = $"pi_{i}" });
            await db.SaveChangesAsync();
        }
        Assert.Equal(plan.TotalDiscount, (await ServicePricing.BalanceAsync(db, lease)).Used);
    }

    [Theory]
    [InlineData(6, 1, 15)]
    [InlineData(7, 2, 30)]
    [InlineData(9, 0, 10)]
    [InlineData(10, 2, 30)]
    [InlineData(12, 0, 10)]
    public void OnlyLastEligiblePaymentSettlesRemainingDiscount(int months, int advances, int last)
    {
        var plan = ServicePricing.Preview(NewLease(months, advances));
        Assert.All(plan.Discounts.SkipLast(1), row => Assert.Equal(5, row.Discount));
        Assert.Equal(last, plan.Discounts.Last().Discount);
        Assert.Equal(months, plan.Discounts.Last().Month);
    }

    [Fact]
    public async Task FinalSplitHonoursReservationsAndFailedPaymentsDoNotConsumeCredit()
    {
        var lease = NewLease(3);
        lease.CoTenantId = Guid.NewGuid();
        lease.TenantSharePercentage = 50;
        using var db = new LeasingDbContext(new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var second = lease.StartDate.AddMonths(1);
        var last = second.AddMonths(1);
        var firstShare = await ServicePricing.ReserveMonthlyAsync(db, lease, lease.TenantId, second);
        Assert.Equal(2.50m, firstShare);
        var payment = new Payment { LeaseId = lease.Id, TenantId = lease.TenantId, ActivationDiscount = firstShare,
            Type = PaymentType.MonthlyRent, Status = PaymentStatus.Processing, CreatedAt = second, StripePaymentIntentId = "pi_split" };
        db.Add(payment);
        await db.SaveChangesAsync();
        Assert.Equal(2.50m, await ServicePricing.ReserveMonthlyAsync(db, lease, lease.CoTenantId.Value, second));
        payment.Status = PaymentStatus.Failed;
        await db.SaveChangesAsync();
        Assert.Equal(15m, await ServicePricing.ReserveMonthlyAsync(db, lease, lease.TenantId, last));
        Assert.Equal(30m, (await ServicePricing.BalanceAsync(db, lease)).Available);
    }

    [Fact]
    public void OpenEndedOrPreviousTermsPreserveFiveEuroRate()
    {
        var lease = NewLease(3);
        lease.LeaseRegime = LeaseRegime.OpenEnded;
        Assert.Null(ServicePricing.Preview(lease).TotalFees);
        Assert.Equal(12, ServicePricing.Preview(lease).Discounts.Count);
        lease.LeaseRegime = LeaseRegime.NonPermanentHousing;
        lease.AdvanceAtStart = null;
        Assert.Equal(60, ServicePricing.Activation(lease));
        Assert.Equal(ServicePricing.Conditions, ServicePricing.TermsFor(lease));
    }
}
