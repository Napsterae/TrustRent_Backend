using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Text.Json;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public class TrustExchangeTests
{
    [Theory]
    [InlineData("withdraw")]
    [InlineData("change")]
    [InlineData("expire")]
    [InlineData("decline")]
    [InlineData("finish")]
    [InlineData("pause")]
    [InlineData("suspension")]
    [InlineData("policy")]
    public async Task GrantsAreMutualAndBoundToOneApplicantAndPreview(string ending)
    {
        using var users = new IdentityDbContext(Options<IdentityDbContext>());
        using var leasing = new LeasingDbContext(Options<LeasingDbContext>());
        using var catalog = new CatalogDbContext(Options<CatalogDbContext>());
        using var admin = new AdminDbContext(Options<AdminDbContext>());
        var profiles = new TrustProfileService(users, leasing, new ConfigurationBuilder().Build());
        var service = new TrustExchangeService(catalog, admin, profiles, Mock.Of<INotificationService>(),
            NullLogger<TrustExchangeService>.Instance);
        var now = DateTime.UtcNow;
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var co = Guid.NewGuid();
        foreach (var id in new[] { tenant, owner, co })
            users.Users.Add(new User { Id = id, CreatedAt = now });
        await users.SaveChangesAsync();
        var property = new Property { Id = Guid.NewGuid(), LandlordId = owner };
        var app = new Application { Id = Guid.NewGuid(), Property = property, PropertyId = property.Id,
            Status = ApplicationStatus.Pending, TenantId = tenant, CoTenantUserId = co,
            CoTenantJoinedAt = now, ShareProfile = true };
        catalog.Applications.Add(app);
        await catalog.SaveChangesAsync();
        Task<ExchangeView?> Act(Guid who, string? action = null, string? token = null, bool second = false) =>
            service.HandleAsync(app.Id, who, second, action == null ? null : new(action, token), now);
        Assert.Null(await Act(owner));
        var settings = new PlatformSetting { Key = TrustPolicy.Key, Value = JsonSerializer.Serialize(new TrustPolicy { Exchange = true }) };
        admin.PlatformSettings.Add(settings);
        await admin.SaveChangesAsync();
        Assert.Null(await Act(co));
        Assert.Null(await Act(Guid.NewGuid()));
        var preview = await Act(tenant);
        Assert.Equal("available", preview!.State);
        Assert.Null(await Act(tenant, "request", "stale"));
        var request = await Act(tenant, "request", preview.Token);
        Assert.Equal("waiting", request!.State);
        Assert.Null(request.Shared);
        Assert.Null(await Act(tenant, "view", request.Token));
        Assert.Equal("available", (await Act(owner, second: true))!.State);
        var status = await service.HandleAsync(app.Id, owner, false, null, now, statusOnly: true);
        Assert.Equal("invited", status!.State);
        Assert.Null(status.Preview);
        Assert.Null(status.Token);
        var invitation = await Act(owner);
        Assert.Equal("invited", invitation!.State);
        Assert.Null(invitation.Shared);
        if (ending == "decline")
        {
            Assert.Equal("closed", (await Act(owner, "decline"))!.State);
            Assert.Equal("closed", (await Act(tenant))!.State);
            return;
        }
        var approved = await Act(owner, "accept", invitation.Token);
        Assert.Equal("tenant", approved!.Shared!.Role);
        Assert.Equal(now, approved.AsOf);
        Assert.Equal(now, approved.CheckedAt);
        Assert.DoesNotContain("IdentityThrough", JsonSerializer.Serialize(approved));
        Assert.DoesNotContain("Score", JsonSerializer.Serialize(approved));
        Assert.Null((await Act(tenant))!.Shared);
        Assert.Equal("landlord", (await Act(tenant, "view", request.Token))!.Shared!.Role);
        Assert.Equal(2, await catalog.TrustExchangeEvents.CountAsync(e => e.Action == "view"));
        switch (ending)
        {
            case "policy":
                settings.Value = JsonSerializer.Serialize(new TrustPolicy { Exchange = true, ShowAddress = false });
                await admin.SaveChangesAsync();
                break;
            case "suspension":
                users.Users.Single(u => u.Id == owner).IsSuspended = true;
                await users.SaveChangesAsync();
                Assert.Equal("closed", (await Act(tenant))!.State);
                Assert.Null((await catalog.TrustExchanges.SingleAsync()).OwnerGrant);
                break;
            case "pause":
                settings.Value = null;
                await admin.SaveChangesAsync();
                Assert.Equal("paused", (await Act(owner))!.State);
                goto case "withdraw";
            case "withdraw":
                await Act(owner, "withdraw");
                break;
            case "change":
                users.Users.Single(u => u.Id == owner).IsPhoneNumberVerified = true;
                await users.SaveChangesAsync();
                break;
            case "expire":
                now = now.AddDays(14);
                break;
            case "finish":
                app.LeaseId = Guid.NewGuid();
                await catalog.SaveChangesAsync();
                break;
        }
        Assert.Null((await Act(tenant, "view", request.Token))?.Shared);
        Assert.Null((await Act(owner, "view", approved.Token))?.Shared);
    }

    private static DbContextOptions<T> Options<T>() where T : DbContext =>
        new DbContextOptionsBuilder<T>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
}
