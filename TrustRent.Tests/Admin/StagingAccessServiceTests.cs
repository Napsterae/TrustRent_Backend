using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.DTOs;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Admin.Services;

namespace TrustRent.Tests.Admin;

public class StagingAccessServiceTests
{
    private static AdminDbContext NewDb(string? dbName = null)
    {
        var opts = new DbContextOptionsBuilder<AdminDbContext>()
            .UseInMemoryDatabase(dbName ?? $"staging-access-{Guid.NewGuid()}")
            .Options;
        return new AdminDbContext(opts);
    }

    private static IMemoryCache NewCache() => new MemoryCache(new MemoryCacheOptions());

    [Fact]
    public async Task GetEnabledAsync_WhenSettingMissing_ReturnsTrueFailClosed()
    {
        await using var db = NewDb();
        using var cache = NewCache();
        var svc = new StagingAccessService(db, cache);

        var enabled = await svc.GetEnabledAsync();

        enabled.Should().BeTrue();
    }

    [Fact]
    public async Task GetEnabledAsync_WhenSettingIsInvalid_ReturnsTrueFailClosed()
    {
        await using var db = NewDb();
        db.PlatformSettings.Add(new PlatformSetting
        {
            Key = StagingAccessService.EnabledSettingKey,
            Value = "not-a-bool",
            ValueType = "bool",
        });
        await db.SaveChangesAsync();

        using var cache = NewCache();
        var svc = new StagingAccessService(db, cache);

        var enabled = await svc.GetEnabledAsync();

        enabled.Should().BeTrue();
    }

    [Fact]
    public async Task SetEnabledAsync_RoundTripsFalseAndTrue_AndPersistsSetting()
    {
        await using var db = NewDb();
        using var cache = NewCache();
        var svc = new StagingAccessService(db, cache);
        var adminId = Guid.NewGuid();

        var disabledResult = await svc.SetEnabledAsync(false, adminId);
        disabledResult.Should().BeFalse();
        (await svc.GetEnabledAsync()).Should().BeFalse();

        var persisted = await db.PlatformSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == StagingAccessService.EnabledSettingKey);
        persisted.Should().NotBeNull();
        persisted!.Value.Should().Be("False");
        persisted.Category.Should().Be("staging");
        persisted.ValueType.Should().Be("bool");
        persisted.UpdatedByAdminId.Should().Be(adminId);

