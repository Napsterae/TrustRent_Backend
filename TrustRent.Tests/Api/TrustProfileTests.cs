using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;
using System.Text.Json;

namespace TrustRent.Tests.Api;

public class TrustProfileTests
{
    [Fact]
    public void SettingsAndPropertyIndicatorsNeverInventVerification()
    {
        Assert.False(new TrustPolicy().Exchange);
        Assert.NotNull((new TrustPolicy { AfterCompletionDays = 1, WarningHours = 24 }).Validate());
        Assert.NotNull((new TrustPolicy { MinimumPropertyTenancies = 4 }).Validate());
        Assert.False(TrustPolicy.Parse("{").Exchange);
        Assert.False(TrustPolicy.Parse("{\"Exchange\":true,\"ExchangeDays\":0}").Exchange);
        var property = new Property { EnergyCertificateNumber = "secret", EnergyClass = "A",
            EnergyCertificateExpiryDate = DateTime.UtcNow.Date.AddDays(1), UsageLicensePre1951Exempt = true };
        var facts = PropertyChecks.From(property, DateTime.UtcNow);
        Assert.Equal("supplied", facts.Energy);
        Assert.Equal("declaredExemption", facts.Licence);
        Assert.Equal("expired", PropertyChecks.From(property, DateTime.UtcNow.AddDays(3)).Energy);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(facts));
        Assert.False(facts.Ownership);
    }

    [Theory]
    [InlineData("Official")]
    [InlineData("Informal")]
    public async Task IsolatesRolesAndSettledSharesAndRecomputesDisputes(string mode)
    {
        using var users = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var db = new LeasingDbContext(new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var profiles = new TrustProfileService(users, db, new ConfigurationBuilder().Build());
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var today = start.AddMonths(3);
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        foreach (var id in new[] { tenant, owner, other })
            users.Users.Add(new User { Id = id, CreatedAt = start, IsIdentityVerified = true, IdentityExpiryDate = start.AddDays(2) });
        await users.SaveChangesAsync();
        var lease = new Lease { Id = Guid.NewGuid(), MonthlyRent = 900, TenantId = tenant, CoTenantId = other,
            TenantSharePercentage = 50, LandlordId = owner, StartDate = start, EndDate = today, Status = LeaseStatus.Expired,
            ContractType = mode };
        Payment Paid(PaymentType type, DateTime due, decimal amount)
        {
            var p = new Payment { Id = Guid.NewGuid(), LeaseId = lease.Id, TenantId = tenant, LandlordId = owner,
                Amount = amount, AmountReceived = amount, RentAmount = amount, Status = PaymentStatus.Succeeded,
                StripePaymentIntentId = "pi_" + Guid.NewGuid(), StripeTransferId = "tr_test", PaidAt = due,
                ProviderConfirmedAt = due, InitiatedAt = due, Type = type };
            RentSchedule.SetAllocation(p, lease, due);
            return p;
        }
        var initial = Paid(PaymentType.InitialPayment, start, 900);
        var monthly = Paid(PaymentType.MonthlyRent, start.AddMonths(1), 450);
        var published = new Review { LeaseId = lease.Id, Rating = 5, ReviewedUserId = tenant, ReviewerId = owner,
            PublishedAt = today, Type = ReviewType.LeaseReview, Status = ReviewStatus.Published, Comment = "private" };
        db.AddRange(lease, initial, monthly, published);
        await db.SaveChangesAsync();
        async Task<TrustSummary> Read(Guid who, bool asOwner = false) =>
            (await profiles.BuildAsync(who, asOwner, new TrustPolicy(), today))!;
        Assert.Equal(0, (await Read(tenant)).Relationships);
        db.LeaseHistories.Add(new LeaseHistory { LeaseId = lease.Id, Action = "LeaseActivatedAfterPayment", CreatedAt = start });
        await db.SaveChangesAsync();
        var summary = await Read(tenant);
        Assert.False(summary.Identity);
        var evidence = await profiles.EvidenceAsync(tenant, new TrustPolicy(), today);
        Assert.Equal(DateOnly.FromDateTime(start.AddDays(2)), evidence!.IdentityThrough);
        Assert.Equal(0, evidence.Score!.Identity);
        Assert.Equal(15, evidence.Score.Reviews);
        Assert.Equal(65, evidence.Score.Total);
        Assert.Null(await profiles.EvidenceAsync(Guid.NewGuid(), new TrustPolicy(), today));
        Assert.Null(await profiles.EvidenceAsync(tenant, new TrustPolicy { PrivateProfiles = false }, today));
        var limited = await profiles.EvidenceAsync(tenant, new TrustPolicy { ShowIdentity = false }, today);
        Assert.Null(limited!.Score);
        Assert.Null(limited.IdentityThrough);
        Assert.DoesNotContain("IdentityThrough", JsonSerializer.Serialize(summary));
        var redacted = await profiles.BuildAsync(tenant, false, new TrustPolicy
        {
            ShowIdentity = false, ShowPhone = false, ShowAddress = false, ShowTaxClearance = false,
            ShowReviews = false, ShowPunctuality = false
        }, today);
        Assert.Null(redacted!.Identity);
        Assert.Null(redacted.Phone);
        Assert.Null(redacted.Address);
        Assert.Null(redacted.TaxClearance);
        Assert.Null(redacted.Rent);
        Assert.Null(redacted.Reviews);
        Assert.Equal(1, summary.Completed);
        Assert.Equal(90, summary.ManagedDays);
        Assert.Equal(new RentRecord(1, 1, 0, 0, 8), summary.Rent);
        Assert.Equal(5m, summary.Reviews!.Average);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(summary));
        Assert.DoesNotContain(owner.ToString(), JsonSerializer.Serialize(summary));
        Assert.Null((await Read(other)).Rent);
        Assert.Null((await Read(owner, true)).Rent);
        Assert.Equal(0, (await Read(tenant, true)).Relationships);
        published.Status = ReviewStatus.Submitted;
        monthly.RequiresReconciliation = true;
        lease.ManagementEndedAt = start.AddDays(35);
        lease.Status = LeaseStatus.ManagementEnded;
        await db.SaveChangesAsync();
        summary = await Read(tenant);
        Assert.Equal(0, summary.Completed);
        Assert.Equal(35, summary.ManagedDays);
        Assert.Null(summary.Rent);
        Assert.Equal(0, summary.Reviews!.Count);
        Assert.Equal(50, (await profiles.EvidenceAsync(tenant, new TrustPolicy(), today))!.Score!.Total);
        initial.DisputedAmount = 100;
        await db.SaveChangesAsync();
        Assert.Equal(0, (await Read(tenant)).Relationships);
        Assert.Null(await profiles.BuildAsync(tenant, false, new TrustPolicy { PrivateProfiles = false }, today));
    }
}
