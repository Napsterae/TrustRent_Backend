using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

/// <summary>
/// Art. 1076.º n.º 2 do CC (Lei 56/2023): a caução não pode exceder 2 rendas mensais.
/// Quando um aumento de renda é aplicado e a caução existente fica acima do limite,
/// o senhorio é avisado (o contrato não é quebrado).
/// </summary>
public class RentIncreaseDepositCapTests
{
    private readonly Mock<INotificationService> _notificationMock = new();
    private static readonly DateTime Today = new(2026, 7, 14, 0, 0, 0, DateTimeKind.Utc);

    private RentIncreaseProcessor Processor(LeasingDbContext db, IConfiguration? config = null)
        => new(db, new IneCoefficientService(config), _notificationMock.Object, Mock.Of<ILogger<RentIncreaseProcessor>>());

    private static LeasingDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new LeasingDbContext(options);
    }

    private static Lease CreateActiveLease(decimal monthlyRent, decimal? deposit)
        => new()
        {
            Id = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Active,
            MonthlyRent = monthlyRent,
            Deposit = deposit,
            DurationMonths = 12,
            StartDate = Today.AddYears(-2),
            EndDate = Today.AddYears(1),
            AllowsRenewal = false,
            IsRegisteredWithTaxAuthority = true,
            ContractType = "Informal"
        };

    private static RentIncreaseRequest Schedule(LeasingDbContext db, Lease lease, DateTime? billingDay = null)
    {
        var due = billingDay ?? Today;
        db.Leases.Add(lease);
        var request = new RentIncreaseRequest
        {
            LeaseId = lease.Id, RequestedById = lease.LandlordId, CurrentRent = 500m, ProposedRent = 511.20m,
            IncreasePercentage = 2.24m, CoefficientApplied = 1.0224m, CoefficientYear = due.Year,
            EffectiveDate = due, ContestationDeadline = due.AddDays(-1), RequestedAt = due.AddDays(-42),
            AgreementDeclaration = RentIncreasePolicy.Agreement, Status = "Scheduled"
        };
        var body = RentIncreasePolicy.Notice(request);
        var log = new LegalCommunicationLog
        {
            LeaseId = lease.Id, RentIncreaseRequestId = request.Id, SenderId = lease.LandlordId, RecipientId = lease.TenantId,
            CommunicationType = "RentIncreaseNotice", SentAt = request.RequestedAt, Content = body, ContentHash = NoticeDeliveryRules.Hash(body)
        };
        var delivery = new NoticeDelivery
        {
            CommunicationId = log.Id, ActorId = lease.LandlordId, RecipientId = lease.TenantId, Revision = 1,
            Method = "RegisteredPost", Reference = "AR-123", DeliveredContent = body, ContentHash = log.ContentHash,
            Declaration = NoticeDeliveryRules.Statement, ServedOn = DateOnly.FromDateTime(due.AddDays(-36)), RecordedAt = due.AddDays(-31)
        };
        request.DeliveryId = delivery.Id;
        db.LegalCommunicationLogs.Add(log);
        db.NoticeDeliveries.Add(delivery);
        db.RentIncreaseRequests.Add(request);
        return request;
    }

    [Fact]
    public async Task ProcessRentIncreases_AppliesDueIncrease()
    {
        using var db = CreateContext();
        var lease = CreateActiveLease(500m, 1000m);
        Schedule(db, lease);
        await db.SaveChangesAsync();

        await Processor(db).ApplyDueAsync(Today);

        var updated = await db.Leases.FindAsync(lease.Id);
        Assert.Equal(511.20m, updated!.MonthlyRent);

        var request = await db.RentIncreaseRequests.FindAsync(
            db.RentIncreaseRequests.First(r => r.LeaseId == lease.Id).Id);
        Assert.Equal("Effective", request!.Status);
        Assert.True(request.Applied);
        await Processor(db).ApplyDueAsync(Today);
        Assert.Equal(2, db.LegalCommunicationLogs.Count(l => l.CommunicationType == "RentIncreaseApplied"));
        _notificationMock.Verify(n => n.SendNotificationAsync(It.IsAny<Guid>(), "RentIncreaseApplied",
            It.IsAny<string>(), lease.Id), Times.Exactly(2));
    }

    [Fact]
    public async Task ProcessRentIncreases_DepositAboveCapAfterIncrease_SendsWarningToLandlord()
    {
        using var db = CreateContext();
        // Caução 1250€ = 2.5× a renda original; após o aumento (511,20€) o limite é 1022,40€.
        var lease = CreateActiveLease(500m, 1250m);
        Schedule(db, lease);
        await db.SaveChangesAsync();

        await Processor(db).ApplyDueAsync(Today);

        var updated = await db.Leases.FindAsync(lease.Id);
        Assert.Equal(511.20m, updated!.MonthlyRent);

        _notificationMock.Verify(n => n.SendNotificationAsync(
            lease.LandlordId,
            "DepositCapWarning",
            It.Is<string>(m => m.Contains("1076") && m.Contains("caução")),
            lease.Id), Times.Once);
    }

    [Fact]
    public async Task ProcessRentIncreases_DepositWithinCapAfterIncrease_DoesNotSendWarning()
    {
        using var db = CreateContext();
        // Caução 1000€ ≤ 2 × 511,20€ = 1022,40€ — conforme, sem aviso.
        var lease = CreateActiveLease(500m, 1000m);
        Schedule(db, lease);
        await db.SaveChangesAsync();

        await Processor(db).ApplyDueAsync(Today);

        var updated = await db.Leases.FindAsync(lease.Id);
        Assert.Equal(511.20m, updated!.MonthlyRent);

        _notificationMock.Verify(n => n.SendNotificationAsync(
            It.IsAny<Guid>(),
            "DepositCapWarning",
            It.IsAny<string>(),
            It.IsAny<Guid?>()), Times.Never);
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("AwaitingDelivery")]
    [InlineData("Contested")]
    [InlineData("MissingLink")]
    [InlineData("ChangedRent")]
    [InlineData("ChangedCoefficient")]
    [InlineData("MissedDay")]
    [InlineData("TooEarly")]
    [InlineData("WrongAgreement")]
    [InlineData("MultipleTenants")]
    [InlineData("AlreadyBilled")]
    public async Task UnqualifiedRequest_NeverChangesBilling(string scenario)
    {
        await using var db = CreateContext();
        var lease = CreateActiveLease(500m, 1000m);
        var request = Schedule(db, lease);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Leasing:IneCoefficients:2026"] = scenario == "ChangedCoefficient" ? "1.0300" : "1.0224"
        }).Build();
        switch (scenario)
        {
            case "MissingLink": request.DeliveryId = null; break;
            case "ChangedRent": request.CurrentRent = 490; break;
            case "TooEarly": lease.StartDate = Today.AddMonths(-11); break;
            case "WrongAgreement": request.AgreementDeclaration = null; break;
            case "MultipleTenants": lease.CoTenantId = Guid.NewGuid(); break;
            case "AlreadyBilled":
                db.Payments.Add(new Payment { LeaseId = lease.Id, Type = PaymentType.MonthlyRent,
                    CreatedAt = Today, StripePaymentIntentId = "test", IdempotencyKey = "test" });
                break;
            case "Pending" or "AwaitingDelivery" or "Contested": request.Status = scenario; break;
        }
        await db.SaveChangesAsync();
        await Processor(db, config).ApplyDueAsync(scenario == "MissedDay" ? Today.AddDays(1) : Today);
        Assert.Equal(500m, lease.MonthlyRent);
        Assert.False(request.Applied);
        Assert.DoesNotContain(db.LegalCommunicationLogs, log => log.CommunicationType == "RentIncreaseApplied");
        Assert.Empty(_notificationMock.Invocations);
    }

    [Fact]
    public void AnnualBoundary_UsesEffectiveAnniversaryAndClampedBillingDay()
    {
        var lease = CreateActiveLease(500m, null);
        lease.StartDate = new DateTime(2024, 1, 31, 0, 0, 0, DateTimeKind.Utc);
        var anniversary = lease.StartDate.AddYears(1);
        var due = RentIncreasePolicy.DueAfter(lease, anniversary);
        Assert.Equal(new DateTime(2025, 3, 31), due);
        Assert.NotNull(RentIncreasePolicy.BlockReason(lease, lease.StartDate, anniversary.AddDays(-1), due));
        Assert.Null(RentIncreasePolicy.BlockReason(lease, lease.StartDate, anniversary, due));
        Assert.Throws<InvalidOperationException>(() => RentIncreasePolicy.Quote(new IneCoefficientService(),
            lease.StartDate, lease.StartDate.AddYears(2).AddDays(-1), true));
        Assert.Equal(1.0216m * 1.0224m, RentIncreasePolicy.Quote(new IneCoefficientService(),
            lease.StartDate, lease.StartDate.AddYears(2), true).Value);
    }

    [Theory]
    [InlineData(true, 511.20)]
    [InlineData(false, 500)]
    public async Task MonthlyCollection_BillsOnlyTheEligibleAmount(bool served, decimal expected)
    {
        await using var db = CreateContext();
        var due = RentIncreasePolicy.Day(DateTime.UtcNow);
        var lease = CreateActiveLease(500m, 1000m);
        lease.StartDate = due.AddYears(-4);
        lease.EndDate = due.AddYears(1);
        var request = Schedule(db, lease, due);
        if (!served)
        {
            request.Status = "AwaitingDelivery";
            request.DeliveryId = null;
            db.NoticeDeliveries.RemoveRange(db.NoticeDeliveries.Local.ToArray());
        }
        await db.SaveChangesAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Leasing:IneCoefficients:{due.Year}"] = "1.0224"
        }).Build();
        var stripe = new Mock<IStripePaymentService>();
        var job = new MonthlyRentCollectionJob(db, stripe.Object, Mock.Of<ILogger<MonthlyRentCollectionJob>>(),
            Processor(db, config), _notificationMock.Object);
        await job.ExecuteAsync();
        stripe.Verify(s => s.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, due, 0, expected), Times.Once);
        Assert.Equal(served, request.Applied);
    }

    [Fact]
    public void LateDelivery_DefersToNextDueDateAndCannotCarryAnOldCoefficientIntoJanuary()
    {
        var lease = CreateActiveLease(500m, null);
        var recorded = new DateTime(2026, 11, 14, 8, 0, 0, DateTimeKind.Utc);
        var delivery = new NoticeDelivery
        {
            RecordedAt = recorded, ServedOn = new DateOnly(2026, 11, 12), Method = "RegisteredPost",
            Reference = "AR", DeliveredContent = "text", ContentHash = "hash", Declaration = "statement"
        };
        Assert.Equal(new DateTime(2026, 12, 14), RentIncreasePolicy.DueAfter(lease, recorded.AddDays(-2)));
        Assert.Equal(new DateTime(2026, 12, 14), RentIncreasePolicy.Deadline(delivery));
        Assert.Equal(new DateTime(2027, 1, 14), RentIncreasePolicy.DueAfter(lease, delivery));
        using var db = CreateContext();
        var request = Schedule(db, lease);
        var log = db.LegalCommunicationLogs.Local.Single();
        var late = new NoticeDelivery
        {
            RecordedAt = recorded, ServedOn = delivery.ServedOn, Method = delivery.Method, Reference = "AR",
            DeliveredContent = log.Content, ContentHash = log.ContentHash!, Declaration = NoticeDeliveryRules.Statement,
            ActorId = lease.LandlordId, RecipientId = lease.TenantId, CommunicationId = log.Id
        };
        Assert.Contains("outro ano", RentIncreasePolicy.Check(lease, request, late, log, lease.StartDate, new IneCoefficientService()));
    }
}
