using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

public class ActivationCreditTests
{
    private static LeasingDbContext Database() => new(new DbContextOptionsBuilder<LeasingDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static Lease Rental(Lease? previous = null) => new()
    {
        Id = Guid.NewGuid(), PropertyId = previous?.PropertyId ?? Guid.NewGuid(),
        LandlordId = previous?.LandlordId ?? Guid.NewGuid(), TenantId = Guid.NewGuid(),
        ActivationMode = "Credit", CreditDays = 30, AdvanceAtStart = true, DurationMonths = 12,
        Status = previous == null ? LeaseStatus.Cancelled : LeaseStatus.AwaitingServiceActivation,
        ServicePaidAt = previous == null ? DateTime.UtcNow.AddDays(-40) : null,
        ServiceIntentId = previous == null ? "pi_fake" : null
    };

    private static ActivationRefundJob Worker(LeasingDbContext db, IActivationRefunds gateway) =>
        new(db, gateway, Mock.Of<INotificationService>(), NullLogger<ActivationRefundJob>.Instance);

    [Theory]
    [InlineData("Credit")]
    [InlineData("Ask")]
    [InlineData("Refund")]
    public async Task UnusedOrUnansweredCreditRefundsExactlyOnce(string mode)
    {
        using var db = Database();
        var original = Rental();
        original.ActivationMode = mode;
        db.Add(original);
        await new ActivationLedger(db).ReleaseAsync(original, DateTime.UtcNow.AddDays(mode == "Refund" ? -1 : -31));
        await db.SaveChangesAsync();
        var gateway = new Mock<IActivationRefunds>();
        gateway.SetupSequence(g => g.ReconcileAsync(It.IsAny<Lease>(), It.IsAny<ActivationCredit>()))
            .ReturnsAsync(new RefundResult("re_1", "pending")).ReturnsAsync(new RefundResult("re_1", "succeeded"));
        var worker = Worker(db, gateway.Object);
        await worker.ExecuteAsync();
        var pending = await db.ActivationCredits.SingleAsync();
        Assert.Equal(CreditState.RefundPending, pending.State);
        Assert.Equal("re_1", pending.RefundId);
        await worker.ExecuteAsync();
        await worker.ExecuteAsync();
        Assert.Equal(CreditState.Refunded, (await db.ActivationCredits.SingleAsync()).State);
        gateway.Verify(g => g.ReconcileAsync(It.IsAny<Lease>(), It.IsAny<ActivationCredit>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ChoiceIsOwnedAndCannotBeRefundedAfterReservation()
    {
        using var db = Database();
        var source = Rental();
        source.ActivationMode = "Ask";
        db.Add(source);
        var ledger = new ActivationLedger(db);
        var now = DateTime.UtcNow;
        await ledger.ReleaseAsync(source, now);
        await db.SaveChangesAsync();
        var row = await db.ActivationCredits.SingleAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => ledger.ChooseAsync(row.Id, source.TenantId, true, now));
        await ledger.ChooseAsync(row.Id, source.LandlordId, false, now);
        var other = Rental(source);
        other.PropertyId = Guid.NewGuid();
        Assert.Empty(await ledger.AvailableAsync(other, now, false));
        other.PropertyId = source.PropertyId;
        other.LandlordId = Guid.NewGuid();
        Assert.Empty(await ledger.AvailableAsync(other, now, false));
        await ledger.ChooseAsync(row.Id, source.LandlordId, true, now);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.ChooseAsync(row.Id, source.LandlordId, false, now));
        Assert.Equal(CreditState.RefundPending, row.State);
    }

    [Theory]
    [InlineData(12, 6000)]
    [InlineData(6, 3000)]
    public async Task ActivationOnDay29KeepsOriginalDeadlineThroughSecondCancellation(int months, int amount)
    {
        using var db = Database();
        var source = Rental();
        var next = Rental(source);
        next.DurationMonths = months;
        db.AddRange(source, next);
        var ledger = new ActivationLedger(db);
        var now = DateTime.UtcNow;
        await ledger.ReleaseAsync(source, now.AddDays(-31));
        await db.SaveChangesAsync();
        var row = await db.ActivationCredits.SingleAsync();
        var deadline = row.ExpiresAt;
        var day29 = deadline.AddDays(-1);
        var quote = new ServicePricingDto("test", 60, 30, 5, 0, 0, 0, null, null, "", "", null,
            CreditApplied: amount / 100m, CreditReference: ActivationLedger.Reference([row]));
        await ledger.ReserveAsync(next, quote, day29);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.ChooseAsync(row.Id, source.LandlordId, true, day29));
        await ledger.ApplyAsync(next, day29);
        next.Status = LeaseStatus.AwaitingSignatures;
        next.ServicePaidAt = day29;
        await db.SaveChangesAsync();
        Assert.Equal(amount, row.Cents);
        Assert.Equal(CreditState.Applied, row.State);
        Assert.Equal(6000 - amount, await db.ActivationCredits.Where(c => c.State == CreditState.RefundPending).SumAsync(c => c.Cents));
        next.Status = LeaseStatus.Cancelled;
        await ledger.ReleaseAsync(next, now);
        await db.SaveChangesAsync();
        Assert.Equal(deadline, row.ExpiresAt);
        Assert.Equal(CreditState.RefundPending, row.State);
        Assert.Equal(6000, await db.ActivationCredits.SumAsync(c => c.Cents));
    }

    [Theory]
    [InlineData(true, CreditState.Refunded)]
    [InlineData(false, CreditState.Review)]
    public async Task ExpiryCannotRefundUntilCheckoutIsClosed(bool closed, CreditState expected)
    {
        using var db = Database();
        var original = Rental();
        var replacement = Rental(original);
        replacement.ServiceIntentId = "pi_topup";
        replacement.ActivationCreditCents = 3000;
        original.DurationMonths = 6;
        db.AddRange(original, replacement);
        var now = DateTime.UtcNow;
        await new ActivationLedger(db).ReleaseAsync(original, now.AddDays(-31));
        await db.SaveChangesAsync();
        var row = await db.ActivationCredits.SingleAsync();
        row.Move(CreditState.Reserved, now.AddDays(-2));
        row.ReservedFor = replacement.Id;
        await db.SaveChangesAsync();
        var gateway = new Mock<IActivationRefunds>();
        gateway.Setup(g => g.CloseCheckoutAsync("pi_topup")).ReturnsAsync(closed);
        gateway.Setup(g => g.ReconcileAsync(It.IsAny<Lease>(), It.IsAny<ActivationCredit>()))
            .ReturnsAsync(new RefundResult("re_1", "succeeded"));
        await Worker(db, gateway.Object).ExecuteAsync();
        Assert.Equal(expected, (await db.ActivationCredits.SingleAsync()).State);
        gateway.Verify(g => g.ReconcileAsync(It.IsAny<Lease>(), It.IsAny<ActivationCredit>()),
            closed ? Times.Once() : Times.Never());
    }
}
