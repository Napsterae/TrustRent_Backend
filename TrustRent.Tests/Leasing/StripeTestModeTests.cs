using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stripe;
using TrustRent.Api.Services;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

// Stripe.net configuration is process-wide. Do not mix sandbox requests with other tests.
[CollectionDefinition("Stripe sandbox", DisableParallelization = true)]
public class StripeSandboxCollection { }

[Collection("Stripe sandbox")]
public class StripeTestModeTests
{
    private sealed class SandboxFactAttribute : FactAttribute
    {
        public SandboxFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("WEKAZA_STRIPE_SANDBOX") != "1")
                Skip = "Requires explicit Stripe test-mode opt-in and a disposable local PostgreSQL database.";
        }
    }

    [SandboxFact]
    public async Task ReconcileDestinationCharges()
    {
        var key = Environment.GetEnvironmentVariable("WEKAZA_STRIPE_TEST_KEY");
        var destination = Environment.GetEnvironmentVariable("WEKAZA_STRIPE_TEST_DESTINATION");
        var connection = new Npgsql.NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("WEKAZA_STRIPE_TEST_DB"));
        if (key?.StartsWith("sk_test_", StringComparison.Ordinal) != true ||
            destination?.StartsWith("acct_", StringComparison.Ordinal) != true ||
            connection.Host is not ("localhost" or "127.0.0.1") ||
            connection.Database?.StartsWith("wk107_", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Use only a test key, a test destination and local wk107_ database.");

        await using var db = new LeasingDbContext(new DbContextOptionsBuilder<LeasingDbContext>()
            .UseNpgsql(connection.ConnectionString).Options);
        await db.Database.MigrateAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:SecretKey"] = key
        }).Build();
        var users = new Mock<IUserService>();
        var accounts = new Mock<IStripeAccountService>();
        var service = new StripePaymentService(db, new CatalogLeaseAccessService(db),
            Mock.Of<ILeaseActivationService>(), accounts.Object, Mock.Of<INotificationService>(), config,
            NullLogger<StripePaymentService>.Instance, Mock.Of<IBackgroundJobClient>(), userService: users.Object);
        Assert.False((await new BalanceService().GetAsync()).Livemode);

        var start = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var lease = new Lease
        {
            Id = Guid.NewGuid(), ApplicationId = Guid.NewGuid(), PropertyId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(), TenantId = Guid.NewGuid(), CoTenantId = Guid.NewGuid(),
            TenantSharePercentage = 60, MonthlyRent = 900, Deposit = 900,
            DurationMonths = 12, StartDate = start, EndDate = start.AddMonths(12),
            AdvanceAtStart = true, AdvanceRentMonths = 1, Status = LeaseStatus.AwaitingPayment,
            ServicePaidAt = start, ServiceAcceptedAt = start, ServiceIntentId = "fixture_" + Guid.NewGuid().ToString("N")
        };
        lease.ServiceTermsVersion = ServicePricing.VersionFor(lease);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();
        accounts.Setup(x => x.GetAccountForPropertyAsync(lease.PropertyId)).ReturnsAsync(
            new StripeAccountDto(Guid.NewGuid(), lease.LandlordId, lease.PropertyId, destination, true, true, true, true, DateTime.UtcNow));

        var intents = new PaymentIntentService();
        async Task<Charge> VerifyAsync(Guid paymentId, decimal gross, decimal fee, decimal credit)
        {
            var item = await db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId);
            var expand = new PaymentIntentGetOptions
            {
                Expand = new() { "latest_charge.transfer", "latest_charge.application_fee" }
            };
            var intent = await intents.GetAsync(item.StripePaymentIntentId, expand);
            // Destination transfers can appear after the payment succeeds.
            for (var i = 0; i < 10 && (intent.LatestCharge?.Transfer == null ||
                intent.LatestCharge.ApplicationFee == null); i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                intent = await intents.GetAsync(item.StripePaymentIntentId, expand);
            }
            Assert.NotNull(intent.LatestCharge?.Transfer);
            Assert.NotNull(intent.LatestCharge.ApplicationFee);
            Assert.False(intent.Livemode);
            Assert.Equal("succeeded", intent.Status);
            Assert.Equal("eur", intent.Currency);
            Assert.Equal(gross, intent.AmountReceived / 100m);
            Assert.Equal(destination, intent.LatestCharge.Transfer.DestinationId);
            Assert.Equal(gross, intent.LatestCharge.Transfer.Amount / 100m);
            Assert.Equal(fee, intent.LatestCharge.ApplicationFee.Amount / 100m);
            Assert.Equal((gross, fee, gross - fee, credit),
                (item.Amount, item.PlatformFee, item.LandlordAmount, item.ActivationDiscount));
            return intent.LatestCharge;
        }

        var checkout = await service.CreateInitialPaymentAsync(lease.Id, lease.TenantId, null);
        var initial = await db.Payments.SingleAsync(p => p.LeaseId == lease.Id);
        var repeated = await service.CreateInitialPaymentAsync(lease.Id, lease.TenantId, null);
        Assert.Equal(checkout, repeated);
        await intents.CancelAsync(initial.StripePaymentIntentId);
        await service.HandlePaymentCanceledAsync(initial.StripePaymentIntentId);
        Assert.Equal(PaymentStatus.Failed, initial.Status);

        await service.CreateInitialPaymentAsync(lease.Id, lease.TenantId, null);
        var paid = await db.Payments.SingleAsync(p => p.LeaseId == lease.Id && p.Status == PaymentStatus.Pending);
        await intents.ConfirmAsync(paid.StripePaymentIntentId, new PaymentIntentConfirmOptions
        {
            PaymentMethod = "pm_card_visa", ReturnUrl = "https://example.test/return"
        });
        await service.HandlePaymentSucceededAsync(paid.StripePaymentIntentId);
        await service.HandlePaymentSucceededAsync(paid.StripePaymentIntentId);
        await VerifyAsync(paid.Id, 2700, 60, 0);
        lease.Status = LeaseStatus.Active;
        await db.SaveChangesAsync();
        Assert.Null(await service.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, start.AddMonths(1)));

        var customers = new CustomerService();
        foreach (var (id, amount, fee, credit) in new[] {
            (lease.TenantId, 540m, 15m, 3m), (lease.CoTenantId.Value, 360m, 10m, 2m) })
        {
            var customer = await customers.CreateAsync(new CustomerCreateOptions
            {
                Description = "WeKaza 1.07 synthetic payer", PaymentMethod = "pm_card_visa"
            });
            var method = Assert.Single((await new PaymentMethodService().ListAsync(
                new PaymentMethodListOptions { Customer = customer.Id, Type = "card" })).Data);
            db.TenantPaymentMethods.Add(new TenantPaymentMethod
            {
                Id = Guid.NewGuid(), UserId = id, StripePaymentMethodId = method.Id,
                IsDefault = true, Type = "card", DisplayName = "Test"
            });
            users.Setup(x => x.GetProfileAsync(id)).ReturnsAsync(new User { Id = id, StripeCustomerId = customer.Id });
            await db.SaveChangesAsync();
            var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, id, start.AddMonths(2));
            Assert.NotNull(result);
            await VerifyAsync(result.Id, amount, fee, credit);
            Assert.Null(await service.CreateMonthlyRentPaymentAsync(lease.Id, id, start.AddMonths(2), 1));
        }
        Assert.Equal(new ServicePricing.Balance(5, 0, 55), await ServicePricing.BalanceAsync(db, lease));
    }
}
