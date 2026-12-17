using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

public class LeaseBoundaryTests
{
    private static readonly DateTime End = new(2027, 7, 1, 0, 0, 0, DateTimeKind.Utc);
    private static LeasingDbContext Context() => new(new DbContextOptionsBuilder<LeasingDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private static LeaseBoundaryProcessor Job(LeasingDbContext db) =>
        new(db, Mock.Of<INotificationService>(), Mock.Of<ILogger<LeaseBoundaryProcessor>>());

    private static Lease Active() => new()
    {
        Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), TenantId = Guid.NewGuid(),
        PropertyId = Guid.NewGuid(), ApplicationId = Guid.NewGuid(), Status = LeaseStatus.Active,
        MonthlyRent = 800, StartDate = End.AddYears(-3), EndDate = End, DurationMonths = 36,
        AllowsRenewal = true, LeaseRegime = LeaseRegime.PermanentHousing
    };

    [Fact]
    public async Task TemporaryReminders_OncePerWindowAndTerm_NoSilentRenewal()
    {
        await using var db = Context();
        var lease = Active();
        lease.LeaseRegime = LeaseRegime.NonPermanentHousing;
        lease.AllowsRenewal = false;
        lease.CoTenantId = Guid.NewGuid();
        var notices = new Mock<INotificationService>();
        var processor = new LeaseBoundaryProcessor(db, notices.Object, Mock.Of<ILogger<LeaseBoundaryProcessor>>());
        db.AddRange(lease, Active());
        await db.SaveChangesAsync();
        foreach (var days in new[] { 31, 30, 29, 15, 14, 0 })
            await processor.RemindTemporaryAsync(End.AddDays(-days));
        Assert.Equal(2, await db.LeaseHistories.CountAsync());
        foreach (var actor in new[] { lease.LandlordId, lease.TenantId, lease.CoTenantId.Value })
            notices.Verify(n => n.SendNotificationAsync(actor, "lease", It.IsAny<string>(), lease.Id), Times.Exactly(2));
        await processor.ProcessAsync(End);
        Assert.Equal(LeaseStatus.Expired, lease.Status);
        Assert.Null(lease.PropertyReleasedAt);
    }

    [Fact]
    public async Task HandoverClock_UsesInclusiveDeadlineAndPausesWithoutAssumingVacancy()
    {
        await using var db = Context();
        var lease = Active();
        lease.Status = LeaseStatus.Expired;
        lease.HandoverDays = new AdvanceRentPolicy().HandoverDays;
        lease.CoTenantId = Guid.NewGuid();
        lease.GuarantorUserId = Guid.NewGuid();
        var legacy = Active();
        legacy.Status = LeaseStatus.TerminatedEarly;
        db.AddRange(lease, legacy);
        await db.SaveChangesAsync();
        var today = DateOnly.FromDateTime(End);
        var notices = new Mock<INotificationService>();
        Task Run(int offset) => HandoverPolicy.ProcessAsync(db, today.AddDays(offset), notices.Object,
            Mock.Of<ILogger<LeaseBoundaryProcessor>>());
        await Run(0);
        await Run(0);
        Assert.Equal(today.AddDays(14), lease.HandoverDueOn);
        var issue = new LeaseDispute { LeaseId = lease.Id, Kind = "Deposit", OpenedById = lease.TenantId, DecisionId = Guid.NewGuid() };
        db.Add(issue);
        await db.SaveChangesAsync();
        await Run(5);
        await Run(21);
        Assert.Null(lease.HandoverAssumedAt);
        Assert.Equal(today.AddDays(5), lease.HandoverPausedOn);
        issue.ResolvedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await Run(22);
        Assert.Equal(today.AddDays(31), lease.HandoverDueOn);
        await Run(31);
        Assert.Null(lease.HandoverAssumedAt);
        await Run(32);
        await Run(33);
        Assert.NotNull(lease.HandoverAssumedAt);
        Assert.Null(lease.PropertyReleasedAt);
        Assert.Null(lease.LandlordHandoverAt);
        Assert.Null(lease.TenantHandoverAt);
        Assert.Null(legacy.HandoverDueOn);
        Assert.Empty(db.Payments);
        Assert.Single(db.LeaseHistories.Where(h => h.Action == "HandoverAssumed"));
        foreach (var actor in new[] { lease.LandlordId, lease.TenantId, lease.CoTenantId.Value, lease.GuarantorUserId.Value })
            notices.Verify(n => n.SendNotificationAsync(actor, "lease", It.IsAny<string>(), lease.Id), Times.Exactly(4));
    }

