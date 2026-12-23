using Microsoft.EntityFrameworkCore;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public sealed partial class DiscoveryTests : IDisposable
{
    private static DbContextOptions<T> Options<T>() where T : DbContext =>
        new DbContextOptionsBuilder<T>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private readonly CatalogDbContext db = new(Options<CatalogDbContext>());
    private readonly IdentityDbContext users = new(Options<IdentityDbContext>());
    private readonly AdminDbContext admin = new(Options<AdminDbContext>());
    private readonly DiscoveryPolicy policy = new();
    private readonly Property property = new()
    {
        Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), Title = "Private when withdrawn", Price = 900,
        IsPublic = true, IsUnderMaintenance = false, RentDeclarationId = Guid.NewGuid(), LeaseRegime = LeaseRegime.PermanentHousing,
        EnergyClass = "A", EnergyCertificateNumber = "123", EnergyCertificateExpiryDate = DateTime.UtcNow.AddDays(100),
        Municipality = "Porto", Typology = "T2", PropertyType = "Apartamento"
    };
    private readonly ListingDiscovery service;
    private readonly ListingDiscovery.Member member = new(Guid.NewGuid(), "test@example.test", "123", false, true);

    public DiscoveryTests()
    {
        service = new(db, users, admin);
        db.Properties.Add(property);
        db.SaveChanges();
        users.Users.Add(new User { Id = member.Id, Email = member.Email, EmailNotificationsEnabled = true });
        users.SaveChanges();
    }

    [Fact]
    public async Task PriceHistoryOmitsPrivateChangesAndResetsForNewListings()
    {
        property.Price = 920;
        await db.SaveChangesAsync();
        Assert.Equal(920m, Assert.Single(property.PublicPrices()).Price);
        property.IsPublic = false;
        property.Price = 700;
        await db.SaveChangesAsync();
        Assert.Empty(property.PublicPrices());
        property.IsPublic = true;
        property.Price = 890;
        await db.SaveChangesAsync();
        Assert.Equal(new decimal[] { 920, 890 }, property.PublicPrices().Select(p => p.Price));
        property.PublishedInCycleAt = null;
        property.Price = 950;
        await db.SaveChangesAsync();
        Assert.Equal(950m, Assert.Single(property.PublicPrices()).Price);
    }

    [Fact]
    public async Task IsolatedIdempotentAndUnavailable()
    {
        Assert.True(await service.SaveAsync(member, property.Id, policy, default));
        Assert.True(await service.SaveAsync(member, property.Id, policy, default));
        Assert.Single(db.SavedHomes);
        var other = Guid.NewGuid();
        await service.RemoveAsync(other, property.Id, default);
        Assert.Empty(await service.BookmarksAsync(other, policy, default));
        Assert.Equal(property.Title, Assert.Single(await service.BookmarksAsync(member.Id, policy, default)).Home!.Title);
        property.IsBlocked = true;
        await db.SaveChangesAsync();
        Assert.Null(Assert.Single(await service.BookmarksAsync(member.Id, policy, default)).Home);
        Assert.False(await service.SaveAsync(member, property.Id, policy, default));
        await service.SweepAsync(default);
        var row = Assert.Single(db.SavedHomes);
        Assert.NotNull(row.UnavailableSince);
        row.UnavailableSince = DateTime.UtcNow.AddDays(-31);
        await db.SaveChangesAsync();
        await service.SweepAsync(default);
        Assert.Empty(db.SavedHomes);
    }

    [Fact]
    public async Task OwnersRestrictionsAndSwitches()
    {
        Assert.False(await service.SaveAsync(member with { Id = property.LandlordId }, property.Id, policy, default));
        Assert.False(await service.SaveAsync(member with { Restricted = true }, property.Id, policy, default));
        Assert.False(await service.SaveAsync(member, property.Id, policy with { Favourites = false }, default));
        db.OwnerMandates.Add(new OwnerMandate { PropertyId = property.Id, Revision = property.AuthorityRevision,
            Nif = member.Nif!, Email = "other@example.test" });
        await db.SaveChangesAsync();
        Assert.False(await service.SaveAsync(member, property.Id, policy, default));
        Assert.False(Assert.Single(await service.CardsAsync(member, [property.Id], policy, default)).CanSave);
    }

    [Fact]
    public async Task NewCycleRequiresANewSave()
    {
        await service.SaveAsync(member, property.Id, policy, default);
        db.SavedHomes.Single().SavedAt = DateTime.UtcNow.AddDays(-1);
        property.ListingCycleStartedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Assert.False(Assert.Single(await service.CardsAsync(member, [property.Id], policy, default)).Saved);
        Assert.Null(Assert.Single(await service.BookmarksAsync(member.Id, policy, default)).Home);
        await service.SaveAsync(member, property.Id, policy, default);
        Assert.True(Assert.Single(await service.CardsAsync(member, [property.Id], policy, default)).Saved);
        await db.ClearDiscoveryAsync(member.Id, default);
        Assert.Empty(db.SavedHomes);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(4, null)]
    [InlineData(5, "5+")]
    [InlineData(9, "5+")]
    [InlineData(10, "10")]
    public async Task OnlyPublicBandsAndNoViewerDataAreShared(int saves, string? expected)
    {
        for (var i = 0; i < saves; i++)
            db.SavedHomes.Add(new() { UserId = Guid.NewGuid(), PropertyId = property.Id, SavedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var card = Assert.Single(await service.CardsAsync(null, [property.Id], policy, default));
        Assert.Equal(expected, card.Count);
        Assert.False(card.Saved);
        Assert.Null(ListingDiscovery.CountLabel(policy with { PublicCounts = false }, saves));
        Assert.False((policy with { PublicMinimum = 1 }).Valid());
        property.ModerationStatus = "rejected";
        await db.SaveChangesAsync();
        Assert.Empty(await service.CardsAsync(null, [property.Id], policy, default));
    }

    [Fact]
    public async Task StatisticsArePrivateScopedConsentedAndDeduplicated()
    {
        await service.VisitAsync(member, property.Id, policy, default);
        Assert.Empty(db.ListingVisits);
        await service.ConsentAsync(member.Id, true, default);
        await service.VisitAsync(member, property.Id, policy, default);
        await service.VisitAsync(member, property.Id, policy, default);
        await service.SaveAsync(member, property.Id, policy, default);
        Assert.Single(db.ListingVisits);
        Assert.Null(await service.PerformanceAsync(member.Id, property.Id, policy, default));
        var performance = await service.PerformanceAsync(property.LandlordId, property.Id, policy, default);
        Assert.Equal(1, performance!.Saves);
        Assert.All(performance.Trends, t => {
            Assert.Equal(1, t.Recent.Visitors);
            Assert.Null(t.Recent.Interest);
            Assert.Equal(0, t.Previous.Visitors);
        });
        await service.ConsentAsync(member.Id, false, default);
        Assert.Empty(db.ListingVisits);
        Assert.Single(db.SavedHomes);
    }

    [Fact]
    public async Task EarlierSavesAndVisitsOfNewCoOwnerDoNotInflateStatistics()
    {
        users.Users.Single().EmailBlindIndex = TrustRent.Shared.Security.EncryptionHelperV2.ComputeBlindIndex(member.Email);
        await users.SaveChangesAsync();
        await service.ConsentAsync(member.Id, true, default);
        await service.VisitAsync(member, property.Id, policy, default);
        await service.SaveAsync(member, property.Id, policy, default);
        for (var i = 0; i < 4; i++)
            db.SavedHomes.Add(new() { UserId = Guid.NewGuid(), PropertyId = property.Id, SavedAt = DateTime.UtcNow });
        db.OwnerMandates.Add(new OwnerMandate { PropertyId = property.Id, Revision = property.AuthorityRevision,
            Nif = "123", Email = member.Email.ToUpperInvariant() });
        await db.SaveChangesAsync();
        var stats = await service.PerformanceAsync(property.LandlordId, property.Id, policy, default);
        Assert.Equal(4, stats!.Saves);
        Assert.All(stats.Trends, t => Assert.Equal(0, t.Recent.Visitors));
        Assert.Null(Assert.Single(await service.CardsAsync(null, [property.Id], policy, default)).Count);
        Assert.Single(await service.BookmarksAsync(member.Id, policy, default));
    }

    [Fact]
    public void SuggestionsRespectThresholdsExposureAndPause()
    {
        var month = TimeSpan.FromDays(31);
        var demand = new ListingDiscovery.Period(100, 8, 1, 8, 1);
        Assert.Equal("conditions", ListingDiscovery.Suggest(demand, policy, month));
        Assert.Equal("presentation", ListingDiscovery.Suggest(new(100, 3, 0, 3, 0), policy, month));
        Assert.Equal("visibility", ListingDiscovery.Suggest(new(15, 0, 0, null, null), policy, month));
        Assert.Null(ListingDiscovery.Suggest(new(3, 0, 0, null, null), policy, month));
        Assert.Null(ListingDiscovery.Suggest(demand, policy, TimeSpan.FromDays(2)));
        Assert.Null(ListingDiscovery.Suggest(demand, policy with { Suggestions = false }, month));
        Assert.Null(ListingDiscovery.Suggest(demand, policy with { MinimumSaves = 12 }, month));
    }

    public void Dispose() { db.Dispose(); users.Dispose(); admin.Dispose(); }
}
