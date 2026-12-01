using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Seeds;

namespace TrustRent.Tests.Admin;

public class AdminPermissionsSeederTests
{
    private static AdminDbContext NewDb()
    {
        var opts = new DbContextOptionsBuilder<AdminDbContext>()
            .UseInMemoryDatabase($"admin-seeder-{Guid.NewGuid()}")
            .Options;
        return new AdminDbContext(opts);
    }

    [Fact]
    public async Task SeedAsync_FinanceOpsIncludesPaymentsDac7Export_AndSupportDoesNot()
    {
        await using var db = NewDb();

        await AdminPermissionsSeeder.SeedAsync(db);

        var financeOps = await db.Roles
            .Include(r => r.Permissions)
            .SingleAsync(r => r.Name == "FinanceOps");
        Assert.Contains(financeOps.Permissions, p => p.PermissionCode == PermissionCodes.PaymentsDac7Export);

        var support = await db.Roles
            .Include(r => r.Permissions)
            .SingleAsync(r => r.Name == "Support");
        Assert.DoesNotContain(support.Permissions, p => p.PermissionCode == PermissionCodes.PaymentsDac7Export);
    }
}