    private static void Serve(LeasingDbContext db, Lease lease, DateTime date, bool landlord,
        LeaseRenewalNotification? renewal = null, LeaseTerminationRequest? exit = null, bool confirmed = true, DateTime? recordedAt = null)
    {
        var text = exit == null ? LeaseDecisionPolicy.OppositionText(lease)
            : LeaseDecisionPolicy.ExitText(lease, exit.ProposedTerminationDate);
        var log = new LegalCommunicationLog
        {
            LeaseId = lease.Id, SenderId = landlord ? lease.LandlordId : lease.TenantId,
            RecipientId = landlord ? lease.TenantId : lease.LandlordId, RenewalNotificationId = renewal?.Id,
            TerminationRequestId = exit?.Id, Content = text, SentAt = date.AddDays(-1),
            CommunicationType = exit == null ? "NonRenewalResponse" : "EarlyTerminationNotice",
            ContentHash = NoticeDeliveryRules.Hash(text)
        };
        db.AddRange(log, new NoticeDelivery
        {
            CommunicationId = log.Id, Revision = 1, ActorId = log.SenderId, RecipientId = log.RecipientId,
            DeliveredContent = text, ContentHash = log.ContentHash, Method = "RegisteredPost",
            Reference = "AR-123", Declaration = NoticeDeliveryRules.Statement,
            RecipientDeclaration = confirmed ? NoticeDeliveryRules.SingleRecipient : null,
            ServedOn = DateOnly.FromDateTime(date), RecordedAt = recordedAt ?? date
        });
    }

    [Fact]
    public async Task ConcurrentUpdates_RetryEachTermIndependently()
    {
        await using var db = Context();
        db.AddRange(Active(), Active());
        await db.SaveChangesAsync();

        var conflicted = new HashSet<Guid>();
        db.SavingChanges += (_, _) =>
        {
            var decision = db.ChangeTracker.Entries<LeaseRenewalNotification>().Single(n => n.State == EntityState.Added);
            if (conflicted.Add(decision.Entity.LeaseId))
                throw new DbUpdateConcurrencyException("Concurrent decision");
        };
        await Job(db).ProcessAsync(End);
        await Job(db).ProcessAsync(End);

        Assert.Equal(2, conflicted.Count);
        Assert.Equal(2, await db.LeaseRenewalNotifications.CountAsync(n => n.Outcome == "Renewed"));
        Assert.All(await db.Leases.AsNoTracking().ToListAsync(), lease => Assert.Equal(End.AddYears(3), lease.EndDate));
    }

