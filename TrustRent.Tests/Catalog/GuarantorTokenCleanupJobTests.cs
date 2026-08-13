using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Jobs;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Catalog;

/// <summary>
/// GuarantorTokenCleanupJob revokes guest tokens for accepted/expired rows. It must
/// never write the empty string to GuestAccessToken (NOT NULL under the UNIQUE index
/// IX_Guarantors_GuestAccessToken) and must never re-touch already-rejected rows.
/// </summary>
public class GuarantorTokenCleanupJobTests
{
    private (GuarantorTokenCleanupJob Job, CatalogDbContext Db) Setup()
    {
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var db = new CatalogDbContext(options);
        var logger = Mock.Of<ILogger<GuarantorTokenCleanupJob>>();
        return (new GuarantorTokenCleanupJob(db, logger), db);
    }

    private async Task<(Guid AcceptedId, Guid ExpiredId)> SeedRevocableRowsAsync(CatalogDbContext db)
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var prop = new Property
        {
            Id = Guid.NewGuid(), LandlordId = landlordId, Title = "Test", Description = "d",
            Price = 800m, PropertyType = "Apartment", Typology = "T2", Area = 80m, Rooms = 2, Bathrooms = 1,
            Floor = "1", District = "Lx", Municipality = "Lx", Parish = "P", DoorNumber = "1", Street = "R",
            PostalCode = "1000-001", IsPublic = true, HasOfficialContract = true, AcceptsGuarantor = true
        };
        db.Properties.Add(prop);
        var app = new Application
        {
            Id = Guid.NewGuid(), PropertyId = prop.Id, TenantId = tenantId,
            Message = "m", DurationMonths = 12, Status = ApplicationStatus.Pending, CreatedAt = DateTime.UtcNow
        };
        db.Applications.Add(app);

        var accepted = new Guarantor
        {
            Id = Guid.NewGuid(), ApplicationId = app.Id, InvitedByUserId = tenantId,
            GuestEmail = "accepted@t.pt", GuestAccessToken = "hash-accepted-token",
            InviteStatus = GuarantorInviteStatus.Accepted, CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        var expired = new Guarantor
        {
            Id = Guid.NewGuid(), ApplicationId = app.Id, InvitedByUserId = tenantId,
            GuestEmail = "expired@t.pt", GuestAccessToken = "hash-expired-token",
            InviteStatus = GuarantorInviteStatus.Pending, CreatedAt = DateTime.UtcNow.AddDays(-10), ExpiresAt = DateTime.UtcNow.AddDays(-3)
        };
        db.Guarantors.AddRange(accepted, expired);
        await db.SaveChangesAsync();
        return (accepted.Id, expired.Id);
    }

    private static async Task<Guid> SeedRejectedRowAsync(CatalogDbContext db)
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var prop = new Property
        {
            Id = Guid.NewGuid(), LandlordId = landlordId, Title = "Test", Description = "d",
            Price = 800m, PropertyType = "Apartment", Typology = "T2", Area = 80m, Rooms = 2, Bathrooms = 1,
            Floor = "1", District = "Lx", Municipality = "Lx", Parish = "P", DoorNumber = "1", Street = "R",
            PostalCode = "1000-001", IsPublic = true, HasOfficialContract = true, AcceptsGuarantor = true
        };
        db.Properties.Add(prop);
        var app = new Application
        {
            Id = Guid.NewGuid(), PropertyId = prop.Id, TenantId = tenantId,
            Message = "m", DurationMonths = 12, Status = ApplicationStatus.InterestConfirmed, CreatedAt = DateTime.UtcNow
        };
        db.Applications.Add(app);
        var rejected = new Guarantor
        {
            Id = Guid.NewGuid(), ApplicationId = app.Id, InvitedByUserId = tenantId,
            GuestEmail = "rejected@t.pt", GuestAccessToken = new string('a', 64), // revocation sentinel
            InviteStatus = GuarantorInviteStatus.Rejected, CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(-30)
        };
        db.Guarantors.Add(rejected);
        await db.SaveChangesAsync();
        return rejected.Id;
    }

    [Fact]
    public async Task RunCleanupAsync_RevokesTokensWithDistinctSentinels()
    {
        var (job, db) = Setup();
        var (first, second) = await SeedRevocableRowsAsync(db);

        await job.RunCleanupAsync();

        var a = await db.Guarantors.FirstAsync(g => g.Id == first);
        var b = await db.Guarantors.FirstAsync(g => g.Id == second);
        Assert.Matches("^[0-9a-f]{64}$", a.GuestAccessToken);
        Assert.Matches("^[0-9a-f]{64}$", b.GuestAccessToken);
        // Unique-index guard: an empty-string write would have made these equal.
        Assert.NotEqual(a.GuestAccessToken, b.GuestAccessToken);
    }

    [Fact]
    public async Task RunCleanupAsync_SkipsRejectedRows()
    {
        var (job, db) = Setup();
        var rejectedId = await SeedRejectedRowAsync(db);
        var before = (await db.Guarantors.FirstAsync(g => g.Id == rejectedId)).GuestAccessToken;

        await job.RunCleanupAsync();

        var after = await db.Guarantors.FirstAsync(g => g.Id == rejectedId);
        Assert.Equal(before, after.GuestAccessToken);
        Assert.Equal(GuarantorInviteStatus.Rejected, after.InviteStatus);
    }

    [Fact]
    public async Task RunCleanupAsync_IsIdempotent()
    {
        var (job, db) = Setup();
        var (first, _) = await SeedRevocableRowsAsync(db);

        await job.RunCleanupAsync();
        var tokenAfterFirstRun = (await db.Guarantors.FirstAsync(g => g.Id == first)).GuestAccessToken;

        await job.RunCleanupAsync();
        var tokenAfterSecondRun = (await db.Guarantors.FirstAsync(g => g.Id == first)).GuestAccessToken;

        // The sentinel is deterministic per row, so a re-run is a no-op.
        Assert.Equal(tokenAfterFirstRun, tokenAfterSecondRun);
    }
}
