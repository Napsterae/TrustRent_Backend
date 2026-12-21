using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public partial class LeaseEndpointsIntegrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DashboardScopesBalancesNoticesFeesAndNextActor(bool official)
    {
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var co = Guid.NewGuid();
        var id = Guid.NewGuid();
        await using var h = await LeaseEndpointHarness.CreateAsync(owner);
        await h.SeedActiveLeaseAsync(id, owner, tenant, 900, durationMonths: 12, allowsRenewal: false);
        using var scope = h.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
        // Suspending new business must leave rental balances and time-sensitive actions available.
        Mock.Get(scope.ServiceProvider.GetRequiredService<IUserService>())
            .Setup(s => s.GetProfileAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid userId) => new User { Id = userId, IsSuspended = true });
        var billing = new ArrearsService(db, Mock.Of<INotificationService>(), new ConfigurationBuilder().Build(),
            NullLogger<ArrearsService>.Instance);
        h.ArrearsService.Setup(s => s.ComputeLedger(It.IsAny<Lease>(), It.IsAny<IReadOnlyList<Payment>>(),
            It.IsAny<DateTime>(), It.IsAny<IReadOnlyList<RentIncreaseRequest>>()))
            .Returns((Lease l, IReadOnlyList<Payment> p, DateTime d, IReadOnlyList<RentIncreaseRequest> r) =>
                billing.ComputeLedger(l, p, d, r));
        var lease = await db.Leases.SingleAsync(x => x.Id == id);
        lease.CoTenantId = co;
        lease.TenantSharePercentage = 60;
        lease.StartDate = LeaseDecisionPolicy.Today.AddMonths(-1);
        lease.EndDate = lease.StartDate.AddYears(1);
        lease.ContractType = official ? "Official" : "Informal";
        lease.Status = LeaseStatus.AwaitingSignatures;
        lease.AdvanceRentMonths = 0;
        lease.RequiresServiceActivation = true;
        lease.ServicePaidAt = DateTime.UtcNow;
        db.Add(new LeaseSignature { LeaseId = id, Role = LeaseSignatoryRole.Landlord, UserId = owner, SequenceOrder = 1 });
        await db.SaveChangesAsync();
        const string url = "/api/leases/dashboard/";
        async Task<JsonElement[]> Read(Guid asUser, string role)
        {
            ActAs(h, asUser);
            var result = await h.Client.GetAsync(url + role);
            result.EnsureSuccessStatusCode();
            Assert.True(result.Headers.CacheControl?.NoStore);
            return (await result.Content.ReadFromJsonAsync<JsonElement[]>())!;
        }
        Assert.Empty(await Read(co, "landlord"));
        Assert.Empty(await Read(Guid.NewGuid(), "tenant"));
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.GetAsync(url + "all")).StatusCode);
        var draft = Assert.Single(await Read(owner, "landlord"));
        Assert.Empty(await Read(owner, "landlord?applicationId=" + Guid.NewGuid()));
        Assert.Single(await Read(owner, "landlord?applicationId=" + lease.ApplicationId));
        Assert.Equal("application", draft.GetProperty("target").GetString());
        Assert.Equal(official ? "signing" : "management", draft.GetProperty("next").GetProperty("code").GetString());
        Assert.True(draft.GetProperty("next").GetProperty("mine").GetBoolean());
        Assert.Contains(official ? "Assinar" : "Confirmar", draft.GetProperty("next").GetProperty("task").GetString());
        lease.Status = LeaseStatus.AwaitingPayment;
        lease.Deposit = 800;
        await db.SaveChangesAsync();
        var initial = Assert.Single(await Read(tenant, "tenant"));
        Assert.Equal("initialPayment", initial.GetProperty("next").GetProperty("code").GetString());
        Assert.Equal("application", initial.GetProperty("target").GetString());
        Assert.Equal(1700, initial.GetProperty("due").GetDecimal());
        Assert.True(initial.GetProperty("primaryPayer").GetBoolean());
        var other = Assert.Single(await Read(co, "tenant"));
        Assert.False(other.GetProperty("primaryPayer").GetBoolean());
        Assert.Equal(JsonValueKind.Null, other.GetProperty("due").ValueKind);
        lease.Status = LeaseStatus.Active;
        var payment = new Payment { LeaseId = id, TenantId = tenant, LandlordId = owner, Type = PaymentType.InitialPayment,
            Status = PaymentStatus.Succeeded, DepositAmount = 800, Amount = 1700, StripePaymentIntentId = "pi_init" };
        var attempt = new Payment { LeaseId = id, TenantId = co, LandlordId = owner, Type = PaymentType.MonthlyRent,
            Status = PaymentStatus.Processing, Amount = 360, StripePaymentIntentId = "pi_processing" };
        RentSchedule.SetAllocation(attempt, lease, LeaseDecisionPolicy.Today);
        db.AddRange(payment, attempt, new LeaseRenewalNotification { Id = Guid.NewGuid(), LeaseId = id,
            NotifiedAt = DateTime.UtcNow, DeadlineDate = lease.EndDate.AddMonths(-1) });
        await db.SaveChangesAsync();
        var total = Assert.Single(await Read(owner, "landlord"));
        Assert.Equal(540, total.GetProperty("due").GetDecimal());
        Assert.True(total.GetProperty("checking").GetBoolean());
        Assert.Equal(800, total.GetProperty("deposit").GetDecimal());
        Assert.NotEmpty(total.GetProperty("notices").EnumerateArray());
        Assert.Equal(60, total.GetProperty("fees").GetProperty("activation").GetDecimal());
        var mine = Assert.Single(await Read(tenant, "tenant"));
        Assert.Equal("payments", mine.GetProperty("target").GetString());
        Assert.Equal("rentBalance", mine.GetProperty("next").GetProperty("code").GetString());
        Assert.Equal(540, mine.GetProperty("due").GetDecimal());
        Assert.False(mine.GetProperty("checking").GetBoolean());
        Assert.DoesNotContain("activation", mine.GetRawText());
        Assert.DoesNotContain(co.ToString(), mine.GetRawText());
        var second = Assert.Single(await Read(co, "tenant"));
        Assert.Equal(0, second.GetProperty("due").GetDecimal());
        Assert.True(second.GetProperty("checking").GetBoolean());
        db.Add(new LeaseDispute { LeaseId = id, HoldFrom = lease.StartDate, Kind = "Rent", IssueReason = "private" });
        await db.SaveChangesAsync();
        var held = Assert.Single(await Read(owner, "landlord"));
        Assert.True(held.GetProperty("held").GetBoolean());
        Assert.True(held.GetProperty("disputed").GetBoolean());
        Assert.Equal(0, held.GetProperty("due").GetDecimal());
        Assert.DoesNotContain("private", held.GetRawText());
    }
}