    [Theory]
    [InlineData(true, "valid", "NonRenewed")]
    [InlineData(false, "valid", "NonRenewed")]
    [InlineData(true, "retired", "Renewed")]
    [InlineData(true, "click", "Renewed")]
    [InlineData(false, "click", "Renewed")]
    [InlineData(false, "silent", "Renewed")]
    [InlineData(true, "backfilled", "NeedsReview")]
    [InlineData(true, "late", "NeedsReview")]
    [InlineData(false, "late", "NeedsReview")]
    [InlineData(true, "protected", "NeedsReview")]
    [InlineData(false, "protected", "NonRenewed")]
    [InlineData(true, "disputed", "NeedsReview")]
    [InlineData(false, "additional", "NeedsReview")]
    [InlineData(true, "unconfirmed", "NeedsReview")]
    public async Task Opposition_UsesPartyDeadlineAndLatestEvidence(bool landlord, string scenario, string expected)
    {
        await using var db = Context();
        var lease = Active();
        if (scenario == "protected") { lease.DurationMonths = 12; lease.StartDate = End.AddYears(-1); }
        if (scenario == "additional") lease.CoTenantId = Guid.NewGuid();
        var notice = new LeaseRenewalNotification
        {
            Id = Guid.NewGuid(), LeaseId = lease.Id, TermEnd = End, DeadlineDate = End.AddDays(-120),
            LandlordNoticeDays = 120, TenantNoticeDays = 90,
            LandlordResponse = landlord ? "Cancel" : null,
            TenantResponse = landlord || scenario == "silent" ? null : "Cancel",
            DisputedAt = scenario == "disputed" ? End.AddDays(-5) : null
        };
        db.AddRange(lease, notice);
        if (scenario == "retired")
            db.Add(new LeaseDispute { DecisionId = notice.Id, OpenedById = lease.TenantId, LeaseId = lease.Id,
                ResolvedAt = End.AddDays(-1), Resolution = "Continue" });
        if (scenario is not ("silent" or "click"))
            Serve(db, lease, End.AddDays((landlord ? -120 : -90) + (scenario == "late" ? 1 : 0)),
                landlord, notice, confirmed: scenario != "unconfirmed",
                recordedAt: scenario == "backfilled" ? End : null);
        await db.SaveChangesAsync();

        Assert.Equal(landlord && expected == "NonRenewed",
            await LeaseDecisionPolicy.LandlordOpposedAsync(db, lease, End.AddDays(-1)));
        await Job(db).ProcessAsync(End.AddDays(-1));
        Assert.Equal(End, lease.EndDate);
        await Job(db).ProcessAsync(End);
        await Job(db).ProcessAsync(End);
        Assert.Equal(expected, notice.Outcome);
        Assert.Equal(expected == "NonRenewed" ? LeaseStatus.Expired : LeaseStatus.Active, lease.Status);
        Assert.Equal(expected == "Renewed" ? End.AddYears(3) : End, lease.EndDate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissedReminder_RespectsRenewability(bool renewable)
    {
        await using var db = Context();
        var lease = Active();
        lease.AllowsRenewal = renewable;
        db.Add(lease);
        await db.SaveChangesAsync();
        await Job(db).ProcessAsync(End);
        Assert.Equal(renewable ? LeaseStatus.Active : LeaseStatus.Expired, lease.Status);
        Assert.Equal(renewable ? End.AddYears(3) : End, lease.EndDate);
    }

    [Theory]
    [InlineData("prior", 30, true)]
    [InlineData("prior", 29, false)]
    [InlineData("click", 30, false)]
    [InlineData("subsequent", 30, false)]
    [InlineData("open", 60, true)]
    [InlineData("open", 59, false)]
    [InlineData("tooEarly", 60, false)]
    public async Task Exit_ShorterNoticeDependsOnCircumstancesAtService(string scenario, int days, bool valid)
    {
        await using var db = Context();
        var lease = Active();
        var end = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        var served = end.AddDays(-days);
        if (scenario is "open" or "tooEarly")
        {
            lease.StartDate = served.AddMonths(-6).AddDays(scenario == "tooEarly" ? 1 : 0);
            lease.LeaseRegime = LeaseRegime.OpenEnded;
            lease.EndDate = Lease.OpenEndedSentinelEndDate;
            lease.AllowsRenewal = false;
        }
        else
        {
            var opposition = new LeaseRenewalNotification
            {
                Id = Guid.NewGuid(), LeaseId = lease.Id, TermEnd = End, DeadlineDate = End.AddDays(-120),
                LandlordNoticeDays = 120, TenantNoticeDays = 90, LandlordResponse = "Cancel"
            };
            db.Add(opposition);
            if (scenario != "click")
                Serve(db, lease, served.AddDays(scenario == "prior" ? -1 : 1), true, opposition);
        }
        var request = new LeaseTerminationRequest
        {
            LeaseId = lease.Id, RequestedById = lease.TenantId, RequestedAt = served.AddDays(-2),
            ProposedTerminationDate = end, TerminationType = "EarlyTermination"
        };
        db.AddRange(lease, request);
        Serve(db, lease, served, false, exit: request);
        await db.SaveChangesAsync();
        Assert.Equal(valid, await LeaseDecisionPolicy.EligibleExitAsync(db, lease, request));
    }

    [Theory]
    [InlineData(false, 120, false, true)]
    [InlineData(false, 119, false, false)]
    [InlineData(true, 120, false, true)]
    [InlineData(true, 119, false, false)]
    [InlineData(true, 120, true, false)]
    [InlineData(true, 119, true, false)]
    [InlineData(false, 120, true, false)]
    public async Task TenantExit_UsesServiceAndOnlyEndsAfterLastDay(bool open, int days, bool dispute, bool valid)
    {
        await using var db = Context();
        var lease = Active();
        if (open)
        {
            lease.LeaseRegime = LeaseRegime.OpenEnded;
            lease.EndDate = Lease.OpenEndedSentinelEndDate;
            lease.AllowsRenewal = false;
        }
        var end = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        var request = new LeaseTerminationRequest
        {
            LeaseId = lease.Id, RequestedById = lease.TenantId, RequestedAt = end.AddDays(-132),
            ProposedTerminationDate = end, TerminationType = "EarlyTermination", DisputedAt = dispute ? end.AddDays(-1) : null
        };
        db.AddRange(lease, request);
        if (dispute) db.Add(new LeaseDispute { DecisionId = request.Id, LeaseId = lease.Id, Kind = "EarlyTermination" });
        Serve(db, lease, end.AddDays(-days), false, exit: request);
        await db.SaveChangesAsync();
        await Job(db).ProcessAsync(end);
        Assert.Equal(LeaseStatus.Active, lease.Status);
        await Job(db).ProcessAsync(end.AddDays(1));
        await Job(db).ProcessAsync(end.AddDays(1));
        if (dispute)
        {
            var held = Assert.Single(await db.LeaseDisputes.ToListAsync());
            Assert.Equal(days >= 120 ? end.AddDays(1) : (DateTime?)null, held.HoldFrom);
        }
        Assert.Equal(valid ? "Completed" : "NeedsReview", request.Status);
        Assert.Equal(valid ? LeaseStatus.TerminatedEarly : LeaseStatus.Active, lease.Status);
        Assert.Equal(valid ? 2 : 0, await db.LegalCommunicationLogs.CountAsync(l => l.CommunicationType == "EarlyTerminationCompleted"));
    }
}
