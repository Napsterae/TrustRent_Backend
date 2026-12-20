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
    public async Task MutualExit_PreviewUsesServerPolicyAndDoesNotMutateTheLease()
    {
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var path = $"/api/leases/{id}/mutual-exit/preview";
        await using var h = await LeaseEndpointHarness.CreateAsync(owner);
        await h.SeedActiveLeaseAsync(id, owner, tenant, 900, durationMonths: 12, allowsRenewal: false);
        using var scope = h.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
        var lease = await db.Leases.SingleAsync(l => l.Id == id);
        lease.StartDate = DateTime.UtcNow.Date;
        lease.EndDate = lease.StartDate.AddYears(1);
        lease.AdvanceRentMonths = 0;
        var payment = new Payment
        {
            LeaseId = id, TenantId = tenant, LandlordId = owner, Type = PaymentType.InitialPayment,
            Status = PaymentStatus.Succeeded, RentAmount = 900, DepositAmount = 900, Amount = 1800, StripePaymentIntentId = "pi_exit"
        };
        RentSchedule.SetAllocation(payment, lease, lease.StartDate);
        db.Add(payment);
        var rule = await db.AdvanceRentPolicies.SingleOrDefaultAsync();
        if (rule == null) db.Add(rule = new AdvanceRentPolicy());
        rule.MutualExitMode = "AgreedAmount";
        await db.SaveChangesAsync();
        var through = DateOnly.FromDateTime(lease.StartDate.AddDays(10));
        var input = new { through, agreedRent = 200, mode = "Prorate" };
        foreach (var actor in new[] { tenant, owner })
        {
            ActAs(h, actor);
            var result = await h.Client.PostAsJsonAsync(path, input);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            var body = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("AgreedAmount", body.GetProperty("mode").GetString());
            Assert.Equal(700m, body.GetProperty("quote").GetProperty("excessForPeriod").GetDecimal());
            Assert.DoesNotContain("pi_exit", body.GetRawText());
        }
        ActAs(h, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.PostAsJsonAsync(path, input)).StatusCode);
        await db.Entry(lease).ReloadAsync();
        Assert.Equal(LeaseStatus.Active, lease.Status);
        Assert.Empty(db.LeaseTerminationRequests.Where(x => x.LeaseId == id));
    }

    [Fact]
    public async Task Lifecycle_DeductionsRequireFreshAcceptanceFromEveryTenantAndPauseForDisputes()
    {
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        var path = $"/api/leases/{id}/lifecycle";
        await using var h = await LeaseEndpointHarness.CreateAsync(owner);
        await h.SeedActiveLeaseAsync(id, owner, tenant, 900, durationMonths: 12, allowsRenewal: false);
        using var scope = h.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
        var lease = await db.Leases.SingleAsync(l => l.Id == id);
        lease.CoTenantId = other;
        lease.Status = LeaseStatus.Expired;
        lease.Deposit = 900;
        db.Add(new Payment
        {
            LeaseId = id, TenantId = tenant, LandlordId = owner, Type = PaymentType.InitialPayment,
            Status = PaymentStatus.Succeeded, DepositAmount = 900, Amount = 1800, StripePaymentIntentId = "pi_deposit"
        });
        await db.SaveChangesAsync();
        async Task<JsonElement> State() => (await h.Client.GetFromJsonAsync<JsonElement>(path)).GetProperty("settlement");
        async Task<HttpStatusCode> Act(string action, decimal deduction = 100, Guid? proposal = null, Guid? issueId = null)
        {
            var current = await h.Client.GetFromJsonAsync<JsonElement>(path);
            var result = await h.Client.PostAsJsonAsync(path, new
            {
                action, confirmed = true, version = current.GetProperty("version"), termEnd = current.GetProperty("termEnd"),
                proposalId = proposal ?? current.GetProperty("settlement").GetProperty("currentId").Deserialize<Guid?>(),
                inspection = "Vistoria", items = new[] { new { description = "Dano", amount = deduction, evidence = "Fatura A" } },
                reason = "Deduction", issueId
            });
            return result.StatusCode;
        }
        Assert.Equal(HttpStatusCode.Conflict, await Act("ProposeDeposit", 901));
        Assert.Equal(HttpStatusCode.OK, await Act("ProposeDeposit"));
        var first = (await State()).GetProperty("currentId").GetGuid();
        ActAs(h, tenant);
        Assert.Equal(HttpStatusCode.OK, await Act("AcceptDeposit"));
        Assert.Equal(HttpStatusCode.Conflict, await Act("AcceptDeposit"));
        ActAs(h, owner);
        Assert.Equal(JsonValueKind.Null, (await State()).GetProperty("refundable").ValueKind);
        Assert.Equal(HttpStatusCode.OK, await Act("ProposeDeposit", 200));
        ActAs(h, other);
        Assert.Equal(HttpStatusCode.Conflict, await Act("AcceptDeposit", proposal: first));
        Assert.Equal(HttpStatusCode.OK, await Act("AcceptDeposit"));
        Assert.Equal(HttpStatusCode.OK, await Act("ReportDeposit"));
        ActAs(h, tenant);
        Assert.Equal(HttpStatusCode.Conflict, await Act("AcceptDeposit"));
        ActAs(h, other);
        Assert.Equal(HttpStatusCode.OK, await Act("ResolveIssue", issueId: (await db.LeaseDisputes.SingleAsync()).Id));
        ActAs(h, tenant);
        Assert.Equal(HttpStatusCode.OK, await Act("AcceptDeposit"));
        ActAs(h, owner);
        Assert.Equal(700m, (await State()).GetProperty("refundable").GetDecimal());
        Assert.Equal(2, (await State()).GetProperty("proposals").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, await Act("ProposeDeposit", 900));
        Assert.Equal(HttpStatusCode.Conflict, await Act("ConfirmRetention"));
        foreach (var actor in new[] { tenant, other })
        {
            ActAs(h, actor);
            Assert.Equal(HttpStatusCode.OK, await Act("AcceptDeposit"));
        }
        ActAs(h, owner);
        Assert.Equal(HttpStatusCode.OK, await Act("ConfirmRetention"));
        Assert.Equal(HttpStatusCode.Conflict, await Act("ProposeDeposit"));
        Assert.Empty(db.Payments.Where(p => p.Type == PaymentType.DepositRefund));
        ActAs(h, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.GetAsync(path)).StatusCode);
        Assert.Empty(await h.Client.GetFromJsonAsync<JsonElement[]>("/api/leases/ended/landlord") ?? []);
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
