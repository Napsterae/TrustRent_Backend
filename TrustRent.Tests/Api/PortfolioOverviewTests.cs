using Microsoft.EntityFrameworkCore;
using TrustRent.Api.Services;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public class PortfolioOverviewTests
{
    [Fact]
    public async Task CountsOnlyCurrentApplicationsAwaitingTheOwnersReview()
    {
        await using var catalog = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var actor = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var home = new Property { Id = Guid.NewGuid(), LandlordId = actor, ListingCycleStartedAt = now.AddDays(-1) };
        var other = new Property { Id = Guid.NewGuid(), LandlordId = Guid.NewGuid() };
        catalog.Properties.AddRange(home, other);
        foreach (var status in Enum.GetValues<ApplicationStatus>())
            catalog.Applications.Add(new Application { PropertyId = home.Id, Status = status });
        catalog.Applications.AddRange(
            new Application { PropertyId = home.Id, CreatedAt = now.AddDays(-5) },
            new Application { PropertyId = home.Id, DataPurgedAt = now },
            new Application { PropertyId = other.Id });
        await catalog.SaveChangesAsync();
        var totals = await PortfolioOverview.ReviewCountsAsync(catalog, actor, [home.Id, other.Id], default);
        Assert.Equal(3, totals[home.Id]);
        Assert.Single(totals);
    }

    [Fact]
    public async Task CurrentLeasesRespectRoleAndNeverShowTheOpenEndedSentinel()
    {
        await using var db = new LeasingDbContext(new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var actor = Guid.NewGuid();
        var coTenant = Guid.NewGuid();
        var active = new Lease { PropertyId = Guid.NewGuid(), LandlordId = actor, CoTenantId = coTenant,
            Status = LeaseStatus.Active, LeaseRegime = LeaseRegime.OpenEnded, EndDate = Lease.OpenEndedSentinelEndDate };
        db.Leases.Add(active);
        foreach (var status in new[] { LeaseStatus.PendingCoTenantSignature, LeaseStatus.PendingGuarantorSignature,
            LeaseStatus.AwaitingServiceActivation, LeaseStatus.Cancelled, LeaseStatus.Expired, LeaseStatus.ManagementEnded,
            LeaseStatus.TerminatedEarly })
            db.Leases.Add(new Lease { PropertyId = Guid.NewGuid(), LandlordId = actor, Status = status });
        db.Leases.Add(new Lease { PropertyId = active.PropertyId, LandlordId = actor, Status = LeaseStatus.Pending });
        db.Leases.Add(new Lease { PropertyId = Guid.NewGuid(), LandlordId = Guid.NewGuid(), Status = LeaseStatus.Active });
        await db.SaveChangesAsync();
        var ids = await db.Leases.Select(l => l.PropertyId).ToArrayAsync();
        var rows = await PortfolioOverview.CurrentAsync(db, actor, ids, true, default);
        Assert.Equal(4, rows.Count);
        Assert.Equal(LeaseStatus.Active, rows[active.PropertyId].Status);
        Assert.True(rows[active.PropertyId].OpenEnded);
        Assert.Null(rows[active.PropertyId].EndDate);
        Assert.Empty(await PortfolioOverview.CurrentAsync(db, coTenant, ids, true, default));
        Assert.Single(await PortfolioOverview.CurrentAsync(db, coTenant, ids, false, default));
    }
}
