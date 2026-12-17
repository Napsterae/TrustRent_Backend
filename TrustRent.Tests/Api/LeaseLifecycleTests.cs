using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public partial class LeaseEndpointsIntegrationTests
{
    private static void ActAs(LeaseEndpointHarness h, Guid id)
    {
        h.Client.DefaultRequestHeaders.Remove(TestAuthHandler.UserIdHeader);
        h.Client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, id.ToString());
    }

    private static async Task<HttpStatusCode> LifecycleCommand(LeaseEndpointHarness h, string path, string action,
        JsonElement? snapshot = null)
    {
        var current = snapshot ?? await h.Client.GetFromJsonAsync<JsonElement>(path);
        var response = await h.Client.PostAsJsonAsync(path, new
        {
            action, confirmed = true, version = current.GetProperty("version"), termEnd = current.GetProperty("termEnd")
        });
        return response.StatusCode;
    }

    [Fact]
    public async Task Lifecycle_DepositChallengePausesHandoverAndOnlyReporterMayClose()
    {
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var path = $"/api/leases/{id}/lifecycle";
        await using var h = await LeaseEndpointHarness.CreateAsync(tenant);
        await h.SeedActiveLeaseAsync(id, owner, tenant, 900, durationMonths: 12, allowsRenewal: false);
        using var scope = h.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
        var lease = await db.Leases.SingleAsync(l => l.Id == id);
        lease.Status = LeaseStatus.TerminatedEarly;
        lease.HandoverDays = 14;
        var today = DateOnly.FromDateTime(LeaseDecisionPolicy.Today);
        lease.HandoverDueOn = today.AddDays(9);
        await db.SaveChangesAsync();
        async Task<HttpStatusCode> Act(string action, Guid? issueId = null, decimal? amount = null)
        {
            var current = await h.Client.GetFromJsonAsync<JsonElement>(path);
            var result = await h.Client.PostAsJsonAsync(path, new
            {
                action, confirmed = true, issueId, amount, version = current.GetProperty("version"),
                termEnd = current.GetProperty("termEnd"), reason = action == "ReportHandover" ? "Keys" : "Deduction"
            });
            return result.StatusCode;
        }
        Assert.Equal(HttpStatusCode.BadRequest, await Act("ReportDeposit", amount: 2000m));
        Assert.Equal(HttpStatusCode.OK, await Act("ReportDeposit", amount: 180.45m));
        var dispute = await db.LeaseDisputes.AsNoTracking().SingleAsync(d => d.LeaseId == id);
        Assert.Equal(180.45m, dispute.DisputedAmount);
        Assert.Null(dispute.HoldFrom);
        await db.Entry(lease).ReloadAsync();
        Assert.Equal(today, lease.HandoverPausedOn);
        Assert.Equal(HttpStatusCode.Conflict, await Act("ReportDeposit"));
        ActAs(h, owner);
        Assert.Equal(HttpStatusCode.Forbidden, await Act("ResolveIssue", dispute.Id));
        Assert.Equal(HttpStatusCode.Conflict, await Act("Release"));
        Assert.Equal(HttpStatusCode.OK, await Act("ReportHandover"));
        var second = await db.LeaseDisputes.SingleAsync(d => d.LeaseId == id && d.Kind == "Handover");
        ActAs(h, tenant);
        Assert.Equal(HttpStatusCode.OK, await Act("ResolveIssue", dispute.Id));
        await db.Entry(lease).ReloadAsync();
        Assert.NotNull(lease.HandoverPausedOn);
        ActAs(h, owner);
        Assert.Equal(HttpStatusCode.OK, await Act("ResolveIssue", second.Id));
        await db.Entry(lease).ReloadAsync();
        Assert.Null(lease.HandoverPausedOn);
        Assert.Equal(today.AddDays(9), lease.HandoverDueOn);
        Assert.Empty(db.Payments.Where(p => p.LeaseId == id));
    }

    [Fact]
    public async Task Lifecycle_RequiresCurrentMutualConfirmation_AndPreservesBilling()
    {
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var path = $"/api/leases/{id}/lifecycle";
        await using var h = await LeaseEndpointHarness.CreateAsync(tenant);
        await h.SeedActiveLeaseAsync(id, owner, tenant, 900, LeaseRegime.NonPermanentHousing,
            durationMonths: 6, startDate: LeaseDecisionPolicy.Today.AddMonths(-6).AddDays(13), allowsRenewal: false);
        using var scope = h.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
        var lease = await db.Leases.SingleAsync();
        var end = lease.EndDate;
        lease.TemporaryPurpose = "Formação académica";
        lease.AdvanceAtStart = true;
        lease.RequiresServiceActivation = true;
        lease.ServiceIntentId = $"pi_test_{id:N}";
        lease.ServiceAcceptedAt = lease.StartDate;
        lease.ServicePaidAt = lease.StartDate;
        lease.ServiceTermsVersion = ServicePricing.VersionFor(lease);
        await db.SaveChangesAsync();
        ActAs(h, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.GetAsync(path)).StatusCode);
        ActAs(h, tenant);
        var original = await h.Client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(HttpStatusCode.Conflict, await LifecycleCommand(h, path, "Return"));
        Assert.Equal(HttpStatusCode.OK, await LifecycleCommand(h, path, "Continue"));
        Assert.Equal(HttpStatusCode.Conflict, await LifecycleCommand(h, path, "Continue"));
        ActAs(h, owner);
        Assert.Equal(HttpStatusCode.Conflict, await LifecycleCommand(h, path, "Continue", original));
        await db.Entry(lease).ReloadAsync();
        Assert.Equal(end, lease.EndDate);
        Assert.Equal(HttpStatusCode.OK, await LifecycleCommand(h, path, "Decline"));
        Assert.Equal(HttpStatusCode.OK, await LifecycleCommand(h, path, "Continue"));
        ActAs(h, tenant);
        Assert.Equal(HttpStatusCode.OK, await LifecycleCommand(h, path, "Continue"));
        await db.Entry(lease).ReloadAsync();
        Assert.Equal(end.AddMonths(6), lease.EndDate);
        Assert.Equal(end, lease.RenewalDate);
        Assert.False(lease.AllowsRenewal);
        Assert.Equal(lease.StartDate, lease.ServicePaidAt);
        Assert.True(RentSchedule.IsBillable(lease, end));
        Assert.Empty(db.Payments);
    }

    [Fact]
    public async Task Lifecycle_RequiresHandoverBeforePrivateRelease_AndCannotReplay()
    {
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var path = $"/api/leases/{id}/lifecycle";
        await using var h = await LeaseEndpointHarness.CreateAsync(tenant);
        await h.SeedActiveLeaseAsync(id, owner, tenant, 900, durationMonths: 12, allowsRenewal: false);
        using var scope = h.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
        var lease = await db.Leases.SingleAsync();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var property = new Property { Id = lease.PropertyId, TenantId = tenant, LandlordId = owner,
            RentDeclarationId = Guid.NewGuid() };
        catalog.AddRange(property, new Application { Id = lease.ApplicationId, PropertyId = property.Id,
            TenantId = tenant, Status = ApplicationStatus.LeaseActive });
        await catalog.SaveChangesAsync();
        lease.Status = LeaseStatus.ManagementEnded;
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Conflict, await LifecycleCommand(h, path, "Return"));
        lease.Status = LeaseStatus.Expired;
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.OK, await LifecycleCommand(h, path, "Return"));
        ActAs(h, owner);
        Assert.Equal(HttpStatusCode.Conflict, await LifecycleCommand(h, path, "Release"));
        Assert.Equal(HttpStatusCode.OK, await LifecycleCommand(h, path, "Return"));
        await catalog.Entry(property).ReloadAsync();
        Assert.Equal(tenant, property.TenantId);
        ActAs(h, tenant);
        Assert.Equal(HttpStatusCode.Conflict, await LifecycleCommand(h, path, "Release"));
        ActAs(h, owner);
        property.TenantId = Guid.NewGuid();
        await catalog.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Conflict, await LifecycleCommand(h, path, "Release"));
        property.TenantId = tenant;
        await catalog.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.OK, await LifecycleCommand(h, path, "Release"));
        await catalog.Entry(property).ReloadAsync();
        Assert.Null(property.TenantId);
        Assert.False(property.IsPublic);
        Assert.Null(property.RentDeclarationId);
        Assert.Equal(HttpStatusCode.Conflict, await LifecycleCommand(h, path, "Release"));
        Assert.Empty(db.Payments);
    }
}
