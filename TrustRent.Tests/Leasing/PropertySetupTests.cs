using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

public class PropertySetupTests
{
    [Fact]
    public void RequirementsRespectStageRegimeSourceConfidenceAndReviewExpiry()
    {
        var now = DateTime.UtcNow;
        var policy = new AdvanceRentPolicy { PermanentOwnershipStage = "Activation", TemporaryOwnershipStage = "Publication",
            OwnershipValidityDays = 30, MinimumReadConfidence = 90, OwnershipEvidence = "Registry" };
        Assert.Null(policy.Requirement(LeaseRegime.PermanentHousing, true));
        Assert.NotNull(policy.Requirement(LeaseRegime.NonPermanentHousing, true));
        var rule = policy.Requirement(LeaseRegime.OpenEnded, false)!;
        string? Check(string source, int? confidence) => rule.Issue(OwnershipVerificationStatus.IdentityMatched,
            null, now, source, confidence, now);
        Assert.NotNull(Check("Tax", 100));
        Assert.NotNull(Check("Registry", null));
        Assert.NotNull(Check("Registry", 89));
        Assert.Null(Check("Registry", 90));
        rule = rule with { Evidence = "Manual" };
        Assert.NotNull(Check("Registry", 100));
        Assert.NotNull(rule.Issue(OwnershipVerificationStatus.Verified, now.AddDays(-30), null, null, null, now));
        Assert.Null(rule.Issue(OwnershipVerificationStatus.Verified, now, null, null, null, now));
    }

    [Fact]
    public async Task RemindersOnlyReachOwnerOncePerIntervalAndStopOnReadinessOrCancellation()
    {
        var now = DateTime.UtcNow;
        await using var db = new LeasingDbContext(new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var lease = new Lease { Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), PropertyId = Guid.NewGuid(),
            ApplicationId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Status = LeaseStatus.AwaitingServiceActivation,
            CreatedAt = now.AddDays(-10), RequiresServiceActivation = true };
        db.Add(lease);
        var rule = new AdvanceRentPolicy { SetupReminderDays = 0 };
        db.Add(rule);
        await db.SaveChangesAsync();
        var catalog = new Mock<ICatalogAccessService>();
        catalog.Setup(x => x.GetApplicationContextAsync(lease.ApplicationId)).ReturnsAsync(new ApplicationContext
            { SelectedLeaseId = lease.Id, LandlordId = lease.LandlordId, PropertyId = lease.PropertyId });
        var accounts = new Mock<IStripeAccountService>();
        var messages = new Mock<INotificationService>();
        Task Run(int days) => PropertySetup.RemindAsync(db, accounts.Object, catalog.Object, messages.Object,
            NullLogger.Instance, now.AddDays(days));
        await Run(0);
        Assert.Empty(messages.Invocations);
        rule.SetupReminderDays = 7;
        await db.SaveChangesAsync();
        await Run(0);
        await Run(1);
        await Run(7);
        accounts.Setup(x => x.GetDefaultAccountAsync(lease.LandlordId)).ReturnsAsync(new StripeAccountDto(
            Guid.NewGuid(), lease.LandlordId, null, "acct_test", true, true, true, true, now));
        await Run(14);
        accounts.Reset();
        lease.Status = LeaseStatus.Cancelled;
        await db.SaveChangesAsync();
        await Run(15);
        messages.Verify(x => x.SendNotificationAsync(lease.LandlordId, "LeaseActivationReminder",
            It.IsAny<string>(), lease.Id), Times.Exactly(2));
        messages.VerifyNoOtherCalls();
    }
}
