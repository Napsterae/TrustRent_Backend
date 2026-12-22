using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Hangfire;
using Stripe;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Contracts.Models;

namespace TrustRent.Tests.Leasing;

public class StripePaymentServiceTests
{
    private readonly Mock<ILeaseAccessService> _leaseAccessMock;
    private readonly Mock<ILeaseActivationService> _leaseActivationMock;
    private readonly Mock<IStripeAccountService> _stripeAccountMock;
    private readonly Mock<INotificationService> _notificationMock;
    private readonly Mock<IBackgroundJobClient> _backgroundJobMock;

    public StripePaymentServiceTests()
    {
        _leaseAccessMock = new Mock<ILeaseAccessService>();
        _leaseActivationMock = new Mock<ILeaseActivationService>();
        _stripeAccountMock = new Mock<IStripeAccountService>();
        _notificationMock = new Mock<INotificationService>();
        _backgroundJobMock = new Mock<IBackgroundJobClient>();
    }

    private (StripePaymentService Service, LeasingDbContext Context) CreateService(int platformFee = 3000)
    {
        var options = new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new LeasingDbContext(options);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Stripe:SecretKey"] = "sk_test_fake",
                ["Stripe:PlatformFeePerMonth"] = platformFee.ToString()
            })
            .Build();

        var loggerMock = new Mock<ILogger<StripePaymentService>>();

        var service = new StripePaymentService(
            context,
            _leaseAccessMock.Object,
            _leaseActivationMock.Object,
            _stripeAccountMock.Object,
            _notificationMock.Object,
            config,
            loggerMock.Object,
            _backgroundJobMock.Object);

        return (service, context);
    }

    [Fact]
    public async Task EarlyExit_SeparatesUnusedDiscountFromAvailableCredit()
    {
        var (service, db) = CreateService();
        var lease = new Lease { Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), TenantId = Guid.NewGuid(),
            Status = TrustRent.Shared.Models.LeaseStatus.TerminatedEarly, DurationMonths = 12,
            RequiresServiceActivation = true, ServicePaidAt = DateTime.UtcNow.AddMonths(-4), AdvanceAtStart = true };
        db.Add(lease);
        db.Payments.Add(new Payment { Id = Guid.NewGuid(), LeaseId = lease.Id, Type = PaymentType.MonthlyRent,
            Status = PaymentStatus.Succeeded, ActivationDiscount = 5, StripePaymentIntentId = "pi_early" });
        await db.SaveChangesAsync();

        var quote = await service.GetServicePricingAsync(lease.Id, lease.LandlordId);
        Assert.Equal((5m, 0m, 55m), (quote.Used, quote.Available, quote.UnusedAtClosure));
        Assert.Single(db.Payments);
    }

    [Fact]
    public async Task ClosedManagement_SkipsScheduledAndTenantRetries()
    {
        var (service, db) = CreateService();
        using var context = db;
        var lease = new Lease { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(),
            Status = TrustRent.Shared.Models.LeaseStatus.ManagementEnded };
        db.Add(lease);
        await db.SaveChangesAsync();
        Assert.Null(await service.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, DateTime.UtcNow, 1));
        Assert.Null(await service.RetryMonthlyRentPaymentAsync(lease.Id, lease.TenantId));
        Assert.Empty(db.Payments);
        _stripeAccountMock.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(1, 0)]
    [InlineData(3, 30)]
    [InlineData(9, 45)]
    [InlineData(12, 60)]
    public async Task Activation_RequiresLandlordAndCurrentConsentAndVerifiedPlatformPayment(int months, int amount)
    {
        var (_, db) = CreateService();
        using var context = db;
        var lease = new Lease
        {
            Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), TenantId = Guid.NewGuid(),
            Status = TrustRent.Shared.Models.LeaseStatus.AwaitingServiceActivation, RequiresServiceActivation = true,
            RentDeclarationId = Guid.NewGuid(), ContractType = "Informal", DurationMonths = months,
            AdvanceAtStart = months > 0 ? true : null
        };
        db.Add(lease);
        await db.SaveChangesAsync();
        var catalog = new Mock<ICatalogAccessService>();
        var selection = new ApplicationContext
        {
            Id = lease.ApplicationId, PropertyId = lease.PropertyId, TenantId = lease.TenantId,
            LandlordId = lease.LandlordId, ReservedTenantId = lease.TenantId,
            Status = (int)TrustRent.Shared.Models.ApplicationStatus.LeaseStartDateConfirmed,
            RentDeclarationId = lease.RentDeclarationId, Price = lease.MonthlyRent, HasOfficialContract = false,
            EnergyClass = "B", EnergyCertificateNumber = "SCE-123456", EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1)
        };
        catalog.Setup(x => x.GetApplicationContextAsync(lease.ApplicationId)).ReturnsAsync(selection);
        var delivery = new Mock<TrustRent.Modules.Leasing.Storage.IDeliveryGate>();
        var activation = new Mock<ILeaseService>();
        var email = new Mock<IEmailService>();
        var users = new Mock<TrustRent.Modules.Identity.Contracts.Interfaces.IUserService>();
        users.Setup(x => x.GetProfileAsync(lease.LandlordId)).ReturnsAsync(new TrustRent.Modules.Identity.Models.User
            { Id = lease.LandlordId, Email = "owner@example.test" });
        var service = new TestableStripePaymentService(db, _leaseAccessMock.Object, _leaseActivationMock.Object,
            _stripeAccountMock.Object, _notificationMock.Object, new ConfigurationBuilder().Build(),
            Mock.Of<ILogger<StripePaymentService>>(), _backgroundJobMock.Object, emailService: email.Object,
            userService: users.Object, catalogAccess: catalog.Object, leaseService: activation.Object, delivery: delivery.Object);
        var offer = await service.GetServicePricingAsync(lease.Id, lease.LandlordId);
        var hash = offer.OfferHash!;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.BeginActivationAsync(lease.Id, lease.LandlordId, offer.Version, "stale"));
        var intent = new PaymentIntent { Id = "pi_activation", Status = "requires_payment_method", Currency = "eur" };
        var calls = 0;
        service.SetCreateFunc((options, request) =>
        {
            calls++;
            Assert.Equal(amount * 100L, options.Amount);
            Assert.Equal("eur", options.Currency);
            Assert.Null(options.TransferData);
            Assert.Null(options.ApplicationFeeAmount);
            Assert.Contains(lease.Id.ToString(), request.IdempotencyKey);
            intent.Metadata = options.Metadata;
            return Task.FromResult(intent);
        });
        service.SetGetResult(intent);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.BeginActivationAsync(lease.Id, lease.TenantId, ServicePricing.VersionFor(lease), hash));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.BeginActivationAsync(lease.Id, lease.LandlordId, "old", hash));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.BeginActivationAsync(lease.Id, lease.LandlordId, ServicePricing.VersionFor(lease), hash));
        Assert.Equal(0, calls);
        _stripeAccountMock.Setup(x => x.GetAccountForPropertyAsync(lease.PropertyId)).ReturnsAsync(
            new StripeAccountDto(Guid.NewGuid(), lease.LandlordId, lease.PropertyId, "acct_test", true, true, true, true, DateTime.UtcNow));
        Task Begin() => service.BeginActivationAsync(lease.Id, lease.LandlordId, offer.Version, hash);
        selection.ReservedTenantId = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(Begin);
        selection.ReservedTenantId = lease.TenantId;
        selection.Status = (int)TrustRent.Shared.Models.ApplicationStatus.Rejected;
        await Assert.ThrowsAsync<InvalidOperationException>(Begin);
        selection.Status = (int)TrustRent.Shared.Models.ApplicationStatus.LeaseStartDateConfirmed;
        var competing = new Lease { Id = Guid.NewGuid(), PropertyId = lease.PropertyId,
            ApplicationId = Guid.NewGuid(), Status = TrustRent.Shared.Models.LeaseStatus.AwaitingServiceActivation };
        db.Leases.Add(competing);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(Begin);
        competing.Status = TrustRent.Shared.Models.LeaseStatus.Cancelled;
        await db.SaveChangesAsync();
        delivery.Setup(x => x.RequireBeforeActivationAsync(lease.ApplicationId, lease.Id, default))
            .ThrowsAsync(new InvalidOperationException("Receipt missing"));
        Assert.Equal("Receipt missing", (await Assert.ThrowsAsync<InvalidOperationException>(Begin)).Message);
        Assert.Null(lease.ServiceAcceptedAt);
        Assert.Empty(db.ManagementDocuments);
        Assert.Equal(0, calls);
        delivery.Setup(x => x.RequireBeforeActivationAsync(lease.ApplicationId, lease.Id, default)).Returns(Task.CompletedTask);
        if (amount == 0)
        {
            email.SetupSequence(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<EmailSendOptions>())).ThrowsAsync(new IOException()).Returns(Task.CompletedTask);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.BeginActivationAsync(lease.Id, lease.LandlordId, ServicePricing.VersionFor(lease), hash));
            activation.VerifyNoOtherCalls();
            var pending = await db.ManagementDocuments.SingleAsync(d => d.LeaseId == lease.Id);
            Assert.Null(pending.SentAt);
            pending.RetryAt = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
            var result = await service.BeginActivationAsync(lease.Id, lease.LandlordId, ServicePricing.VersionFor(lease), hash);
            Assert.Equal("activated", result.Status);
            Assert.NotNull((await db.ManagementDocuments.SingleAsync()).SentAt);
            Assert.Equal(0, calls);
            Assert.NotNull(lease.ServiceAcceptedAt);
            Assert.Null(lease.ServicePaidAt);
            activation.Verify(x => x.CompleteServiceActivationAsync(lease.Id, null), Times.Once);
            return;
        }
        for (var i = 0; i < 2; i++)
            await service.BeginActivationAsync(lease.Id, lease.LandlordId, ServicePricing.VersionFor(lease), hash);
        Assert.Equal(1, calls);
        delivery.Setup(x => x.RequireBeforeActivationAsync(lease.ApplicationId, lease.Id, default))
            .ThrowsAsync(new InvalidOperationException("Replaced"));
        Assert.Equal("Replaced", (await Assert.ThrowsAsync<InvalidOperationException>(Begin)).Message);
        Assert.Equal(1, calls);
        Assert.NotNull(lease.ServiceAcceptedAt);
        var pricing = await service.GetServicePricingAsync(lease.Id, lease.LandlordId);
        Assert.Equal(lease.ServiceAcceptedAt, pricing.AcceptedAt);
        Assert.Contains(offer.OfferText!, pricing.Acceptance!.Body);
        Assert.Equal(ManagementDocument.Digest(pricing.Acceptance.Body), pricing.Acceptance.Hash);
        email.Verify(x => x.SendEmailAsync("owner@example.test", It.IsAny<string>(), It.Is<string>(body =>
            body.Contains(pricing.Acceptance.Hash)), It.Is<EmailSendOptions>(o => o.BypassUserNotificationPreferences)), Times.Once);
        lease.DurationMonths += 12;
        var archived = await service.GetServicePricingAsync(lease.Id, lease.LandlordId);
        Assert.Equal(pricing.Conditions, archived.Conditions);
        Assert.Equal(pricing.SetupFee, archived.SetupFee);
        lease.DurationMonths -= 12;
        Assert.Contains("sem desconto", pricing.Conditions);
        Assert.Equal(amount, pricing.SetupFee);
        Assert.Equal(5m, pricing.MonthlyDiscount);
        Assert.Equal(30m, pricing.MonthlyFee);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GetServicePricingAsync(lease.Id, lease.TenantId));
        Assert.False(await service.ConfirmActivationAsync(lease.Id, lease.LandlordId));
        intent.Status = "succeeded";
        intent.AmountReceived = 5999;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmActivationAsync(lease.Id, lease.LandlordId));
        activation.VerifyNoOtherCalls();
        intent.AmountReceived = amount * 100;
        if (months == 9)
        {
            lease.Status = TrustRent.Shared.Models.LeaseStatus.ManagementEnded;
            lease.ManagementEndedAt = DateTime.UtcNow;
            var withdrawn = ManagementDocument.Record(lease, DateTime.UtcNow);
            withdrawn.ReviewedAt = DateTime.UtcNow;
            db.Add(withdrawn);
            await db.SaveChangesAsync();
            await service.HandlePaymentSucceededAsync(intent.Id);
            Assert.NotNull(lease.ServicePaidAt);
            Assert.Null(withdrawn.ReviewedAt);
            Assert.Equal(TrustRent.Shared.Models.LeaseStatus.ManagementEnded, lease.Status);
            activation.VerifyNoOtherCalls();
            return;
        }
        await service.HandlePaymentSucceededAsync(intent.Id);
        activation.Verify(x => x.CompleteServiceActivationAsync(lease.Id, intent.Id), Times.Once);
        Assert.Empty(db.Payments);
    }

    [Fact]
    public async Task Credit_ExcludesInitialAndAdvanceRent_ReservesOnlyOnceAndCapsAtSixty()
    {
        var (_, db) = CreateService();
        using var context = db;
        var month = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var lease = new Lease { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), ServicePaidAt = month };
        Payment Entry(int index, PaymentStatus status) => new()
        {
            LeaseId = lease.Id, TenantId = lease.TenantId, StripePaymentIntentId = $"pi_credit_{index}",
            Type = PaymentType.MonthlyRent, BillingMonth = DateOnly.FromDateTime(month.AddMonths(index)),
            ActivationDiscount = 5, CreatedAt = month.AddMonths(index), Status = status
        };
        var initial = Entry(-1, PaymentStatus.Succeeded);
        initial.Type = PaymentType.InitialPayment;
        initial.AdvanceRentAmount = 1600;
        initial.DepositAmount = 800;
        db.AddRange(initial, Entry(-2, PaymentStatus.Failed), Entry(-3, PaymentStatus.Refunded));
        await db.SaveChangesAsync();
        Assert.Equal(new ServicePricing.Balance(0, 0, 60), await ServicePricing.BalanceAsync(db, lease));
        lease.CoTenantId = Guid.NewGuid();
        lease.TenantSharePercentage = 33.3m;
        Assert.Equal(1.67m, await ServicePricing.ReserveMonthlyAsync(db, lease, lease.TenantId, month));
        Assert.Equal(3.33m, await ServicePricing.ReserveMonthlyAsync(db, lease, lease.CoTenantId.Value, month));
        lease.CoTenantId = null;
        for (var i = 0; i < 12; i++)
        {
            Assert.Equal(5m, await ServicePricing.ReserveMonthlyAsync(db, lease, lease.TenantId, month.AddMonths(i)));
            var row = Entry(i, PaymentStatus.Processing);
            db.Add(row);
            await db.SaveChangesAsync();
            Assert.Equal(0m, await ServicePricing.ReserveMonthlyAsync(db, lease, lease.TenantId, month.AddMonths(i)));
            Assert.Equal(5m, (await ServicePricing.BalanceAsync(db, lease)).Reserved);
            row.Status = PaymentStatus.Succeeded;
            await db.SaveChangesAsync();
        }
        Assert.Equal(0m, await ServicePricing.ReserveMonthlyAsync(db, lease, lease.TenantId, month.AddMonths(12)));
        Assert.Equal(new ServicePricing.Balance(60, 0, 0), await ServicePricing.BalanceAsync(db, lease));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HeldRent_SkipsAutomaticAttemptsAndRequiresExactVoluntaryPayment(bool activated)
    {
        var (_, context) = CreateService();
        using var db = context;
        var today = LeaseDecisionPolicy.Today;
        var due = today.AddDays(1 - today.Day);
        var lease = new Lease
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), PropertyId = Guid.NewGuid(), LandlordId = Guid.NewGuid(),
            ServicePaidAt = activated ? due.AddYears(-1) : null, StartDate = due.AddYears(-1), EndDate = due.AddYears(1), MonthlyRent = 800m,
            Status = TrustRent.Shared.Models.LeaseStatus.Active
        };
        var item = new LeaseDispute { LeaseId = lease.Id, HoldFrom = due };
        db.AddRange(lease, item, new TenantPaymentMethod
        {
            Id = Guid.NewGuid(), UserId = lease.TenantId, IsDefault = true, StripePaymentMethodId = "pm_test"
        });
        await db.SaveChangesAsync();
        var user = new Mock<TrustRent.Modules.Identity.Contracts.Interfaces.IUserService>();
        user.Setup(x => x.GetProfileAsync(lease.TenantId)).ReturnsAsync(new TrustRent.Modules.Identity.Models.User
            { Id = lease.TenantId, StripeCustomerId = "cus_test" });
        _stripeAccountMock.Setup(x => x.GetAccountForPropertyAsync(lease.PropertyId)).ReturnsAsync(
            new StripeAccountDto(Guid.NewGuid(), lease.LandlordId, lease.PropertyId, "acct_test", true, true, true, true, DateTime.UtcNow));
        _leaseAccessMock.Setup(x => x.GetLeaseAccessContextAsync(lease.Id)).ReturnsAsync(
            new LeaseAccessContext { LeaseId = lease.Id, LandlordId = lease.LandlordId });
        var service = new TestableStripePaymentService(db, _leaseAccessMock.Object, _leaseActivationMock.Object,
            _stripeAccountMock.Object, _notificationMock.Object, new ConfigurationBuilder().Build(),
            Mock.Of<ILogger<StripePaymentService>>(), _backgroundJobMock.Object, userService: user.Object);
        var calls = 0;
        service.SetCreateFunc((options, key) =>
        {
            calls++;
            Assert.Equal(80000L, options.Amount);
            Assert.Equal(activated ? 2500L : 3000L, options.ApplicationFeeAmount);
            Assert.EndsWith("_voluntary", key.IdempotencyKey);
            return Task.FromResult(new PaymentIntent { Id = "pi_voluntary", Status = "processing",
                Currency = options.Currency, Amount = options.Amount!.Value, Metadata = options.Metadata });
        });

        Assert.Null(await service.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, due));
        Assert.Null(await service.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, due, 2, 800m));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RefundDepositAsync(lease.Id, 100m, lease.LandlordId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PayHeldRentAsync(lease.Id, lease.TenantId, due, 799m));
        Assert.Equal(0, calls);
        Assert.NotNull(await service.PayHeldRentAsync(lease.Id, lease.TenantId, due, 800m));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PayHeldRentAsync(lease.Id, lease.TenantId, due, 800m));
        await service.HandlePaymentFailedAsync("pi_voluntary", "declined");
        Assert.Empty(_backgroundJobMock.Invocations);
        Assert.Equal(1, calls);
        // A replay of the failed confirmation cannot charge again. A new offer requires fresh consent.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PayHeldRentAsync(lease.Id, lease.TenantId, due, 800m));
        var refreshed = Assert.Single(await RentDisputePolicy.OffersAsync(db, lease, lease.TenantId, today));
        Assert.Equal(1, refreshed.PreviousAttempts);
        var row = await db.Payments.SingleAsync();
        row.IdempotencyKey = $"rent_{lease.Id}_{lease.TenantId}_{due:yyyy-MM}";
        row.Status = PaymentStatus.Processing;
        await db.SaveChangesAsync();
        await service.HandlePaymentFailedAsync("pi_voluntary", "declined");
        Assert.Empty(_backgroundJobMock.Invocations);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RetryMonthlyRentPaymentAsync(lease.Id, lease.TenantId));
        Assert.True(Assert.Single(await service.GetPaymentsByLeaseAsync(lease.Id, lease.LandlordId)).CollectionHeld);
    }

    // --- GetInitialPaymentBreakdownAsync ---

    [Fact]
    public async Task GetInitialPaymentBreakdownAsync_ValidLease_ReturnsCorrectBreakdown()
    {
        var leaseId = Guid.NewGuid();
        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(leaseId)).ReturnsAsync(new LeaseAccessContext
        {
            LeaseId = leaseId,
            MonthlyRent = 800m,
            AdvanceRentMonths = 2,
            Deposit = 1600m,
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            LeaseStatus = "AwaitingPayment"
        });

        var (service, context) = CreateService(platformFee: 3000); // 30€ per month

        var landlordId = (await _leaseAccessMock.Object.GetLeaseAccessContextAsync(leaseId))!.LandlordId;
        var result = await service.GetInitialPaymentBreakdownAsync(leaseId, landlordId);

        Assert.Equal(800m, result.MonthlyRent);
        Assert.Equal(1600m, result.AdvanceRent); // 800 * 2
        Assert.Equal(2, result.AdvanceRentMonths);
        Assert.Equal(1600m, result.Deposit);
        Assert.Equal(4000m, result.Total); // 800 + 1600 + 1600
        Assert.Equal(90m, result.PlatformFee); // 30 * (1 + 2) = 90
        Assert.Equal(3910m, result.LandlordReceives); // 4000 - 90

        context.Dispose();
    }

    [Fact]
    public async Task GetInitialPaymentBreakdownAsync_TenantRole_HidesFeeFields()
    {
        var leaseId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(leaseId)).ReturnsAsync(new LeaseAccessContext
        {
            LeaseId = leaseId,
            MonthlyRent = 800m,
            AdvanceRentMonths = 2,
            Deposit = 1600m,
            TenantId = tenantId,
            LandlordId = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            LeaseStatus = "AwaitingPayment"
        });

        var (service, context) = CreateService(platformFee: 3000);

        var result = await service.GetInitialPaymentBreakdownAsync(leaseId, tenantId);

        // Tenants must not see the platform fee or the landlord net.
        Assert.Null(result.PlatformFee);
        Assert.Null(result.LandlordReceives);
        // But the amounts they are charged remain visible.
        Assert.Equal(800m, result.MonthlyRent);
        Assert.Equal(1600m, result.AdvanceRent);
        Assert.Equal(1600m, result.Deposit);
        Assert.Equal(4000m, result.Total);

        var attempt = new Payment { Id = Guid.NewGuid(), LeaseId = leaseId, TenantId = tenantId,
            Amount = 4000, Type = PaymentType.InitialPayment, Status = PaymentStatus.Processing };
        context.Payments.Add(attempt);
        await context.SaveChangesAsync();
        var resumed = await service.GetInitialPaymentBreakdownAsync(leaseId, tenantId);
        Assert.Equal(attempt.Id, resumed.ExistingInitialPaymentId);
        Assert.False(resumed.NeedsReview);
        attempt.RequiresReconciliation = true;
        await context.SaveChangesAsync();
        Assert.True((await service.GetInitialPaymentBreakdownAsync(leaseId, tenantId)).NeedsReview);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateInitialPaymentAsync(leaseId, tenantId, null));

        context.Dispose();
    }

    [Fact]
    public async Task GetInitialPaymentBreakdownAsync_NonLeaseParty_ThrowsUnauthorized()
    {
        var leaseId = Guid.NewGuid();
        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(leaseId)).ReturnsAsync(new LeaseAccessContext
        {
            LeaseId = leaseId,
            MonthlyRent = 800m,
            AdvanceRentMonths = 0,
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            LeaseStatus = "AwaitingPayment"
        });

        var (service, context) = CreateService();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => service.GetInitialPaymentBreakdownAsync(leaseId, Guid.NewGuid()));

        context.Dispose();
    }

    [Fact]
    public async Task GetInitialPaymentBreakdownAsync_NoDeposit_CalculatesCorrectly()
    {
        var leaseId = Guid.NewGuid();
        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(leaseId)).ReturnsAsync(new LeaseAccessContext
        {
            LeaseId = leaseId,
            MonthlyRent = 500m,
            AdvanceRentMonths = 0,
            Deposit = null,
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            LeaseStatus = "AwaitingPayment"
        });

        var (service, context) = CreateService(platformFee: 3000);

        var landlordId = (await _leaseAccessMock.Object.GetLeaseAccessContextAsync(leaseId))!.LandlordId;
        var result = await service.GetInitialPaymentBreakdownAsync(leaseId, landlordId);

        Assert.Equal(500m, result.MonthlyRent);
        Assert.Equal(0m, result.AdvanceRent);
        Assert.Equal(0m, result.Deposit);
        Assert.Equal(500m, result.Total);
        Assert.Equal(30m, result.PlatformFee); // 30 * 1 = 30
        Assert.Equal(470m, result.LandlordReceives);

        context.Dispose();
    }

    [Fact]
    public async Task GetInitialPaymentBreakdownAsync_LeaseNotFound_ThrowsException()
    {
        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(It.IsAny<Guid>())).ReturnsAsync((LeaseAccessContext?)null);

        var (service, context) = CreateService();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.GetInitialPaymentBreakdownAsync(Guid.NewGuid(), Guid.NewGuid()));

        context.Dispose();
    }

    // --- CreateInitialPaymentAsync ---

    [Fact]
    public async Task CreateInitialPaymentAsync_UsesAutomaticPaymentMethods_NotHardcodedTypeList()
    {
        var leaseId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();

        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(leaseId)).ReturnsAsync(new LeaseAccessContext
        {
            LeaseId = leaseId,
            MonthlyRent = 800m,
            AdvanceRentMonths = 1,
            Deposit = 800m,
            TenantId = tenantId,
            LandlordId = landlordId,
            PropertyId = propertyId,
            LeaseStatus = "AwaitingPayment"
        });

        var account = new StripeAccountDto(Guid.NewGuid(), landlordId, propertyId, "acct_test",
            IsOnboardingComplete: true, ChargesEnabled: true, PayoutsEnabled: true, IsDefault: true, DateTime.UtcNow);
        _stripeAccountMock.Setup(s => s.GetAccountForPropertyAsync(propertyId)).ReturnsAsync(account);
        _stripeAccountMock.Setup(s => s.GetDefaultAccountAsync(landlordId)).ReturnsAsync(account);

        var options = new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new LeasingDbContext(options);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Stripe:SecretKey"] = "sk_test_fake",
                ["Stripe:PlatformFeePerMonth"] = "3000"
            })
            .Build();

        context.Leases.Add(new Lease
        {
            Id = leaseId, TenantId = tenantId, LandlordId = landlordId,
            StartDate = new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc),
            DurationMonths = 12, AdvanceAtStart = true, AdvanceRentMonths = 1
        });
        await context.SaveChangesAsync();
        PaymentIntentCreateOptions? captured = null;
        var service = new TestableStripePaymentService(
            context,
            _leaseAccessMock.Object,
            _leaseActivationMock.Object,
            _stripeAccountMock.Object,
            _notificationMock.Object,
            config,
            new Mock<ILogger<StripePaymentService>>().Object,
            _backgroundJobMock.Object);
        service.SetCreateFunc((piOptions, _) =>
        {
            captured = piOptions;
            return Task.FromResult(new PaymentIntent
            {
                Id = "pi_test_initial",
                ClientSecret = "pi_test_secret",
                Status = "requires_payment_method",
                Amount = piOptions.Amount ?? 0,
                Currency = piOptions.Currency,
                Metadata = piOptions.Metadata
            });
        });

        var result = await service.CreateInitialPaymentAsync(leaseId, tenantId, paymentMethodId: null);

        var stored = Assert.Single(context.Payments);
        Assert.Equal(new DateOnly(2026, 1, 1), stored.BillingMonth);
        Assert.Equal(new DateOnly(2026, 1, 31), stored.RentDueOn);
        Assert.Equal(new DateOnly(2026, 2, 1), stored.FirstAdvanceMonth);
        Assert.Equal(1, stored.AdvanceMonths);
        Assert.NotNull(captured);
        // Regression: the hardcoded list ("card","mbway","multibanco","revolut_pay") was
        // serialized by Stripe.net as indexed params, and Stripe rejects "mbway" in that form
        // even when activated. Stripe's recommended pattern is automatic payment methods.
        Assert.True(captured!.AutomaticPaymentMethods?.Enabled,
            "Initial PaymentIntent must enable AutomaticPaymentMethods so Stripe resolves the enabled types from the account.");
        Assert.Null(captured.PaymentMethodTypes);
        Assert.NotNull(result.ClientSecret);

        context.Dispose();
    }

    // --- GetPaymentByIdAsync ---

    [Fact]
    public async Task GetPaymentByIdAsync_ExistingPayment_CorrectUser_ReturnsPayment()
    {
        var (service, context) = CreateService();
        var tenantId = Guid.NewGuid();
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = Guid.NewGuid(),
            TenantId = tenantId,
            LandlordId = Guid.NewGuid(),
            Type = PaymentType.InitialPayment,
            Amount = 1000m,
            PlatformFee = 30m,
            LandlordAmount = 970m,
            RentAmount = 500m,
            DepositAmount = 500m,
            Currency = "eur",
            Status = PaymentStatus.Succeeded
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        var result = await service.GetPaymentByIdAsync(payment.Id, tenantId);

        Assert.NotNull(result);
        Assert.Equal(payment.Id, result!.Id);
        Assert.Equal(1000m, result.Amount);
        // Tenant callers must not see the platform fee / landlord net.
        Assert.Null(result.PlatformFee);
        Assert.Null(result.LandlordAmount);

        context.Dispose();
    }

    [Fact]
    public async Task GetPaymentByIdAsync_LandlordRole_SeesPlatformFeeFields()
    {
        var (service, context) = CreateService();
        var landlordId = Guid.NewGuid();
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = landlordId,
            Type = PaymentType.InitialPayment,
            Amount = 1000m,
            PlatformFee = 30m,
            LandlordAmount = 970m,
            RentAmount = 500m,
            DepositAmount = 500m,
            Currency = "eur",
            Status = PaymentStatus.Succeeded
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        var result = await service.GetPaymentByIdAsync(payment.Id, landlordId);

        Assert.NotNull(result);
        // Landlords keep seeing fee + net.
        Assert.Equal(30m, result!.PlatformFee);
        Assert.Equal(970m, result.LandlordAmount);

        context.Dispose();
    }

    [Fact]
    public async Task GetPaymentByIdAsync_WrongUser_ThrowsUnauthorized()
    {
        var (service, context) = CreateService();
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            Type = PaymentType.InitialPayment,
            Amount = 1000m,
            PlatformFee = 30m,
            LandlordAmount = 970m,
            RentAmount = 500m,
            Currency = "eur",
            Status = PaymentStatus.Succeeded
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => service.GetPaymentByIdAsync(payment.Id, Guid.NewGuid()));

        context.Dispose();
    }

    [Fact]
    public async Task SplitLease_ListKeepsPaymentAttemptsPrivateToPayerAndLandlord()
    {
        var (service, context) = CreateService();
        using var db = context;
        var lease = new Lease { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), CoTenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(), TenantSharePercentage = 50m };
        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(lease.Id)).ReturnsAsync(new LeaseAccessContext
            { LeaseId = lease.Id, TenantId = lease.TenantId, LandlordId = lease.LandlordId });
        var paid = new Payment { Id = Guid.NewGuid(), TenantId = lease.TenantId, LeaseId = lease.Id,
            LandlordId = lease.LandlordId, Type = PaymentType.MonthlyRent, Status = PaymentStatus.Succeeded };
        var failed = new Payment { Id = Guid.NewGuid(), TenantId = lease.CoTenantId.Value, LeaseId = lease.Id,
            LandlordId = lease.LandlordId, Type = PaymentType.MonthlyRent, Status = PaymentStatus.Failed };
        db.AddRange(lease, paid, failed);
        await db.SaveChangesAsync();
        Assert.Equal(paid.Id, Assert.Single(await service.GetPaymentsByLeaseAsync(lease.Id, paid.TenantId)).Id);
        Assert.Equal(failed.Id, Assert.Single(await service.GetPaymentsByLeaseAsync(lease.Id, failed.TenantId)).Id);
        Assert.Equal(2, (await service.GetPaymentsByLeaseAsync(lease.Id, lease.LandlordId)).Count());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GetPaymentByIdAsync(failed.Id, paid.TenantId));
    }

    // --- GetPaymentsByLeaseAsync ---

    [Fact]
    public async Task GetPaymentsByLeaseAsync_MultiplePayments_ReturnsAll()
    {
        var leaseId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();

        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(leaseId)).ReturnsAsync(new LeaseAccessContext
        {
            LeaseId = leaseId,
            TenantId = tenantId,
            LandlordId = landlordId,
            PropertyId = Guid.NewGuid(),
            MonthlyRent = 800m,
            AdvanceRentMonths = 0,
            LeaseStatus = "Active"
        });

        var (service, context) = CreateService();

        context.Payments.AddRange(
            new Payment
            {
                Id = Guid.NewGuid(), LeaseId = leaseId, TenantId = tenantId, LandlordId = landlordId,
                Type = PaymentType.InitialPayment, Amount = 2000m, PlatformFee = 60m, LandlordAmount = 1940m,
                RentAmount = 800m, DepositAmount = 1200m, Currency = "eur", Status = PaymentStatus.Succeeded
            },
            new Payment
            {
                Id = Guid.NewGuid(), LeaseId = leaseId, TenantId = tenantId, LandlordId = landlordId,
                Type = PaymentType.MonthlyRent, Amount = 800m, PlatformFee = 30m, LandlordAmount = 770m,
                RentAmount = 800m, Currency = "eur", Status = PaymentStatus.Succeeded
            }
        );
        await context.SaveChangesAsync();

        var result = await service.GetPaymentsByLeaseAsync(leaseId, tenantId);

        Assert.Equal(2, result.Count());
        // Tenant callers must not see the platform fee / landlord net.
        Assert.All(result, p => Assert.Null(p.PlatformFee));
        Assert.All(result, p => Assert.Null(p.LandlordAmount));

        context.Dispose();
    }

    [Fact]
    public async Task GetPaymentsByLeaseAsync_LandlordRole_SeesPlatformFeeFields()
    {
        var leaseId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();

        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(leaseId)).ReturnsAsync(new LeaseAccessContext
        {
            LeaseId = leaseId,
            TenantId = tenantId,
            LandlordId = landlordId,
            PropertyId = Guid.NewGuid(),
            MonthlyRent = 800m,
            AdvanceRentMonths = 0,
            LeaseStatus = "Active"
        });

        var (service, context) = CreateService();

        context.Payments.Add(
            new Payment
            {
                Id = Guid.NewGuid(), LeaseId = leaseId, TenantId = tenantId, LandlordId = landlordId,
                Type = PaymentType.MonthlyRent, Amount = 800m, PlatformFee = 30m, LandlordAmount = 770m,
                RentAmount = 800m, Currency = "eur", Status = PaymentStatus.Succeeded
            });
        await context.SaveChangesAsync();

        var result = await service.GetPaymentsByLeaseAsync(leaseId, landlordId);

        var payment = Assert.Single(result);
        // Landlords keep seeing fee + net.
        Assert.Equal(30m, payment.PlatformFee);
        Assert.Equal(770m, payment.LandlordAmount);

        context.Dispose();
    }

    // --- HandlePaymentSucceededAsync ---

    [Fact]
    public async Task HandlePaymentSucceededAsync_ExistingPayment_UpdatesStatus()
    {
        var (service, context) = CreateService();
        var leaseId = Guid.NewGuid();
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = leaseId,
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            StripePaymentIntentId = "pi_test_123",
            Type = PaymentType.InitialPayment,
            Amount = 1000m,
            PlatformFee = 30m,
            LandlordAmount = 970m,
            RentAmount = 1000m,
            Currency = "eur",
            Status = PaymentStatus.Processing
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        await service.HandlePaymentSucceededAsync("pi_test_123");

        var updated = await context.Payments.FindAsync(payment.Id);
        Assert.Equal(PaymentStatus.Succeeded, updated!.Status);
        Assert.NotNull(updated.PaidAt);

        _leaseActivationMock.Verify(l => l.ActivateLeaseAfterPaymentAsync(leaseId), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid?>()), Times.Never);

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentSucceededAsync_MonthlyRent_NotifiesTenantAndLandlord()
    {
        var (service, context) = CreateService();
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        context.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = leaseId,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = "pi_monthly_ok",
            Type = PaymentType.MonthlyRent,
            Amount = 800m,
            PlatformFee = 30m,
            LandlordAmount = 770m,
            RentAmount = 800m,
            Currency = "eur",
            Status = PaymentStatus.Processing
        });
        await context.SaveChangesAsync();

        await service.HandlePaymentSucceededAsync("pi_monthly_ok");

        _notificationMock.Verify(n => n.SendNotificationAsync(tenantId, "payment", It.Is<string>(s => s.Contains("renda mensal")), It.Is<Guid>(g => g != leaseId)), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(landlordId, "payment", It.Is<string>(s => s.Contains("renda mensal")), It.Is<Guid>(g => g != leaseId)), Times.Once);

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentFailedAsync_ExistingPayment_UpdatesStatusAndReason()
    {
        var (service, context) = CreateService();
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            StripePaymentIntentId = "pi_fail_456",
            Type = PaymentType.InitialPayment,
            Amount = 1000m,
            PlatformFee = 30m,
            LandlordAmount = 970m,
            RentAmount = 1000m,
            Currency = "eur",
            Status = PaymentStatus.Processing
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        await service.HandlePaymentFailedAsync("pi_fail_456", "Card declined");

        var updated = await context.Payments.FindAsync(payment.Id);
        Assert.Equal(PaymentStatus.Failed, updated!.Status);
        Assert.Equal("Card declined", updated.FailureReason);

        _notificationMock.Verify(n => n.SendNotificationAsync(payment.TenantId, "payment", It.Is<string>(s => s.Contains("não foi concluído") || s.Contains("falhou")), payment.Id), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(payment.LandlordId, "payment", It.Is<string>(s => s.Contains("falhou")), payment.Id), Times.Once);

        context.Dispose();
    }
}
