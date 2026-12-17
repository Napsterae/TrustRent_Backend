using Microsoft.EntityFrameworkCore;
using Moq;
using Hangfire;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Api.Services;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public class CatalogLeaseActivationServiceTests
{
    private LeasingDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new LeasingDbContext(options);
    }

    [Fact]
    public async Task Recovery_RequeuesOnlyInterruptedActivatedGenerationAndRepairsSignatureStatus()
    {
        using var leasing = CreateContext();
        using var catalog = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var jobs = new Mock<IBackgroundJobClient>();
        var access = new CatalogAccessService(catalog);
        var recovery = new ActivationRecoveryJob(leasing, catalog, access, jobs.Object);
        var lease = CreateAwaitingPaymentLease();
        lease.ContractType = "Official";
        lease.Status = LeaseStatus.GeneratingContract;
        lease.RequiresServiceActivation = true;
        lease.UpdatedAt = DateTime.UtcNow.AddMinutes(-10);
        var app = new TrustRent.Modules.Catalog.Models.Application
        {
            Id = lease.ApplicationId, TenantId = lease.TenantId, PropertyId = lease.PropertyId,
            Status = ApplicationStatus.LeaseStartDateConfirmed
        };
        catalog.Add(app);
        leasing.Add(lease);
        await catalog.SaveChangesAsync();
        await leasing.SaveChangesAsync();
        await recovery.ExecuteAsync();
        jobs.VerifyNoOtherCalls();
        lease.ServicePaidAt = lease.UpdatedAt;
        await leasing.SaveChangesAsync();
        await recovery.ExecuteAsync();
        Assert.Equal(ApplicationStatus.GeneratingContract, app.Status);
        lease.Status = LeaseStatus.PendingLandlordSignature;
        lease.ContractGeneratedAt = DateTime.UtcNow;
        await leasing.SaveChangesAsync();
        await recovery.ExecuteAsync();
        await recovery.ExecuteAsync();
        Assert.Equal(ApplicationStatus.ContractPendingSignature, app.Status);
        Assert.Equal(2, app.History.Count);
        jobs.Verify(j => j.Create(It.Is<Hangfire.Common.Job>(job => job.Type == typeof(IContractGenerationJob)),
            It.IsAny<Hangfire.States.IState>()), Times.Once);
    }

    private Lease CreateAwaitingPaymentLease() => new()
    {
        Id = Guid.NewGuid(),
        PropertyId = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        LandlordId = Guid.NewGuid(),
        ApplicationId = Guid.NewGuid(),
        MonthlyRent = 800m,
        DurationMonths = 12,
        StartDate = DateTime.UtcNow.AddDays(30),
        EndDate = DateTime.UtcNow.AddDays(30).AddMonths(12),
        Status = LeaseStatus.AwaitingPayment
    };

    [Fact]
    public async Task ActivateLeaseAfterPaymentAsync_AwaitingPayment_ActivatesLease()
    {
        using var context = CreateContext();
        var lease = CreateAwaitingPaymentLease();
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        var catalogAccessMock = new Mock<ICatalogAccessService>();
        catalogAccessMock.Setup(c => c.GetApplicationContextAsync(lease.ApplicationId)).ReturnsAsync(new ApplicationContext
        {
            Status = (int)ApplicationStatus.AwaitingPayment, PropertyId = lease.PropertyId,
            TenantId = lease.TenantId, LandlordId = lease.LandlordId
        });
        var notificationMock = new Mock<INotificationService>();

        var sut = new CatalogLeaseActivationService(context, catalogAccessMock.Object, notificationMock.Object);
        await sut.ActivateLeaseAfterPaymentAsync(lease.Id);

        var updated = await context.Leases.Include(l => l.History).FirstAsync(l => l.Id == lease.Id);
        Assert.Equal(LeaseStatus.Active, updated.Status);
        Assert.Null(updated.ContractSignedAt);
        Assert.Single(updated.History);
    }

    [Fact]
    public async Task ActivateLeaseAfterPaymentAsync_UpdatesCatalogAndNotifies()
    {
        using var context = CreateContext();
        var lease = CreateAwaitingPaymentLease();
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        var catalogAccessMock = new Mock<ICatalogAccessService>();
        catalogAccessMock.Setup(c => c.GetApplicationContextAsync(lease.ApplicationId)).ReturnsAsync(new ApplicationContext
        {
            Status = (int)ApplicationStatus.AwaitingPayment, PropertyId = lease.PropertyId,
            TenantId = lease.TenantId, LandlordId = lease.LandlordId
        });
        var notificationMock = new Mock<INotificationService>();

        var sut = new CatalogLeaseActivationService(context, catalogAccessMock.Object, notificationMock.Object);
        await sut.ActivateLeaseAfterPaymentAsync(lease.Id);

        catalogAccessMock.Verify(c => c.UpdateApplicationStatusAsync(
            lease.ApplicationId, (int)ApplicationStatus.LeaseActive, It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        catalogAccessMock.Verify(c => c.SetPropertyTenantAsync(lease.PropertyId, lease.TenantId), Times.Once);
        catalogAccessMock.Verify(c => c.RejectOtherApplicationsAsync(lease.PropertyId, lease.ApplicationId, notificationMock.Object), Times.Once);
        notificationMock.Verify(n => n.SendNotificationAsync(lease.TenantId, It.IsAny<string>(), It.IsAny<string>(), lease.Id), Times.Once);
        notificationMock.Verify(n => n.SendNotificationAsync(lease.LandlordId, It.IsAny<string>(), It.IsAny<string>(), lease.Id), Times.Once);
    }

    [Fact]
    public async Task ActivateLeaseAfterPaymentAsync_NotAwaitingPayment_DoesNotActivate()
    {
        using var context = CreateContext();
        var lease = CreateAwaitingPaymentLease();
        lease.Status = LeaseStatus.Active; // Already active
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        var catalogAccessMock = new Mock<ICatalogAccessService>();
        var notificationMock = new Mock<INotificationService>();

        var sut = new CatalogLeaseActivationService(context, catalogAccessMock.Object, notificationMock.Object);
        await sut.ActivateLeaseAfterPaymentAsync(lease.Id);

        catalogAccessMock.Verify(c => c.UpdateApplicationStatusAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ActivateLeaseAfterPaymentAsync_NonExistentLease_ThrowsException()
    {
        using var context = CreateContext();
        var catalogAccessMock = new Mock<ICatalogAccessService>();
        var notificationMock = new Mock<INotificationService>();

        var sut = new CatalogLeaseActivationService(context, catalogAccessMock.Object, notificationMock.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.ActivateLeaseAfterPaymentAsync(Guid.NewGuid()));
    }
}
