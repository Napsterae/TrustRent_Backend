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

public class DailyMaintenanceJobNoticeMatrixTests
{
    private readonly Mock<INotificationService> _notificationMock = new();
    private readonly Mock<IReviewService> _reviewMock = new();
    private readonly Mock<IStripePaymentService> _paymentMock = new();
    private readonly Mock<IMonthlyRentCollectionJob> _rentJobMock = new();

    public DailyMaintenanceJobNoticeMatrixTests()
    {
        _reviewMock.Setup(r => r.ProcessExpiredReviewsAsync()).Returns(Task.CompletedTask);
    }

    private DailyMaintenanceJob CreateJob(LeasingDbContext db)
        => new(
            db,
            _reviewMock.Object,
            _notificationMock.Object,
            _paymentMock.Object,
            _rentJobMock.Object,
            Mock.Of<ILogger<DailyMaintenanceJob>>(),
            new ConfigurationBuilder().Build());

    private static LeasingDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new LeasingDbContext(options);
    }

    // --- E1: Matriz de prazos legais de oposição à renovação ---

    [Theory]
    [InlineData(3, 31)]    // < 6 meses: ceil(3 * 30.44 / 3) = 31
    [InlineData(5, 51)]    // < 6 meses: ceil(5 * 30.44 / 3) = 51
    [InlineData(6, 60)]    // 6 meses a 1 ano: 60 dias
    [InlineData(11, 60)]   // 6 meses a 1 ano: 60 dias
    [InlineData(12, 120)]  // 1 a 6 anos: 120 dias
    [InlineData(36, 120)]  // 1 a 6 anos: 120 dias
    [InlineData(71, 120)]  // 1 a 6 anos: 120 dias
    [InlineData(72, 240)]  // >= 6 anos: 240 dias (Art. 1097.º n.º 1 a) CC)
    [InlineData(120, 240)] // >= 6 anos: 240 dias
    public void GetLandlordNoticeDays_ReturnsStatutoryTier(int durationMonths, int expectedDays)
    {
        Assert.Equal(expectedDays, DailyMaintenanceJob.GetLandlordNoticeDays(durationMonths));
    }

    [Theory]
    [InlineData(3, 31)]    // < 6 meses: 1/3 da duração
    [InlineData(6, 60)]    // 6 meses a 1 ano: 60 dias
    [InlineData(11, 60)]   // 6 meses a 1 ano: 60 dias
    [InlineData(12, 90)]   // 1 a 6 anos: 90 dias (Art. 1098.º n.º 1 b) CC)
    [InlineData(36, 90)]   // 1 a 6 anos: 90 dias
    [InlineData(71, 90)]   // 1 a 6 anos: 90 dias
    [InlineData(72, 120)]  // >= 6 anos: 120 dias (Art. 1098.º n.º 1 a) CC)
    [InlineData(120, 120)] // >= 6 anos: 120 dias
    public void GetTenantNoticeDays_ReturnsStatutoryTier(int durationMonths, int expectedDays)
    {
        Assert.Equal(expectedDays, DailyMaintenanceJob.GetTenantNoticeDays(durationMonths));
    }

    [Theory]
    [InlineData(3, 31)]
    [InlineData(6, 60)]
    [InlineData(12, 120)]
    [InlineData(72, 240)]
    public void GetLegalNotificationDays_ReturnsMaxOfBothParties(int durationMonths, int expectedDays)
    {
        Assert.Equal(expectedDays, DailyMaintenanceJob.GetLegalNotificationDays(durationMonths));
    }

    [Fact]
    public async Task ProcessLeaseRenewalNotifications_SixYearLease_Stores240LandlordAnd120TenantNoticeDays()
    {
        using var db = CreateContext();
        var now = DateTime.UtcNow;
        var lease = new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Active,
            MonthlyRent = 1000m,
            DurationMonths = 72,
            AllowsRenewal = true,
            IsRegisteredWithTaxAuthority = true,
            StartDate = now.AddYears(-6).AddDays(245),
            EndDate = now.AddDays(245), // dentro da janela de 240 + 14 dias
            ContractType = "Official",
            LeaseRegime = LeaseRegime.PermanentHousing
        };
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        await CreateJob(db).ExecuteAsync();

        var notification = await db.LeaseRenewalNotifications.SingleAsync(n => n.LeaseId == lease.Id);
        Assert.Equal(240, notification.LandlordNoticeDays);
        Assert.Equal(120, notification.TenantNoticeDays);
        Assert.Equal(lease.EndDate.AddDays(-240).Date, notification.DeadlineDate.Date);
    }

    [Fact]
    public async Task ProcessLeaseRenewalNotifications_TwoYearLease_Stores120LandlordAnd90TenantNoticeDays()
    {
        using var db = CreateContext();
        var now = DateTime.UtcNow;
        var lease = new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Active,
            MonthlyRent = 800m,
            DurationMonths = 24,
            AllowsRenewal = true,
            IsRegisteredWithTaxAuthority = true,
            StartDate = now.AddYears(-2).AddDays(125),
            EndDate = now.AddDays(125), // dentro da janela de 120 + 14 dias
            ContractType = "Official",
            LeaseRegime = LeaseRegime.PermanentHousing
        };
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        await CreateJob(db).ExecuteAsync();

        var notification = await db.LeaseRenewalNotifications.SingleAsync(n => n.LeaseId == lease.Id);
        Assert.Equal(120, notification.LandlordNoticeDays);
        Assert.Equal(90, notification.TenantNoticeDays);
    }

    [Fact]
    public async Task ProcessLeaseRenewalNotifications_ExistingOpenNotification_PreservesCachedValues()
    {
        using var db = CreateContext();
        var now = DateTime.UtcNow;
        var lease = new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Active,
            MonthlyRent = 800m,
            DurationMonths = 24,
            AllowsRenewal = true,
            IsRegisteredWithTaxAuthority = true,
            StartDate = now.AddYears(-2).AddDays(125),
            EndDate = now.AddDays(125),
            ContractType = "Official",
            LeaseRegime = LeaseRegime.PermanentHousing
        };
        var existingDeadline = now.AddDays(65);
        db.Leases.Add(lease);
        db.LeaseRenewalNotifications.Add(new LeaseRenewalNotification
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            DeadlineDate = existingDeadline,
            LandlordNoticeDays = 60,
            TenantNoticeDays = 120,
            Processed = false
        });
        await db.SaveChangesAsync();

        await CreateJob(db).ExecuteAsync();

        var notification = await db.LeaseRenewalNotifications.SingleAsync(n => n.LeaseId == lease.Id);
        Assert.Equal(60, notification.LandlordNoticeDays);
        Assert.Equal(120, notification.TenantNoticeDays);
        Assert.Equal(existingDeadline, notification.DeadlineDate);
    }

    [Fact]
    public async Task AutoRenewal_WaitsForTenantAndPreservesOriginalBillingStart()
    {
        using var db = CreateContext();
        var end = DateTime.UtcNow.Date.AddDays(110);
        var lease = new Lease
        {
            Id = Guid.NewGuid(), PropertyId = Guid.NewGuid(), TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(), ApplicationId = Guid.NewGuid(), Status = LeaseStatus.Active,
            MonthlyRent = 1000m, DurationMonths = 12, AllowsRenewal = true, IsRegisteredWithTaxAuthority = true,
            StartDate = end.AddYears(-1), EndDate = end, LeaseRegime = LeaseRegime.PermanentHousing
        };
        var notice = new LeaseRenewalNotification
        {
            LeaseId = lease.Id, DeadlineDate = end.AddDays(-120), LandlordNoticeDays = 120, TenantNoticeDays = 90
        };
        db.AddRange(lease, notice);
        await db.SaveChangesAsync();
        await CreateJob(db).ExecuteAsync();
        Assert.False(notice.Processed);
        Assert.Equal(end, lease.EndDate);

        notice.TenantResponse = "Renew";
        await db.SaveChangesAsync();
        await CreateJob(db).ExecuteAsync();
        Assert.False(notice.Processed);
        var boundaries = new TrustRent.Modules.Leasing.Services.LeaseBoundaryProcessor(db,
            Mock.Of<INotificationService>(), Mock.Of<ILogger<DailyMaintenanceJob>>());
        await boundaries.ProcessAsync(end);
        Assert.True(notice.Processed);
        Assert.Equal(end.AddYears(-1), lease.StartDate);
        Assert.Equal(end.AddYears(3), lease.EndDate);
        Assert.Equal(end, lease.RenewalDate);
    }
}
