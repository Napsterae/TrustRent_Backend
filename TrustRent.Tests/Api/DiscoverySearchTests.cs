using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TrustRent.Api.Services;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Tests.Api;

public sealed partial class DiscoveryTests
{
    private static readonly SearchFilters Zones = new(null, ["Porto"], ["T2"], null, 1000, [], false, "recent");

    [Fact]
    public async Task PrivateOptInPauseExpiryAndVersionChecks()
    {
        var now = DateTime.UtcNow;
        var searches = new SavedSearches(db, new EphemeralDataProtectionProvider());
        var saved = await searches.AddAsync(member, Zones, policy, now, default);
        Assert.DoesNotContain("Porto", System.Text.Encoding.UTF8.GetString(saved.ProtectedFilters));
        Assert.Equal("off", saved.Frequency);
        Assert.False(SearchDigests.Due(saved, now.AddDays(10)));
        await Assert.ThrowsAsync<InvalidDataException>(() => searches.AddAsync(member, Zones with { Sort = "price_desc" }, policy, now, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => searches.AddAsync(member, Zones with { Min = 1200 }, policy, now, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => searches.ChangeAsync(member with { Id = Guid.NewGuid() },
            saved.Id, saved.Revision, "delete", policy, now, default));
        var revision = saved.Revision;
        await searches.ChangeAsync(member, saved.Id, revision, "weekly", policy, now, default);
        Assert.False(SearchDigests.Due(saved, now.AddDays(6)));
        Assert.True(SearchDigests.Due(saved, now.AddDays(7)));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            searches.ChangeAsync(member, saved.Id, revision, "daily", policy, now, default));
        await searches.ChangeAsync(member, saved.Id, saved.Revision, "pause", policy, now, default);
        Assert.False(SearchDigests.Due(saved, now.AddDays(8)));
        await Assert.ThrowsAsync<InvalidDataException>(() => searches.ChangeAsync(member, saved.Id, saved.Revision, "daily",
            policy with { Digests = false }, now, default));
        saved.ExpiresAt = now.AddDays(-1);
        await db.SaveChangesAsync();
        await service.SweepAsync(default);
        Assert.Empty(db.SavedSearches);
    }

    private async Task CheckDigest(CatalogDbContext catalog)
    {
        var discovery = new ListingDiscovery(catalog, users, admin);
        var searches = new SavedSearches(catalog, new EphemeralDataProtectionProvider());
        var mail = new Mock<IEmailService>();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Frontend:BaseUrl"] = "https://example.test"
        }).Build();
        var job = new SearchDigests(catalog, discovery, searches, mail.Object, cfg, NullLogger<SearchDigests>.Instance);
        // Today's job started two minutes later than yesterday's. A matching listing was
        // published in the intervening gap and still belongs in this summary.
        var now = DateTime.UtcNow.Date.AddHours(9).AddMinutes(7);
        var earlier = now.AddDays(-1).AddMinutes(-2);
        property.Municipality = $"Porto {property.Id:N}";
        var area = Zones with { Locations = [property.Municipality] };
        foreach (var filter in new[] { area, area with { Typologies = [] } })
        {
            var saved = await searches.AddAsync(member, filter, policy, earlier, default);
            await searches.ChangeAsync(member, saved.Id, saved.Revision, "daily", policy, earlier, default);
        }
        property.PublishedInCycleAt = earlier.AddMinutes(1);
        property.Title = "Porto <test>";
        if (catalog != db) catalog.Properties.Add(property);
        var old = new TrustRent.Modules.Catalog.Models.Property();
        catalog.Entry(old).CurrentValues.SetValues(property);
        old.Id = Guid.NewGuid();
        old.PublishedInCycleAt = earlier.AddMinutes(-1);
        catalog.Properties.Add(old);
        await catalog.SaveChangesAsync();
        await job.SendAsync(member.Id, now, policy with { Digests = false }, default);
        var recipient = users.Users.Single();
        recipient.EmailNotificationsEnabled = false;
        await users.SaveChangesAsync();
        await job.SendAsync(member.Id, now, policy, default);
        mail.VerifyNoOtherCalls();
        recipient.EmailNotificationsEnabled = true;
        await users.SaveChangesAsync();
        await job.SendAsync(member.Id, now, policy, default);
        await job.SendAsync(member.Id, now, policy, default);
        Assert.Equal(property.Id, Assert.Single(catalog.DigestMatches.Where(m => m.UserId == member.Id)).PropertyId);
        mail.Verify(m => m.SendEmailAsync(member.Email, It.IsAny<string>(), It.Is<string>(x =>
            x.Contains("/guardados") && x.Contains("Porto &lt;test&gt;") && x.IndexOf("/property/") == x.LastIndexOf("/property/"))), Times.Once);
        await job.SendAsync(member.Id, now.AddDays(1), policy, default);
        mail.VerifyNoOtherCalls();
        await discovery.SaveAsync(member, property.Id, policy, default);
        Assert.True(Assert.Single(await discovery.CardsAsync(member, [property.Id], policy, default)).Saved);
        Assert.NotNull(Assert.Single(await discovery.BookmarksAsync(member.Id, policy, default)).Home);
        await discovery.SweepAsync(default);
    }

    [Fact]
    public Task DailySummaryDeduplicatesAcrossSearchesAndExcludesOldStock() => CheckDigest(db);

    [Fact]
    public async Task LocalPostgresCatalogAndDigest()
    {
        var cs = Environment.GetEnvironmentVariable("WK_DISCOVERY_DB");
        if (cs == null) return;
        var target = new Npgsql.NpgsqlConnectionStringBuilder(cs);
        Assert.Equal("127.0.0.1", target.Host);
        Assert.Equal("wk_discovery", target.Database);
        await using var catalog = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>().UseNpgsql(cs).Options);
        await catalog.Database.MigrateAsync();
        await using var transaction = await catalog.Database.BeginTransactionAsync();
        await CheckDigest(catalog);
        await transaction.RollbackAsync();
    }
}