        var enabledResult = await svc.SetEnabledAsync(true, adminId);
        enabledResult.Should().BeTrue();
        (await svc.GetEnabledAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task GetEnabledAsync_CachesValue_AndSetEnabledAsyncInvalidatesCache()
    {
        var dbName = $"staging-access-cache-{Guid.NewGuid()}";
        await using var db = NewDb(dbName);
        using var cache = NewCache();
        var svc = new StagingAccessService(db, cache);

        // Populates cache with fail-closed true.
        (await svc.GetEnabledAsync()).Should().BeTrue();

        // Direct out-of-band DB change should not be seen while cached.
        await using (var otherDb = NewDb(dbName))
        {
            otherDb.PlatformSettings.Add(new PlatformSetting
            {
                Key = StagingAccessService.EnabledSettingKey,
                Value = "False",
                ValueType = "bool",
            });
            await otherDb.SaveChangesAsync();
        }

        (await svc.GetEnabledAsync()).Should().BeTrue();

        // Calling SetEnabledAsync persists and invalidates the cache immediately.
        await svc.SetEnabledAsync(false);
        (await svc.GetEnabledAsync()).Should().BeFalse();

        // Re-enabling invalidates cache again so true is returned immediately.
        await svc.SetEnabledAsync(true);
        (await svc.GetEnabledAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task GetEnabledAsync_WhenSettingIsWhitespaceOnly_ReturnsTrueFailClosed()
    {
        await using var db = NewDb();
        db.PlatformSettings.Add(new PlatformSetting
        {
            Key = StagingAccessService.EnabledSettingKey,
            Value = "   ",
            ValueType = "bool",
        });
        await db.SaveChangesAsync();

        using var cache = NewCache();
        var svc = new StagingAccessService(db, cache);

        (await svc.GetEnabledAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task GetGateActiveAsync_WhenEnabledAndZeroUsers_ReturnsFalse()
    {
        await using var db = NewDb();
        using var cache = NewCache();
        var svc = new StagingAccessService(db, cache);

        (await svc.GetEnabledAsync()).Should().BeTrue();
        (await svc.GetGateActiveAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task GetGateActiveAsync_WhenEnabledAndOnlyInactiveUsers_ReturnsFalse()
    {
        await using var db = NewDb();
        using var cache = NewCache();
        var svc = new StagingAccessService(db, cache);

        await svc.CreateUserAsync(new CreateStagingAccessUserRequest("qa.inactive", "Inactive QA", "StrongPassword123!", IsActive: false));

        (await svc.GetGateActiveAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task GetGateActiveAsync_WhenEnabledAndActiveUserExists_ReturnsTrue()
    {
        await using var db = NewDb();
        using var cache = NewCache();
        var svc = new StagingAccessService(db, cache);

        await svc.CreateUserAsync(new CreateStagingAccessUserRequest("qa.active", "Active QA", "StrongPassword123!", IsActive: true));

        (await svc.GetGateActiveAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task GetGateActiveAsync_WhenUsersBlobCorrupt_ReturnsFalseWithoutThrowing()
    {
        await using var db = NewDb();
        db.PlatformSettings.Add(new PlatformSetting
        {
            Key = "staging.access.users",
            Value = "{not-valid-json",
            ValueType = "json",
        });
        await db.SaveChangesAsync();

        using var cache = NewCache();
        var svc = new StagingAccessService(db, cache);

        (await svc.GetGateActiveAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task GetGateActiveAsync_CachesUserCount_AndMutationsInvalidateImmediately()
    {
        var dbName = $"staging-gate-cache-{Guid.NewGuid()}";
        await using var db = NewDb(dbName);
        using var cache = NewCache();
        var svc = new StagingAccessService(db, cache);

        // Populates cache with active user count = 0.
        (await svc.GetGateActiveAsync()).Should().BeFalse();

        // Direct out-of-band DB write should not be seen while cached.
        await using (var otherDb = NewDb(dbName))
        {
            otherDb.PlatformSettings.Add(new PlatformSetting
            {
                Key = "staging.access.users",
                Value = "[{\"username\":\"oob.user\",\"displayName\":\"OOB\",\"passwordHash\":\"x\",\"isActive\":true}]",
                ValueType = "json",
            });
            await otherDb.SaveChangesAsync();
        }

        (await svc.GetGateActiveAsync()).Should().BeFalse();

        // CreateUserAsync invalidates the user-count cache immediately.
        await svc.CreateUserAsync(new CreateStagingAccessUserRequest("qa.one", "QA One", "StrongPassword123!", IsActive: true));
        (await svc.GetGateActiveAsync()).Should().BeTrue();

        // UpdateUserAsync invalidates cache immediately (deactivate both users -> false).
        await svc.UpdateUserAsync("oob.user", new UpdateStagingAccessUserRequest("OOB", IsActive: false));
        await svc.UpdateUserAsync("qa.one", new UpdateStagingAccessUserRequest("QA One", IsActive: false));
        (await svc.GetGateActiveAsync()).Should().BeFalse();

        // Reactivate and verify ResetPasswordAsync / DeleteUserAsync invalidations.
        await svc.UpdateUserAsync("qa.one", new UpdateStagingAccessUserRequest("QA One", IsActive: true));
        (await svc.GetGateActiveAsync()).Should().BeTrue();

        await svc.ResetPasswordAsync("qa.one", "AnotherStrongPassword123!");
        (await svc.GetGateActiveAsync()).Should().BeTrue();

        await svc.DeleteUserAsync("qa.one");
        (await svc.GetGateActiveAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task SetEnabledAsync_InvalidatesBothEnabledAndActiveUserCountCache()
    {
        var dbName = $"staging-gate-enabled-cache-{Guid.NewGuid()}";
        await using var db = NewDb(dbName);
        using var cache = NewCache();
        var svc = new StagingAccessService(db, cache);

        // Populate active user count cache = 0.
        (await svc.GetGateActiveAsync()).Should().BeFalse();

        // Out-of-band active user written while count=0 is cached.
        await using (var otherDb = NewDb(dbName))
        {
            otherDb.PlatformSettings.Add(new PlatformSetting
            {
                Key = "staging.access.users",
                Value = "[{\"username\":\"oob.user\",\"displayName\":\"OOB\",\"passwordHash\":\"x\",\"isActive\":true}]",
                ValueType = "json",
            });
            await otherDb.SaveChangesAsync();
        }

        // Still cached as false before SetEnabledAsync.
        (await svc.GetGateActiveAsync()).Should().BeFalse();

        // SetEnabledAsync invalidates both enabled and active-user-count cache keys.
        await svc.SetEnabledAsync(true);
        (await svc.GetGateActiveAsync()).Should().BeTrue();
    }
}
