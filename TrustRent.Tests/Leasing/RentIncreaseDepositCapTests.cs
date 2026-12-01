using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Jobs;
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
    private readonly Mock<IReviewService> _reviewMock = new();
    private readonly Mock<IStripePaymentService> _paymentMock = new();
    private readonly Mock<IMonthlyRentCollectionJob> _rentJobMock = new();

    public RentIncreaseDepositCapTests()
    {
        _reviewMock.Setup(r => r.ProcessExpiredReviewsAsync()).Returns(Task.CompletedTask);
    }

    private DailyMaintenanceJob CreateJob(LeasingDbContext db)
        => new(db, _reviewMock.Object, _notificationMock.Object, _paymentMock.Object,
            _rentJobMock.Object, Mock.Of<ILogger<DailyMaintenanceJob>>(),
            new ConfigurationBuilder().Build());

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
            StartDate = DateTime.UtcNow.AddMonths(-2),
            EndDate = DateTime.UtcNow.AddYears(1),
            AllowsRenewal = false,
            IsRegisteredWithTaxAuthority = true,
            ContractType = "Informal"
        };

    private static RentIncreaseRequest CreateDueIncrease(Guid leaseId, Guid landlordId, decimal currentRent, decimal proposedRent)
        => new()
        {
            LeaseId = leaseId,
            RequestedById = landlordId,
            CurrentRent = currentRent,
            ProposedRent = proposedRent,
            IncreasePercentage = 2.24m,
            CoefficientApplied = 1.0224m,
            CoefficientYear = 2026,
            EffectiveDate = DateTime.UtcNow.AddDays(-1),
            ContestationDeadline = DateTime.UtcNow.AddDays(-1),
            Status = "Pending"
        };

    [Fact]
    public async Task ProcessRentIncreases_AppliesDueIncrease()
    {
        using var db = CreateContext();
        var lease = CreateActiveLease(500m, 1000m);
        db.Leases.Add(lease);
        db.RentIncreaseRequests.Add(CreateDueIncrease(lease.Id, lease.LandlordId, 500m, 511.20m));
        await db.SaveChangesAsync();

        await CreateJob(db).ExecuteAsync();

        var updated = await db.Leases.FindAsync(lease.Id);
        Assert.Equal(511.20m, updated!.MonthlyRent);

        var request = await db.RentIncreaseRequests.FindAsync(
            db.RentIncreaseRequests.First(r => r.LeaseId == lease.Id).Id);
        Assert.Equal("Effective", request!.Status);
        Assert.True(request.Applied);
    }

    [Fact]
    public async Task ProcessRentIncreases_DepositAboveCapAfterIncrease_SendsWarningToLandlord()
    {
        using var db = CreateContext();
        // Caução 1250€ = 2.5× a renda original; após o aumento (511,20€) o limite é 1022,40€.
        var lease = CreateActiveLease(500m, 1250m);
        db.Leases.Add(lease);
        db.RentIncreaseRequests.Add(CreateDueIncrease(lease.Id, lease.LandlordId, 500m, 511.20m));
        await db.SaveChangesAsync();

        await CreateJob(db).ExecuteAsync();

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
        db.Leases.Add(lease);
        db.RentIncreaseRequests.Add(CreateDueIncrease(lease.Id, lease.LandlordId, 500m, 511.20m));
        await db.SaveChangesAsync();

        await CreateJob(db).ExecuteAsync();

        var updated = await db.Leases.FindAsync(lease.Id);
        Assert.Equal(511.20m, updated!.MonthlyRent);

        _notificationMock.Verify(n => n.SendNotificationAsync(
            It.IsAny<Guid>(),
            "DepositCapWarning",
            It.IsAny<string>(),
            It.IsAny<Guid?>()), Times.Never);
    }
}
