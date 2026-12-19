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
        var catalog = new Mock<ICatalogAccessService>();
        var activation = new Mock<ILeaseService>();
        var service = new StripePaymentService(db, new CatalogLeaseAccessService(db),
            Mock.Of<ILeaseActivationService>(), accounts.Object, Mock.Of<INotificationService>(), config,
            NullLogger<StripePaymentService>.Instance, Mock.Of<IBackgroundJobClient>(), userService: users.Object,
            emailService: Mock.Of<IEmailService>(), catalogAccess: catalog.Object, leaseService: activation.Object);
        Assert.False((await new BalanceService().GetAsync()).Livemode);

        var start = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var lease = new Lease
        {
            Id = Guid.NewGuid(), ApplicationId = Guid.NewGuid(), PropertyId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(), TenantId = Guid.NewGuid(), CoTenantId = Guid.NewGuid(),
            TenantSharePercentage = 60, MonthlyRent = 900, Deposit = 900,
            DurationMonths = 12, StartDate = start, EndDate = start.AddMonths(12),
            AdvanceAtStart = true, AdvanceRentMonths = 1, Status = LeaseStatus.AwaitingServiceActivation,
            RentDeclarationId = Guid.NewGuid(), ContractType = "Informal", RequiresServiceActivation = true
        };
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

        async Task<string> SaveCardAsync(Guid userId)
        {
            var profile = new User { Id = userId, Name = "WeKaza sandbox", Email = $"{userId:N}@example.test" };
            users.Setup(u => u.GetProfileAsync(userId)).ReturnsAsync(profile);
            users.Setup(u => u.BindStripeCustomerAsync(userId, It.IsAny<string>()))
                .Callback<Guid, string>((_, customer) => profile.StripeCustomerId = customer)
                .Returns(Task.CompletedTask);
            var setup = await service.CreateSetupIntentAsync(userId);
            var confirmed = await new SetupIntentService().ConfirmAsync(setup.ClientSecret.Split("_secret_")[0],
                new SetupIntentConfirmOptions { PaymentMethod = "pm_card_visa", ReturnUrl = "https://example.test/return" });
            Assert.Equal("succeeded", confirmed.Status);
            Assert.Equal(profile.StripeCustomerId, confirmed.CustomerId);
            return (await service.SavePaymentMethodAsync(userId, confirmed.PaymentMethodId)).StripePaymentMethodId;
        }

        catalog.Setup(x => x.GetApplicationContextAsync(lease.ApplicationId)).ReturnsAsync(new ApplicationContext
        {
            Id = lease.ApplicationId, PropertyId = lease.PropertyId, TenantId = lease.TenantId,
            LandlordId = lease.LandlordId, ReservedTenantId = lease.TenantId,
            Status = (int)TrustRent.Shared.Models.ApplicationStatus.LeaseStartDateConfirmed,
            RentDeclarationId = lease.RentDeclarationId, Price = lease.MonthlyRent, HasOfficialContract = false,
            EnergyClass = "B", EnergyCertificateNumber = "SCE-123456", EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1)
        });
        users.Setup(x => x.GetProfileAsync(lease.LandlordId)).ReturnsAsync(
            new User { Id = lease.LandlordId, Email = "owner@example.test" });
        var offer = await service.GetServicePricingAsync(lease.Id, lease.LandlordId);
        await service.BeginActivationAsync(lease.Id, lease.LandlordId, offer.Version, offer.OfferHash!);
        var setupFee = await intents.ConfirmAsync(lease.ServiceIntentId!,
            new PaymentIntentConfirmOptions { PaymentMethod = "pm_card_visa" });
        Assert.Equal(6000L, setupFee.AmountReceived);
        Assert.Equal("eur", setupFee.Currency);
        Assert.Null(setupFee.TransferData);
        await service.ReconcileIntentAsync(setupFee.Id);
        activation.Verify(x => x.CompleteServiceActivationAsync(lease.Id, setupFee.Id), Times.Once);
        // Simulate completion of the separate acceptance workflow after verified payment.
        lease.ServicePaidAt = DateTime.UtcNow;
        lease.Status = LeaseStatus.AwaitingPayment;
        await db.SaveChangesAsync();

        var checkout = await service.CreateInitialPaymentAsync(lease.Id, lease.TenantId, null);
        var initial = await db.Payments.SingleAsync(p => p.LeaseId == lease.Id);
        var repeated = await service.CreateInitialPaymentAsync(lease.Id, lease.TenantId, null);
        Assert.Equal(checkout, repeated);
        await intents.CancelAsync(initial.StripePaymentIntentId);
        await service.HandlePaymentCanceledAsync(initial.StripePaymentIntentId);
        Assert.Equal(PaymentStatus.Failed, initial.Status);

        await service.CreateInitialPaymentAsync(lease.Id, lease.TenantId, null);
        var paid = await db.Payments.SingleAsync(p => p.LeaseId == lease.Id && p.Status == PaymentStatus.Pending);
        await Assert.ThrowsAsync<StripeException>(() => intents.ConfirmAsync(paid.StripePaymentIntentId,
            new PaymentIntentConfirmOptions { PaymentMethod = "pm_card_chargeDeclined", ReturnUrl = "https://example.test/return" }));
        await service.ReconcileIntentAsync(paid.StripePaymentIntentId);
        Assert.Equal(PaymentStatus.Failed, paid.Status);
        await service.CreateInitialPaymentAsync(lease.Id, lease.TenantId, null);
        Assert.Equal(2, await db.Payments.CountAsync(p => p.LeaseId == lease.Id));
        var card = await SaveCardAsync(lease.TenantId);
        await service.CreateInitialPaymentAsync(lease.Id, lease.TenantId, card);
        Assert.Equal(PaymentStatus.Succeeded, paid.Status);
        await service.HandlePaymentSucceededAsync(paid.StripePaymentIntentId);
        await service.HandlePaymentSucceededAsync(paid.StripePaymentIntentId);
        await VerifyAsync(paid.Id, 2700, 60, 0);
        await service.ReconcileIntentAsync(paid.StripePaymentIntentId);
        Assert.NotNull(paid.StripeTransferId);
        Assert.False(paid.RequiresReconciliation);
        lease.Status = LeaseStatus.Active;
        await db.SaveChangesAsync();
        Assert.Null(await service.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, start.AddMonths(1)));

        await SaveCardAsync(lease.CoTenantId.Value);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SavePaymentMethodAsync(lease.CoTenantId.Value, card));
        foreach (var (id, amount, fee, credit) in new[] {
            (lease.TenantId, 540m, 15m, 3m), (lease.CoTenantId.Value, 360m, 10m, 2m) })
        {
            var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, id, start.AddMonths(2));
            Assert.NotNull(result);
            await VerifyAsync(result.Id, amount, fee, credit);
            Assert.Null(await service.CreateMonthlyRentPaymentAsync(lease.Id, id, start.AddMonths(2), 1));
        }
        Assert.Equal(new ServicePricing.Balance(5, 0, 55), await ServicePricing.BalanceAsync(db, lease));

        foreach (var original in await db.Payments.Where(p => p.LeaseId == lease.Id && p.Type == PaymentType.MonthlyRent).ToListAsync())
        {
            var full = original.TenantId == lease.TenantId;
            var amount = full ? original.Amount : 60m;
            await service.RefundMonthlyRentPaymentAsync(original.Id, amount, lease.LandlordId);
            await service.ReconcileIntentAsync(original.StripePaymentIntentId);
            await service.ReconcileIntentAsync(original.StripePaymentIntentId);
            Assert.Equal(full ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded, original.Status);
            Assert.Equal(amount, original.TransferReversed);
            Assert.Equal(amount, original.RefundedAmount);
            Assert.Equal(full ? 15 : 0, original.FeeRefunded);
            Assert.False(original.RequiresReconciliation);
        }
        Assert.Equal(new ServicePricing.Balance(2, 0, 58), await ServicePricing.BalanceAsync(db, lease));
        // A later increase must leave the previous period's share unchanged.
        lease.MonthlyRent = 1000;
        db.RentIncreaseRequests.Add(new RentIncreaseRequest
        {
            LeaseId = lease.Id, RequestedById = lease.LandlordId, CurrentRent = 900, ProposedRent = 1000,
            EffectiveDate = start.AddMonths(4), ContestationDeadline = start.AddMonths(3),
            Applied = true, Status = "Applied"
        });
        await db.SaveChangesAsync();
        var changed = await service.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, start.AddMonths(4));
        await VerifyAsync(changed!.Id, 600, 15, 3);
        var prior = await service.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, start.AddMonths(3), 1, 540m);
        await VerifyAsync(prior!.Id, 540, 15, 3);
        lease.Status = LeaseStatus.TerminatedEarly;
        lease.EndDate = start.AddMonths(5);
        await db.SaveChangesAsync();
        var closed = await service.GetServicePricingAsync(lease.Id, lease.LandlordId);
        Assert.Equal((8m, 0m, 0m, 52m), (closed.Used, closed.Reserved, closed.Available, closed.UnusedAtClosure));
        Assert.False((await new ChargeService().GetAsync(setupFee.LatestChargeId)).Refunded);

        await service.RefundDepositAsync(lease.Id, 900m, lease.LandlordId);
        await service.ReconcileIntentAsync(paid.StripePaymentIntentId);
        Assert.Equal((900m, 0m, 900m), (paid.RefundedAmount, paid.FeeRefunded, paid.TransferReversed));
        Assert.False(paid.RequiresReconciliation);

        // A separate lease allocates its advance to the last month.
        var second = new Lease
        {
            Id = Guid.NewGuid(), ApplicationId = Guid.NewGuid(), PropertyId = lease.PropertyId,
            LandlordId = lease.LandlordId, TenantId = Guid.NewGuid(), MonthlyRent = 900,
            DurationMonths = 12, StartDate = start, EndDate = start.AddMonths(12),
            AdvanceAtStart = false, AdvanceRentMonths = 1, Status = LeaseStatus.AwaitingPayment
        };
        db.Leases.Add(second);
        await db.SaveChangesAsync();
        await service.CreateInitialPaymentAsync(second.Id, second.TenantId, null);
        var disputed = await db.Payments.SingleAsync(p => p.LeaseId == second.Id);
        await intents.ConfirmAsync(disputed.StripePaymentIntentId, new PaymentIntentConfirmOptions
        {
            PaymentMethod = "pm_card_createDisputeProductNotReceived", ReturnUrl = "https://example.test/return"
        });
        var charge = await VerifyAsync(disputed.Id, 1800, 60, 0);
        await service.ReconcileIntentAsync(disputed.StripePaymentIntentId);
        second.Status = LeaseStatus.Active;
        await db.SaveChangesAsync();
        Assert.Null(await service.CreateMonthlyRentPaymentAsync(second.Id, second.TenantId, start.AddMonths(11)));
        for (var i = 0; i < 12 && disputed.DisputeStatus == null; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            await service.ReconcileChargeAsync(charge.Id);
        }
        Assert.NotNull(disputed.DisputeStatus);
        Assert.Equal(1800, disputed.DisputedAmount);
        Assert.True(disputed.RequiresReconciliation);
        Assert.Equal(PaymentStatus.Succeeded, disputed.Status);
        Assert.Single(await db.Payments.Where(p => p.LeaseId == second.Id).ToListAsync());
    }
}
