using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Hangfire;
using Stripe;
using Docnet.Core;
using Docnet.Core.Models;
using System.Linq.Expressions;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Contracts.Models;
using TrustRent.Shared.Models;
using TrustRent.Modules.Leasing.Services;

namespace TrustRent.Tests.Leasing;

public class MonthlyRentCollectionTests
{
    private readonly Mock<ILeaseAccessService> _leaseAccessMock;
    private readonly Mock<ILeaseActivationService> _leaseActivationMock;
    private readonly Mock<IStripeAccountService> _stripeAccountMock;
    private readonly Mock<INotificationService> _notificationMock;
    private readonly Mock<IBackgroundJobClient> _backgroundJobMock;
    private readonly Mock<IUserService> _userServiceMock;

    public MonthlyRentCollectionTests()
    {
        _leaseAccessMock = new Mock<ILeaseAccessService>();
        _leaseActivationMock = new Mock<ILeaseActivationService>();
        _stripeAccountMock = new Mock<IStripeAccountService>();
        _notificationMock = new Mock<INotificationService>();
        _backgroundJobMock = new Mock<IBackgroundJobClient>();
        _userServiceMock = new Mock<IUserService>();
    }

    private (TestableStripePaymentService Service, LeasingDbContext Context) CreateTestableService()
    {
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

        var loggerMock = new Mock<ILogger<TrustRent.Modules.Leasing.Services.StripePaymentService>>();

        var service = new TestableStripePaymentService(
            context,
            _leaseAccessMock.Object,
            _leaseActivationMock.Object,
            _stripeAccountMock.Object,
            _notificationMock.Object,
            config,
            loggerMock.Object,
            _backgroundJobMock.Object,
            userService: _userServiceMock.Object);

        return (service, context);
    }

    [Theory]
    [InlineData(PaymentStatus.Refunded)]
    [InlineData(PaymentStatus.PartiallyRefunded)]
    [InlineData(PaymentStatus.Pending)]
    [InlineData(PaymentStatus.Processing)]
    public async Task Retry_DoesNotRecollectReversedOrOutstandingShares(PaymentStatus status)
    {
        var (service, db) = CreateTestableService();
        var lease = CreateTestLease();
        db.Leases.Add(lease);
        db.Payments.Add(CreateTestPayment(lease.Id, lease.TenantId, lease.LandlordId, status));
        await db.SaveChangesAsync();
        service.SetGetException(new StripeException());
        await service.RetryMonthlyRentPaymentAsync(lease.Id, lease.TenantId);
        await service.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, DateTime.UtcNow, 2);
        Assert.Equal(status, (await db.Payments.SingleAsync()).Status);
    }

    [Fact]
    public async Task Collection_RejectsStaleShareAndDoesNotChargeZeroPayer()
    {
        var (service, db) = CreateTestableService();
        var lease = CreateTestLease();
        lease.CoTenantId = Guid.NewGuid();
        lease.TenantSharePercentage = 0;
        db.Leases.Add(lease);
        await db.SaveChangesAsync();
        Assert.Null(await service.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, DateTime.UtcNow));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateMonthlyRentPaymentAsync(
            lease.Id, lease.CoTenantId.Value, DateTime.UtcNow, 1, 425));
        Assert.Empty(db.Payments);
    }

    private static Charge Collected(Payment p) => new()
    {
        Id = "ch_sandbox", PaymentIntentId = p.StripePaymentIntentId, Amount = 85000, AmountCaptured = 85000,
        Currency = "eur", ApplicationFeeAmount = 3000, Paid = true,
        Transfer = new Transfer { Id = "tr_sandbox", Amount = 85000 },
        ApplicationFee = new ApplicationFee { Id = "fee_sandbox", Amount = 3000 }
    };

    [Fact]
    public async Task CompletedExit_ProtectsTheFinalMonthButAllowsAnEarlierRefund()
    {
        var (service, context) = CreateTestableService();
        using var db = context;
        var lease = CreateTestLease();
        var original = CreateTestPayment(lease.Id, lease.TenantId, lease.LandlordId, PaymentStatus.Succeeded);
        var first = new DateOnly(2026, 6, 15);
        var period = new ExitRentPeriod(first, first.AddMonths(1).AddDays(-1), 1, 30);
        var quote = new ExitRentQuote("Prorate", 1, first, period, 850, 28.33m, 0, 0, 0, 28.33m, 0);
        var exit = new MutualExit { LeaseId = lease.Id, State = "Completed",
            QuoteJson = System.Text.Json.JsonSerializer.Serialize(quote) };
        original.BillingMonth = new DateOnly(2026, 6, 1);
        db.AddRange(lease, exit, original);
        await db.SaveChangesAsync();
        Task RefundRent() => service.RefundMonthlyRentPaymentAsync(original.Id, 100, lease.LandlordId);
        await Assert.ThrowsAsync<InvalidOperationException>(RefundRent);
        Assert.Empty(service.CapturedRefundOptions);
        original.BillingMonth = original.BillingMonth.Value.AddMonths(-1);
        await db.SaveChangesAsync();
        service.SetRefundResult(new Refund { Id = "re_prior", Amount = 10000, Currency = "eur",
            Status = "succeeded", PaymentIntentId = original.StripePaymentIntentId });
        await RefundRent();
        Assert.Single(service.CapturedRefundOptions);
    }

    [Fact]
    public async Task MonthlyRefund_WaitsForProviderAndReplaysCumulativeAdjustmentsOnce()
    {
        var (service, db) = CreateTestableService();
        var original = CreateTestPayment(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), PaymentStatus.Succeeded);
        db.Payments.Add(original);
        await db.SaveChangesAsync();
        var refund = new Refund { Id = "re_one", Amount = 14000, Currency = "eur", Status = "pending",
            PaymentIntentId = original.StripePaymentIntentId };
        service.SetRefundResult(refund);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RefundMonthlyRentPaymentAsync(original.Id, 140, original.LandlordId));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RefundMonthlyRentPaymentAsync(original.Id, 140, original.LandlordId));
        Assert.Single(service.CapturedRefundOptions);
        var row = await db.Payments.SingleAsync(p => p.Type == PaymentType.MonthlyRentRefund);
        Assert.Equal(PaymentStatus.Processing, row.Status);
        Assert.Null(row.PaidAt);
        Assert.Equal(PaymentStatus.Succeeded, original.Status);

        var charge = service.ChargeResult = Collected(original);
        charge.BalanceTransaction = new BalanceTransaction { Currency = "eur", Amount = charge.Amount,
            Fee = 310, Net = charge.Amount - 310 };
        charge.Transfer.AmountReversed = 14000;
        refund.Status = "succeeded";
        refund.Created = DateTime.UtcNow;
        service.Refunds.Add(refund);
        await service.ReconcileChargeAsync(charge.Id);
        await service.ReconcileChargeAsync(charge.Id);
        Assert.Equal(PaymentStatus.PartiallyRefunded, original.Status);
        Assert.Equal(140, original.RefundedAmount);
        Assert.Equal(3.10m, original.ProcessorCost);
        charge.BalanceTransaction.Currency = "usd";
        Assert.False(original.RequiresReconciliation);
        Assert.NotNull(row.PaidAt);
        service.Refunds.Add(new Refund { Id = "re_dashboard", Amount = 71000, Currency = "eur",
            Status = "succeeded", PaymentIntentId = original.StripePaymentIntentId });
        await service.ReconcileChargeAsync(charge.Id);
        Assert.Equal(PaymentStatus.Refunded, original.Status);
        Assert.True(original.RequiresReconciliation);
        Assert.Equal(850, original.RefundedAmount);
        Assert.Null(original.ProcessorCost);
        Assert.Equal(2, db.Payments.Count());
    }

    [Fact]
    public async Task Chargeback_IsSeparateFromRentAndUsesCurrentProviderStateOnReplay()
    {
        var (service, db) = CreateTestableService();
        var original = CreateTestPayment(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), PaymentStatus.Succeeded);
        db.Payments.Add(original);
        await db.SaveChangesAsync();
        var charge = service.ChargeResult = Collected(original);
        charge.Created = DateTime.UtcNow.AddDays(-4);
        charge.Disputed = true;
        var dispute = new Dispute { ChargeId = charge.Id, Amount = 20000, Currency = "eur", Status = "needs_response",
            BalanceTransactions = new() { new BalanceTransaction { Currency = "eur", Net = -21500 } } };
        service.Disputes.Add(dispute);
        var reference = StripePaymentEvents.Reference(dispute);
        await StripePaymentEvents.DispatchAsync("charge.dispute.created", reference, service, _stripeAccountMock.Object);
        Assert.Equal(charge.Created, original.InitiatedAt);
        Assert.Equal((200m, 215m, true), (original.DisputedAmount, original.DisputeDebits, original.RequiresReconciliation));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RefundMonthlyRentPaymentAsync(original.Id, 200, original.LandlordId));
        dispute.Status = "won";
        dispute.BalanceTransactions.Add(new BalanceTransaction { Currency = "eur", Net = 21500 });
        await StripePaymentEvents.DispatchAsync("charge.dispute.created", reference, service, _stripeAccountMock.Object);
        Assert.Equal((0m, 0m, false), (original.DisputedAmount, original.DisputeDebits, original.RequiresReconciliation));
        Assert.Equal(PaymentStatus.Succeeded, original.Status);
        Assert.Single(db.Payments);
    }

    [Fact]
    public async Task Webhook_ValidatesProviderAmountBeforeMarkingPaid()
    {
        var (service, db) = CreateTestableService();
        var p = CreateTestPayment(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), PaymentStatus.Pending);
        db.Payments.Add(p);
        await db.SaveChangesAsync();
        var intent = CreateSucceededPaymentIntent(id: p.StripePaymentIntentId);
        intent.ApplicationFeeAmount = 3000;
        intent.AmountReceived = intent.Amount - 1;
        service.SetGetResult(intent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReconcileIntentAsync(intent.Id));
        Assert.Equal(PaymentStatus.Pending, p.Status);
        intent.AmountReceived = intent.Amount;
        intent.Metadata["trustrent_tenant_id"] = Guid.NewGuid().ToString();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReconcileIntentAsync(intent.Id));
        Assert.Equal(PaymentStatus.Pending, p.Status);
        intent.Metadata["trustrent_tenant_id"] = p.TenantId.ToString();
        await StripePaymentEvents.DispatchAsync("payment_intent.payment_failed", intent.Id, service, _stripeAccountMock.Object);
        Assert.Equal(PaymentStatus.Succeeded, p.Status);
        Assert.Null(p.ProviderConfirmedAt);
        var recorded = p.PaidAt;
        var received = DateTime.UtcNow;
        var confirmed = received.AddDays(-12);
        await StripePaymentEvents.DispatchAsync("payment_intent.succeeded", intent.Id, service,
            _stripeAccountMock.Object, confirmed, received);
        await StripePaymentEvents.DispatchAsync("payment_intent.succeeded", intent.Id, service,
            _stripeAccountMock.Object, confirmed.AddDays(1), received.AddHours(1));
        Assert.Equal(confirmed, p.ProviderConfirmedAt);
        Assert.Equal(received, p.WebhookReceivedAt);
        Assert.Equal(recorded, p.PaidAt);
        Assert.Null(p.InitiatedAt);
    }

    [Fact]
    public async Task RetrySelectedPeriod_DoesNotSwitchToLatestMonthOrCurrentRent()
    {
        var (service, db) = CreateTestableService();
        var lease = CreateTestLease();
        var month = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        lease.StartDate = month.AddMonths(-2);
        lease.MonthlyRent = 900;
        db.Add(lease);
        db.Add(new RentIncreaseRequest { LeaseId = lease.Id, EffectiveDate = month, CurrentRent = 850, Applied = true });
        var failed = CreateTestPayment(lease.Id, lease.TenantId, lease.LandlordId);
        failed.IdempotencyKey = $"rent_{lease.Id}_{lease.TenantId}_2026-02";
        failed.CreatedAt = month.AddMonths(-1);
        var paid = CreateTestPayment(lease.Id, lease.TenantId, lease.LandlordId, PaymentStatus.Succeeded, stripePiId: "pi_march");
        paid.IdempotencyKey = $"rent_{lease.Id}_{lease.TenantId}_2026-03";
        db.AddRange(failed, paid, CreateTestPaymentMethod(lease.TenantId));
        await db.SaveChangesAsync();
        _stripeAccountMock.Setup(s => s.GetAccountForPropertyAsync(lease.PropertyId))
            .ReturnsAsync(new StripeAccountDto(Guid.NewGuid(), lease.LandlordId, lease.PropertyId,
                "acct_test", true, true, true, true, DateTime.UtcNow));
        _userServiceMock.Setup(u => u.GetProfileAsync(lease.TenantId))
            .ReturnsAsync(new User { Id = lease.TenantId, StripeCustomerId = "cus_test" });

        service.SetCreateFunc((options, _) =>
        {
            Assert.Equal(85000, options.Amount);
            return Task.FromResult(CreateSucceededPaymentIntent());
        });
        var retry = await service.RetryMonthlyRentPaymentAsync(lease.Id, lease.TenantId, failed.Id);
        Assert.Equal("2026-02", retry!.BillingPeriod);
        Assert.Equal(850m, retry.Amount);
        Assert.Null(retry.PlatformFee);
    }

    // ===== Helper methods =====

    private static Lease CreateTestLease(Guid? tenantId = null, Guid? landlordId = null)
    {
        return new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            TenantId = tenantId ?? Guid.NewGuid(),
            LandlordId = landlordId ?? Guid.NewGuid(),
            CoTenantId = null,
            StartDate = DateTime.UtcNow.AddMonths(-1),
            EndDate = DateTime.UtcNow.AddYears(1),
            MonthlyRent = 850m,
            Status = LeaseStatus.Active,
            ApplicationId = Guid.NewGuid()
        };
    }

    private static Payment CreateTestPayment(Guid leaseId, Guid tenantId, Guid landlordId,
        PaymentStatus status = PaymentStatus.Failed, PaymentType type = PaymentType.MonthlyRent,
        int retryAttempt = 0, string? stripePiId = "pi_test_123")
    {
        return new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = leaseId,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = stripePiId ?? "",
            Type = type,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = status,
            RetryAttempt = retryAttempt,
            CreatedAt = DateTime.UtcNow,
            IdempotencyKey = $"rent_{leaseId}_{tenantId}_{DateTime.UtcNow:yyyy-MM}"
        };
    }

    private static StripeAccount CreateTestStripeAccount(Guid landlordId)
    {
        return new StripeAccount
        {
            Id = Guid.NewGuid(),
            UserId = landlordId,
            StripeAccountId = "acct_test_123",
            ChargesEnabled = true,
            PayoutsEnabled = true
        };
    }

    private static TenantPaymentMethod CreateTestPaymentMethod(Guid tenantId)
    {
        return new TenantPaymentMethod
        {
            Id = Guid.NewGuid(),
            UserId = tenantId,
            StripePaymentMethodId = "pm_test_123",
            IsDefault = true,
            Type = "card",
            DisplayName = "Visa ****4242",
            CardBrand = "visa",
            CardLast4 = "4242"
        };
    }

    private static PaymentIntent CreateSucceededPaymentIntent(long amount = 85000, string id = "pi_test_success_123")
    {
        return new PaymentIntent
        {
            Id = id,
            Amount = amount,
            AmountReceived = amount,
            Currency = "eur",
            Status = "succeeded",
            ClientSecret = id + "_secret",
            Metadata = new Dictionary<string, string>
            {
                ["type"] = "monthly_rent"
            }
        };
    }

    private static PaymentIntent CreateRequiresActionPaymentIntent(long amount = 85000, string id = "pi_test_3ds_123")
    {
        return new PaymentIntent
        {
            Id = id,
            Amount = amount,
            Currency = "eur",
            Status = "requires_action",
            ClientSecret = id + "_secret",
            Metadata = new Dictionary<string, string>
            {
                ["type"] = "monthly_rent"
            }
        };
    }

    // ===================================================================
    // A. Monthly rent creation tests
    // ===================================================================

    [Fact]
    public async Task ConfirmedRepairReducesOnlyThePayersCashAndCoversTheFullRentOnce()
    {
        var lease = CreateTestLease();
        _stripeAccountMock.Setup(s => s.GetAccountForPropertyAsync(lease.PropertyId))
            .ReturnsAsync(new StripeAccountDto(Guid.NewGuid(), lease.LandlordId, lease.PropertyId,
                "acct_test_123", true, true, true, true, DateTime.UtcNow));
        _userServiceMock.Setup(u => u.GetProfileAsync(lease.TenantId))
            .ReturnsAsync(new User { Id = lease.TenantId, StripeCustomerId = "cus_test_123" });
        var (service, context) = CreateTestableService();
        var ticket = new Ticket { Id = Guid.NewGuid(), LeaseId = lease.Id, TenantId = lease.TenantId };
        context.AddRange(lease, ticket, CreateTestPaymentMethod(lease.TenantId),
            new RepairInvitation { TicketId = ticket.Id, Stage = RepairStage.Settled, RentCredit = 90, TenantPays = true });
        await context.SaveChangesAsync();
        service.SetCreateResult(CreateSucceededPaymentIntent(76000));
        var today = DateTime.UtcNow;
        var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, today);
        Assert.Equal(760m, result!.Amount);
        Assert.Equal(90m, result.RepairOffset);
        Assert.Equal(0m, await RepairCredit.ForCollectionAsync(context, lease.Id, lease.TenantId, 500));
        var payment = await context.Payments.SingleAsync();
        var share = Assert.Single(RentEvidence.Evaluate(lease, RentSchedule.DueDate(lease, today),
            lease.MonthlyRent, [payment], today, today));
        Assert.Equal(RentShareState.Verified, share.State);
        Assert.Null(await service.CreateMonthlyRentPaymentAsync(lease.Id, lease.TenantId, today, 1));
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_Success_SavesPaymentAndNotifies()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        _stripeAccountMock.Setup(s => s.GetAccountForPropertyAsync(lease.PropertyId))
            .ReturnsAsync(new StripeAccountDto(
                Guid.NewGuid(), landlordId, lease.PropertyId, "acct_test_123",
                true, true, true, true, DateTime.UtcNow));

        _userServiceMock.Setup(u => u.GetProfileAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, StripeCustomerId = "cus_test_123" });

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        context.TenantPaymentMethods.Add(CreateTestPaymentMethod(tenantId));
        await context.SaveChangesAsync();

        var piResult = CreateSucceededPaymentIntent(id: "pi_test_success_999");
        service.SetCreateResult(piResult);

        // Act
        var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(PaymentStatus.Succeeded, result!.Status);
        Assert.NotNull(result.PaidAt);
        Assert.NotNull(result.InitiatedAt);
        Assert.True(result.InitiatedAt <= result.RecordedAt);
        Assert.Null(result.ProviderConfirmedAt);
        Assert.Null(result.WebhookReceivedAt);
        Assert.Equal(lease.Id, result.LeaseId);
        Assert.Equal(850m, result.Amount);
        Assert.Equal("eur", result.Currency);

        // Verify saved in DB
        var savedPayment = await context.Payments.FirstOrDefaultAsync(p => p.Id == result.Id);
        Assert.NotNull(savedPayment);
        Assert.Equal(PaymentStatus.Succeeded, savedPayment!.Status);
        Assert.NotNull(savedPayment.PaidAt);
        Assert.Equal("pi_test_success_999", savedPayment.StripePaymentIntentId);
        // RetryAttempt defaults to 0 (first attempt, no retry)
        Assert.Equal(0, savedPayment.RetryAttempt);

        // Verify notifications sent to both parties with payment.Id as referenceId
        _notificationMock.Verify(n => n.SendNotificationAsync(
            tenantId, "payment",
            It.Is<string>(s => s.Contains("confirmada") || s.Contains("sucesso")),
            savedPayment.Id), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            landlordId, "payment",
            It.Is<string>(s => s.Contains("Recebeste") || s.Contains("confirmada")),
            savedPayment.Id), Times.Once);

        context.Dispose();
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_RequiresAction_SavesAsPending()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        _stripeAccountMock.Setup(s => s.GetAccountForPropertyAsync(lease.PropertyId))
            .ReturnsAsync(new StripeAccountDto(
                Guid.NewGuid(), landlordId, lease.PropertyId, "acct_test_123",
                true, true, true, true, DateTime.UtcNow));

        _userServiceMock.Setup(u => u.GetProfileAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, StripeCustomerId = "cus_test_123" });

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        context.TenantPaymentMethods.Add(CreateTestPaymentMethod(tenantId));
        await context.SaveChangesAsync();

        var piResult = CreateRequiresActionPaymentIntent(id: "pi_test_3ds_999");
        service.SetCreateResult(piResult);

        // Act
        var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(PaymentStatus.Pending, result!.Status);
        Assert.Null(result.PaidAt);

        var savedPayment = await context.Payments.FirstOrDefaultAsync(p => p.Id == result.Id);
        Assert.NotNull(savedPayment);
        Assert.Equal(PaymentStatus.Pending, savedPayment!.Status);
        Assert.Null(savedPayment.PaidAt);

        // Should NOT have sent success notifications
        _notificationMock.Verify(n => n.SendNotificationAsync(
            It.IsAny<Guid>(), "payment",
            It.Is<string>(s => s.Contains("confirmada")),
            It.IsAny<Guid?>()), Times.Never);

        context.Dispose();
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_StripeThrows_MarksPaymentAsFailed()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        _stripeAccountMock.Setup(s => s.GetAccountForPropertyAsync(lease.PropertyId))
            .ReturnsAsync(new StripeAccountDto(
                Guid.NewGuid(), landlordId, lease.PropertyId, "acct_test_123",
                true, true, true, true, DateTime.UtcNow));

        _userServiceMock.Setup(u => u.GetProfileAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, StripeCustomerId = "cus_test_123" });

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        context.TenantPaymentMethods.Add(CreateTestPaymentMethod(tenantId));
        await context.SaveChangesAsync();

        service.SetCreateException(new StripeException
        {
            StripeError = new StripeError { Message = "card_declined" }
        });

        // Act & Assert
        var ex = await Assert.ThrowsAsync<StripeException>(
            () => service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod));

        Assert.Contains("card_declined", ex.StripeError?.Message ?? "");

        // Verify payment was saved as Failed
        var failedPayment = await context.Payments
            .FirstOrDefaultAsync(p => p.LeaseId == lease.Id && p.TenantId == tenantId);
        Assert.NotNull(failedPayment);
        Assert.Equal(PaymentStatus.Failed, failedPayment!.Status);
        Assert.Contains("card_declined", failedPayment.FailureReason ?? "");

        context.Dispose();
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_AlreadySucceeded_ReturnsNull()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        // Pre-seed a Succeeded payment for this billing period
        var existingPayment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, stripePiId: "pi_existing_success");
        existingPayment.CreatedAt = DateTime.UtcNow; // matches billing period
        context.Payments.Add(existingPayment);
        await context.SaveChangesAsync();

        // Act
        var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod);

        // Assert
        Assert.Null(result);

        context.Dispose();
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_WithIdempotencyKey_SavesBeforeStripeCall()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        _stripeAccountMock.Setup(s => s.GetAccountForPropertyAsync(lease.PropertyId))
            .ReturnsAsync(new StripeAccountDto(
                Guid.NewGuid(), landlordId, lease.PropertyId, "acct_test_123",
                true, true, true, true, DateTime.UtcNow));

        _userServiceMock.Setup(u => u.GetProfileAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, StripeCustomerId = "cus_test_123" });

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        context.TenantPaymentMethods.Add(CreateTestPaymentMethod(tenantId));
        await context.SaveChangesAsync();

        Guid capturedPaymentId = Guid.Empty;

        // Use a custom function that checks the DB state at the time Stripe would be called
        service.SetCreateFunc(async (options, requestOptions) =>
        {
            var savedPayment = await context.Payments
                .FirstOrDefaultAsync(p => p.LeaseId == lease.Id && p.TenantId == tenantId);
            Assert.NotNull(savedPayment);
            Assert.Equal(PaymentStatus.Processing, savedPayment!.Status);
            Assert.StartsWith("pending_", savedPayment.StripePaymentIntentId);
            Assert.Equal(DateOnly.FromDateTime(billingPeriod), savedPayment.BillingMonth);
            Assert.Equal(DateOnly.FromDateTime(RentSchedule.DueDate(lease, billingPeriod)), savedPayment.RentDueOn);
            Assert.NotNull(savedPayment.IdempotencyKey);
            Assert.Contains(lease.Id.ToString(), savedPayment.IdempotencyKey);
            capturedPaymentId = savedPayment.Id;

            return new PaymentIntent
            {
                Id = "pi_created_after_save_123",
                Amount = options.Amount ?? 0,
                AmountReceived = options.Amount ?? 0,
                Currency = options.Currency,
                Status = "succeeded",
                ClientSecret = "pi_test_secret_new",
                Metadata = options.Metadata ?? new Dictionary<string, string>()
            };
        });

        // Act
        var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(PaymentStatus.Succeeded, result!.Status);
        Assert.NotEqual(Guid.Empty, capturedPaymentId);

        // Verify the payment was updated with the real PI ID
        var finalPayment = await context.Payments.FindAsync(capturedPaymentId);
        Assert.NotNull(finalPayment);
        Assert.Equal("pi_created_after_save_123", finalPayment!.StripePaymentIntentId);
        Assert.Equal(PaymentStatus.Succeeded, finalPayment.Status);

        context.Dispose();
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_LeaseNotActive_Throws()
    {
        // Arrange
        var lease = CreateTestLease();
        lease.Status = LeaseStatus.Pending;
        var tenantId = lease.TenantId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod));
        Assert.Contains("não está ativo", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_UnauthorizedTenant_Throws()
    {
        // Arrange
        var lease = CreateTestLease();
        var unauthorizedUserId = Guid.NewGuid();
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => service.CreateMonthlyRentPaymentAsync(lease.Id, unauthorizedUserId, billingPeriod));
        Assert.Contains("Apenas inquilinos", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_NoPaymentMethod_Throws()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        // No payment method added
        await context.SaveChangesAsync();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod));
        Assert.Contains("método de pagamento", ex.Message);

        context.Dispose();
    }

    // ===================================================================
    // B. Idempotency tests
    // ===================================================================

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_SameIdempotencyKey_ReturnsExistingPayment()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var idempotencyKey = $"rent_{lease.Id}_{tenantId}_{billingPeriod:yyyy-MM}";

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        // Pre-seed a Processing payment with the idempotency key and a pending_ placeholder
        var existingPayment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = $"pending_{Guid.NewGuid()}",
            IdempotencyKey = idempotencyKey,
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            RetryAttempt = 0,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(existingPayment);
        await context.SaveChangesAsync();

        // Act
        var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(existingPayment.Id, result!.Id);
        Assert.Equal(PaymentStatus.Processing, result.Status);

        // Stripe should NOT have been called (pending_ prefix path returns as-is)
        // Verify by checking no Stripe operation happened:
        // The result's StripePaymentIntentId should still start with "pending_"
        Assert.StartsWith("pending_", existingPayment.StripePaymentIntentId);

        context.Dispose();
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_PendingPaymentWithRealPiId_ReconcilesFromStripe()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var idempotencyKey = $"rent_{lease.Id}_{tenantId}_{billingPeriod:yyyy-MM}";
        var realPiId = "pi_reconcile_123";

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        // Pre-seed a Processing payment with a real PI ID (not pending_ prefix)
        var existingPayment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = realPiId,
            IdempotencyKey = idempotencyKey,
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            RetryAttempt = 0,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(existingPayment);
        await context.SaveChangesAsync();

        // Stripe Get returns a succeeded PaymentIntent
        service.SetGetResult(new PaymentIntent
        {
            Id = realPiId,
            Amount = 85000,
            AmountReceived = 85000,
            ApplicationFeeAmount = 3000,
            Currency = "eur",
            Status = "succeeded"
        });

        // Act
        var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(existingPayment.Id, result!.Id);
        Assert.Equal(PaymentStatus.Succeeded, result.Status);
        Assert.NotNull(result.PaidAt);

        // Verify DB was updated
        var updatedPayment = await context.Payments.FindAsync(existingPayment.Id);
        Assert.NotNull(updatedPayment);
        Assert.Equal(PaymentStatus.Succeeded, updatedPayment!.Status);
        Assert.NotNull(updatedPayment.PaidAt);

        // Notification should have been sent for the reconciliation
        _notificationMock.Verify(n => n.SendNotificationAsync(
            tenantId, "payment",
            It.Is<string>(s => s.Contains("confirmada") || s.Contains("sucesso")),
            existingPayment.Id), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            landlordId, "payment",
            It.Is<string>(s => s.Contains("Recebeste") || s.Contains("confirmada")),
            existingPayment.Id), Times.Once);

        context.Dispose();
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_PendingPaymentWithPendingPrefix_ReturnsAsIs()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var idempotencyKey = $"rent_{lease.Id}_{tenantId}_{billingPeriod:yyyy-MM}";
        var pendingPiId = $"pending_{Guid.NewGuid()}";

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        // Pre-seed a Processing payment with a pending_ prefix PI ID
        var existingPayment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = pendingPiId,
            IdempotencyKey = idempotencyKey,
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            RetryAttempt = 0,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(existingPayment);
        await context.SaveChangesAsync();

        // Act
        var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(existingPayment.Id, result!.Id);
        Assert.Equal(PaymentStatus.Processing, result.Status);

        // Verify Stripe was NOT called — no Get or Search operations should have happened
        // The payment's PI ID should still be the pending_ prefix
        var unchangedPayment = await context.Payments.FindAsync(existingPayment.Id);
        Assert.NotNull(unchangedPayment);
        Assert.Equal(pendingPiId, unchangedPayment!.StripePaymentIntentId);
        Assert.Equal(PaymentStatus.Processing, unchangedPayment.Status);

        context.Dispose();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9000)]
    public async Task CreateMonthlyRentPaymentAsync_OrphanedStripePayment_Reconciles(int creditCents)
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        _stripeAccountMock.Setup(s => s.GetAccountForPropertyAsync(lease.PropertyId))
            .ReturnsAsync(new StripeAccountDto(
                Guid.NewGuid(), landlordId, lease.PropertyId, "acct_test_123",
                true, true, true, true, DateTime.UtcNow));

        _userServiceMock.Setup(u => u.GetProfileAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, StripeCustomerId = "cus_test_123" });

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        context.TenantPaymentMethods.Add(CreateTestPaymentMethod(tenantId));
        await context.SaveChangesAsync();

        if (creditCents > 0)
        {
            var ticket = new Ticket { Id = Guid.NewGuid(), LeaseId = lease.Id, TenantId = tenantId };
            context.AddRange(ticket, new RepairInvitation { TicketId = ticket.Id, Stage = RepairStage.Settled,
                TenantPays = true, RentCredit = creditCents / 100m });
            await context.SaveChangesAsync();
        }

        // Stripe Search finds an orphaned succeeded PaymentIntent
        service.SetSearchResult(new StripeSearchResult<PaymentIntent>
        {
            Data = new List<PaymentIntent>
            {
                new PaymentIntent
                {
                    Id = "pi_orphan_123",
                    AmountReceived = 85000 - creditCents,
                    Amount = 85000 - creditCents,
                    Currency = "eur",
                    Status = "succeeded",
                    ApplicationFeeAmount = 3000,
                    Metadata = new Dictionary<string, string>
                    {
                        ["repair_offset_cents"] = creditCents.ToString(),
                        ["trustrent_lease_id"] = lease.Id.ToString(),
                        ["type"] = "monthly_rent",
                        ["billing_period"] = billingPeriod.ToString("yyyy-MM"),
                        ["trustrent_tenant_id"] = tenantId.ToString()
                    }
                }
            }
        });

        // Act
        var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(PaymentStatus.Succeeded, result!.Status);
        Assert.NotNull(result.PaidAt);

        Assert.Equal(creditCents / 100m, result.RepairOffset);
        Assert.Equal(850m - creditCents / 100m, result.Amount);
        // Verify the reconciled payment was saved
        var reconciledPayment = await context.Payments
            .FirstOrDefaultAsync(p => p.StripePaymentIntentId == "pi_orphan_123");
        Assert.NotNull(reconciledPayment);
        Assert.Equal(PaymentStatus.Succeeded, reconciledPayment!.Status);
        Assert.NotNull(reconciledPayment.PaidAt);

        // Notification should have been sent
        _notificationMock.Verify(n => n.SendNotificationAsync(
            tenantId, "payment",
            It.Is<string>(s => s.Contains("confirmada") || s.Contains("sucesso")),
            reconciledPayment.Id), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            landlordId, "payment",
            It.Is<string>(s => s.Contains("Recebeste") || s.Contains("confirmada")),
            reconciledPayment.Id), Times.Once);

        context.Dispose();
    }

    // ===================================================================
    // C. Retry tests
    // ===================================================================

    [Fact]
    public async Task HandlePaymentFailedAsync_MonthlyRent_SchedulesRetry()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = paymentId,
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = "pi_retry_1",
            Type = PaymentType.MonthlyRent,
            BillingMonth = new DateOnly(2026, 2, 1),
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            RetryAttempt = 0,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        TimeSpan capturedDelay = TimeSpan.Zero;

        _backgroundJobMock.Setup(b => b.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>())).Callback<Hangfire.Common.Job, Hangfire.States.IState>((job, state) => { var scheduled = state as Hangfire.States.ScheduledState; if (scheduled != null) capturedDelay = scheduled.EnqueueAt - DateTime.UtcNow; });;

        // Act
        await service.HandlePaymentFailedAsync("pi_retry_1", "card_declined");

        // Assert
        var updated = await context.Payments.FindAsync(paymentId);
        Assert.NotNull(updated);
        Assert.Equal(PaymentStatus.Failed, updated!.Status);
        Assert.Equal(1, updated.RetryAttempt); // incremented from 0 to 1

        _backgroundJobMock.Verify(b => b.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>()), Times.Once);

        Assert.True(Math.Abs((capturedDelay - TimeSpan.FromDays(3)).TotalSeconds) < 5, $"Expected ~3 days delay, got {capturedDelay}");

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentFailedAsync_MonthlyRent_SecondFailure_Schedules7DayRetry()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = paymentId,
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = "pi_retry_2",
            Type = PaymentType.MonthlyRent,
            BillingMonth = new DateOnly(2026, 2, 1),
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            RetryAttempt = 1,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        TimeSpan capturedDelay = TimeSpan.Zero;

        _backgroundJobMock.Setup(b => b.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>())).Callback<Hangfire.Common.Job, Hangfire.States.IState>((job, state) => { var scheduled = state as Hangfire.States.ScheduledState; if (scheduled != null) capturedDelay = scheduled.EnqueueAt - DateTime.UtcNow; });;

        // Act
        await service.HandlePaymentFailedAsync("pi_retry_2", "card_declined");

        // Assert
        var updated = await context.Payments.FindAsync(paymentId);
        Assert.NotNull(updated);
        Assert.Equal(2, updated!.RetryAttempt);

        _backgroundJobMock.Verify(b => b.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>()), Times.Once);

        Assert.True(Math.Abs((capturedDelay - TimeSpan.FromDays(7)).TotalSeconds) < 5, $"Expected ~7 days delay, got {capturedDelay}");

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentFailedAsync_MonthlyRent_ThirdFailure_Schedules14DayRetry()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = paymentId,
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = "pi_retry_3",
            Type = PaymentType.MonthlyRent,
            BillingMonth = new DateOnly(2026, 2, 1),
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            RetryAttempt = 2,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        TimeSpan capturedDelay = TimeSpan.Zero;

        _backgroundJobMock.Setup(b => b.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>())).Callback<Hangfire.Common.Job, Hangfire.States.IState>((job, state) => { var scheduled = state as Hangfire.States.ScheduledState; if (scheduled != null) capturedDelay = scheduled.EnqueueAt - DateTime.UtcNow; });;

        // Act
        await service.HandlePaymentFailedAsync("pi_retry_3", "card_declined");

        // Assert
        var updated = await context.Payments.FindAsync(paymentId);
        Assert.NotNull(updated);
        Assert.Equal(3, updated!.RetryAttempt);

        _backgroundJobMock.Verify(b => b.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>()), Times.Once);

        Assert.True(Math.Abs((capturedDelay - TimeSpan.FromDays(14)).TotalSeconds) < 5, $"Expected ~14 days delay, got {capturedDelay}");

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentFailedAsync_MonthlyRent_FourthFailure_NoRetryScheduled()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = paymentId,
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = "pi_retry_4",
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            RetryAttempt = 3,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentFailedAsync("pi_retry_4", "card_declined");

        // Assert
        var updated = await context.Payments.FindAsync(paymentId);
        Assert.NotNull(updated);
        Assert.Equal(PaymentStatus.Failed, updated!.Status);
        // RetryAttempt stays at 3 (no increment since the code only bumps when scheduling)
        // Wait — let me re-check. The code checks `retryAttempt < 3`, so if retryAttempt = 3, it doesn't schedule.
        // Let me check the code logic again:
        // `if (payment.Type == PaymentType.MonthlyRent && payment.RetryAttempt < 3)`
        // So RetryAttempt = 3 means the condition is false, so no scheduling and no increment.
        Assert.Equal(3, updated.RetryAttempt);

        _backgroundJobMock.Verify(b => b.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>()), Times.Never);

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentFailedAsync_MonthlyRent_NotifiesLandlordWithRetryInfo()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = paymentId,
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = "pi_notify_retry",
            Type = PaymentType.MonthlyRent,
            BillingMonth = new DateOnly(2026, 2, 1),
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            RetryAttempt = 0,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentFailedAsync("pi_notify_retry", "card_declined");

        // Assert — RetryAttempt gets bumped to 1 before NotifyPaymentFailedAsync is called
        // So the landlord message should contain "tentativa 1/3" and "3 dias"
        _notificationMock.Verify(n => n.SendNotificationAsync(
            landlordId, "payment",
            It.Is<string>(s => s.Contains("tentativa 1/3") && s.Contains("3 dias")),
            payment.Id), Times.Once);

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentFailedAsync_InitialPayment_NoRetryScheduled()
    {
        // Arrange
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = paymentId,
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            StripePaymentIntentId = "pi_initial_fail",
            Type = PaymentType.InitialPayment,
            Amount = 4000m,
            PlatformFee = 90m,
            LandlordAmount = 3910m,
            RentAmount = 800m,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            RetryAttempt = 0,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentFailedAsync("pi_initial_fail", "card_declined");

        // Assert
        _backgroundJobMock.Verify(b => b.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>()), Times.Never);

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentFailedAsync_DuplicateWebhook_NoDoubleProcessing()
    {
        // Arrange
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = paymentId,
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            StripePaymentIntentId = "pi_dup_fail",
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Failed, // Already failed
            RetryAttempt = 0,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentFailedAsync("pi_dup_fail", "card_declined");

        // Assert — no duplicate scheduling, no extra notification
        _backgroundJobMock.Verify(b => b.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>()), Times.Never);

        // No extra notification (AlreadyFailed check short-circuits before NotifyPaymentFailedAsync)
        _notificationMock.Verify(n => n.SendNotificationAsync(
            It.IsAny<Guid>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<Guid?>()), Times.Never);

        context.Dispose();
    }

    // ===================================================================
    // D. On-demand retry tests
    // ===================================================================

    [Fact]
    public async Task RetryMonthlyRentPaymentAsync_FailedPayment_CreatesNewAttempt()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        _stripeAccountMock.Setup(s => s.GetAccountForPropertyAsync(lease.PropertyId))
            .ReturnsAsync(new StripeAccountDto(
                Guid.NewGuid(), landlordId, lease.PropertyId, "acct_test_123",
                true, true, true, true, DateTime.UtcNow));

        _userServiceMock.Setup(u => u.GetProfileAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, StripeCustomerId = "cus_test_123" });

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        context.TenantPaymentMethods.Add(CreateTestPaymentMethod(tenantId));

        // Pre-seed a Failed payment
        var failedPayment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Failed, retryAttempt: 0, stripePiId: "pi_failed_original");
        context.Payments.Add(failedPayment);
        await context.SaveChangesAsync();

        service.SetSearchResult(new StripeSearchResult<PaymentIntent>
        {
            Data = new() { new PaymentIntent { Id = failedPayment.StripePaymentIntentId, Status = "requires_payment_method" } }
        });
        service.SetCreateResult(CreateSucceededPaymentIntent(id: "pi_retry_new"));

        // Act
        var result = await service.RetryMonthlyRentPaymentAsync(lease.Id, tenantId);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(PaymentStatus.Succeeded, result!.Status);

        // A new payment should have been created (different ID from the failed one)
        Assert.NotEqual(failedPayment.Id, result.Id);

        context.Dispose();
    }

    [Fact]
    public async Task RetryMonthlyRentPaymentAsync_SucceededPayment_ReturnsExisting()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        // Pre-seed a Succeeded payment
        var succeededPayment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, stripePiId: "pi_already_success");
        context.Payments.Add(succeededPayment);
        await context.SaveChangesAsync();

        // Act
        var result = await service.RetryMonthlyRentPaymentAsync(lease.Id, tenantId);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(succeededPayment.Id, result!.Id);
        Assert.Equal(PaymentStatus.Succeeded, result.Status);

        context.Dispose();
    }

    [Fact]
    public async Task RetryMonthlyRentPaymentAsync_PendingPayment_ReconcilesFromStripe()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var realPiId = "pi_pending_reconcile";

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        // Pre-seed a Pending payment with a real PI ID
        var pendingPayment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = realPiId,
            Type = PaymentType.MonthlyRent,
            BillingMonth = new DateOnly(2026, 2, 1),
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Pending,
            RetryAttempt = 0,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(pendingPayment);
        await context.SaveChangesAsync();

        service.SetGetResult(new PaymentIntent
        {
            Id = realPiId,
            Amount = 85000,
            AmountReceived = 85000,
            ApplicationFeeAmount = 3000,
            Currency = "eur",
            Status = "succeeded"
        });

        pendingPayment.StripeDestination = "acct_expected";
        await context.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RetryMonthlyRentPaymentAsync(lease.Id, tenantId));
        Assert.Equal(PaymentStatus.Pending, pendingPayment.Status);
        Assert.Null(pendingPayment.PaidAt);

        service.SetGetResult(new PaymentIntent
        {
            Id = realPiId, Amount = 85000, AmountReceived = 85000, ApplicationFeeAmount = 3000,
            Currency = "eur", Status = "succeeded",
            TransferData = new PaymentIntentTransferData { DestinationId = pendingPayment.StripeDestination }
        });
        var result = await service.RetryMonthlyRentPaymentAsync(lease.Id, tenantId);

        Assert.NotNull(result);
        Assert.Equal(pendingPayment.Id, result!.Id);
        Assert.Equal(PaymentStatus.Succeeded, result.Status);

        // Notification should have been sent for reconciliation
        _notificationMock.Verify(n => n.SendNotificationAsync(
            tenantId, "payment",
            It.Is<string>(s => s.Contains("confirmada") || s.Contains("sucesso")),
            pendingPayment.Id), Times.Once);

        context.Dispose();
    }

    [Fact]
    public async Task RetryMonthlyRentPaymentAsync_PendingPaymentWithPendingPrefix_ReturnsAsIs()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        // Pre-seed a Pending payment with a pending_ prefix
        var pendingPayment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = $"pending_{Guid.NewGuid()}",
            Type = PaymentType.MonthlyRent,
            BillingMonth = new DateOnly(2026, 2, 1),
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Pending,
            RetryAttempt = 0,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(pendingPayment);
        await context.SaveChangesAsync();

        // Act
        var result = await service.RetryMonthlyRentPaymentAsync(lease.Id, tenantId);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(pendingPayment.Id, result!.Id);
        Assert.Equal(PaymentStatus.Pending, result.Status);

        // Stripe should NOT have been called
        Assert.StartsWith("pending_", pendingPayment.StripePaymentIntentId);

        context.Dispose();
    }

    [Fact]
    public async Task RetryMonthlyRentPaymentAsync_NoPaymentFound_ReturnsNull()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        // Act
        var result = await service.RetryMonthlyRentPaymentAsync(lease.Id, tenantId);

        // Assert
        Assert.Null(result);

        context.Dispose();
    }

    [Fact]
    public async Task RetryMonthlyRentPaymentAsync_UnauthorizedUser_Throws()
    {
        // Arrange
        var lease = CreateTestLease();
        var unauthorizedUserId = Guid.NewGuid();

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => service.RetryMonthlyRentPaymentAsync(lease.Id, unauthorizedUserId));
        Assert.Contains("Apenas o inquilino", ex.Message);

        context.Dispose();
    }

    // ===================================================================
    // E. Webhook handler tests
    // ===================================================================

    [Fact]
    public async Task HandlePaymentSucceededAsync_MonthlyRent_NotifiesBothParties()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        context.Payments.Add(new Payment
        {
            Id = paymentId,
            LeaseId = leaseId,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = "pi_webhook_success",
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing
        });
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentSucceededAsync("pi_webhook_success");

        // Assert
        _notificationMock.Verify(n => n.SendNotificationAsync(
            tenantId, "payment",
            It.Is<string>(s => s.Contains("renda mensal")),
            paymentId), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            landlordId, "payment",
            It.Is<string>(s => s.Contains("renda mensal")),
            paymentId), Times.Once);

        var updated = await context.Payments.FindAsync(paymentId);
        Assert.NotNull(updated);
        Assert.Equal(PaymentStatus.Succeeded, updated!.Status);
        Assert.NotNull(updated.PaidAt);

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentSucceededAsync_DuplicateWebhook_NoDoubleNotification()
    {
        // Arrange
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        context.Payments.Add(new Payment
        {
            Id = paymentId,
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            StripePaymentIntentId = "pi_dup_success",
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Succeeded // Already succeeded
        });
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentSucceededAsync("pi_dup_success");

        // Assert — should NOT send duplicate notifications
        _notificationMock.Verify(n => n.SendNotificationAsync(
            It.IsAny<Guid>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<Guid?>()), Times.Never);

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentFailedAsync_NotifiesWithPaymentIdAsReferenceId()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        context.Payments.Add(new Payment
        {
            Id = paymentId,
            LeaseId = leaseId,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = "pi_fail_ref",
            Type = PaymentType.InitialPayment,
            Amount = 4000m,
            PlatformFee = 90m,
            LandlordAmount = 3910m,
            RentAmount = 800m,
            Currency = "eur",
            Status = PaymentStatus.Processing
        });
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentFailedAsync("pi_fail_ref", "card_declined");

        // Assert — referenceId should be payment.Id, NOT leaseId
        _notificationMock.Verify(n => n.SendNotificationAsync(
            tenantId, "payment",
            It.IsAny<string>(),
            paymentId), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            landlordId, "payment",
            It.IsAny<string>(),
            paymentId), Times.Once);

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentRequiresActionAsync_SetsPendingAndNotifies()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        context.Payments.Add(new Payment
        {
            Id = paymentId,
            LeaseId = leaseId,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = "pi_3ds_req",
            Type = PaymentType.MonthlyRent,
            BillingMonth = new DateOnly(2026, 2, 1),
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing
        });
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentRequiresActionAsync("pi_3ds_req");

        // Assert
        var updated = await context.Payments.FindAsync(paymentId);
        Assert.NotNull(updated);
        Assert.Equal(PaymentStatus.Pending, updated!.Status);

        // Both parties should be notified with 3DS message containing payment URL
        _notificationMock.Verify(n => n.SendNotificationAsync(
            tenantId, "payment",
            It.Is<string>(s => s.Contains("autenticação") && s.Contains("/payments/")),
            paymentId), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            landlordId, "payment",
            It.Is<string>(s => s.Contains("autenticação")),
            paymentId), Times.Once);

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentRequiresActionAsync_AlreadySucceeded_NoOverwrite()
    {
        // Arrange
        var paymentId = Guid.NewGuid();
        var paidAt = DateTime.UtcNow.AddHours(-1);

        var (service, context) = CreateTestableService();

        context.Payments.Add(new Payment
        {
            Id = paymentId,
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            StripePaymentIntentId = "pi_3ds_dup",
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Succeeded, // Already succeeded
            PaidAt = paidAt
        });
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentRequiresActionAsync("pi_3ds_dup");

        // Assert — status should still be Succeeded
        var updated = await context.Payments.FindAsync(paymentId);
        Assert.NotNull(updated);
        Assert.Equal(PaymentStatus.Succeeded, updated!.Status);
        Assert.Equal(paidAt, updated.PaidAt); // PaidAt should not have been overwritten

        context.Dispose();
    }

    // ===================================================================
    // F. Notification content tests
    // ===================================================================

    [Fact]
    public async Task NotifyPaymentFailedAsync_TenantMessageIncludesRetryScheduleAndLink()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = paymentId,
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = "pi_fail_msg",
            Type = PaymentType.MonthlyRent,
            BillingMonth = new DateOnly(2026, 2, 1),
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            RetryAttempt = 0,
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentFailedAsync("pi_fail_msg", "fundos insuficientes");

        // Assert — tenant message should contain retry info and payment link
        _notificationMock.Verify(n => n.SendNotificationAsync(
            tenantId, "payment",
            It.Is<string>(s =>
                s.Contains("3 dias") &&
                s.Contains("/payments/")),
            paymentId), Times.Once);

        context.Dispose();
    }

    [Fact]
    public async Task NotifyPaymentFailedAsync_LandlordMessageIncludesAttemptNumber()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = paymentId,
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = "pi_fail_landlord",
            Type = PaymentType.MonthlyRent,
            BillingMonth = new DateOnly(2026, 2, 1),
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            RetryAttempt = 1, // This simulates a second attempt failure
            CreatedAt = DateTime.UtcNow
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentFailedAsync("pi_fail_landlord", "fundos insuficientes");

        // Assert — landlord message should contain the attempt number
        // Since RetryAttempt starts at 1, the code bumps it to 2 before notifying
        // So the message should say "tentativa 2/3"
        _notificationMock.Verify(n => n.SendNotificationAsync(
            landlordId, "payment",
            It.Is<string>(s =>
                s.Contains("tentativa") &&
                s.Contains("/3")),
            paymentId), Times.Once);

        context.Dispose();
    }

    [Fact]
    public async Task NotifyPaymentSucceededAsync_TenantMessageContainsAmount()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();

        var (service, context) = CreateTestableService();

        context.Payments.Add(new Payment
        {
            Id = paymentId,
            LeaseId = Guid.NewGuid(),
            TenantId = tenantId,
            LandlordId = landlordId,
            StripePaymentIntentId = "pi_success_amount",
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Processing
        });
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentSucceededAsync("pi_success_amount");

        // Assert — tenant message should contain the formatted amount
        _notificationMock.Verify(n => n.SendNotificationAsync(
            tenantId, "payment",
            It.Is<string>(s => s.Contains("850") && s.Contains("€")),
            paymentId), Times.Once);

        context.Dispose();
    }

    // ===================================================================
    // G. Split payment / custom amount tests
    // ===================================================================

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_WithCustomAmount_ChargesCorrectAmount()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        lease.CoTenantId = Guid.NewGuid();
        lease.TenantSharePercentage = 50;
        var customAmount = 425m;

        _stripeAccountMock.Setup(s => s.GetAccountForPropertyAsync(lease.PropertyId))
            .ReturnsAsync(new StripeAccountDto(
                Guid.NewGuid(), landlordId, lease.PropertyId, "acct_test_123",
                true, true, true, true, DateTime.UtcNow));

        _userServiceMock.Setup(u => u.GetProfileAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, StripeCustomerId = "cus_test_123" });

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        context.TenantPaymentMethods.Add(CreateTestPaymentMethod(tenantId));
        await context.SaveChangesAsync();

        long capturedAmount = 0;
        service.SetCreateFunc(async (options, requestOptions) =>
        {
            capturedAmount = options.Amount ?? 0;
            return new PaymentIntent
            {
                Id = "pi_split_" + Guid.NewGuid().ToString("N")[..12],
                Amount = options.Amount ?? 0,
                AmountReceived = options.Amount ?? 0,
                Currency = options.Currency,
                Status = "succeeded",
                ClientSecret = "pi_split_secret",
                Metadata = options.Metadata ?? new Dictionary<string, string>()
            };
        });

        // Act
        var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod, 0, customAmount);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(customAmount, result!.Amount);
        Assert.Equal(42500, capturedAmount); // 425 * 100 cents

        context.Dispose();
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_WithCustomAmount_CalculatesProportionalFee()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        lease.CoTenantId = Guid.NewGuid();
        lease.TenantSharePercentage = 50;
        var customAmount = 425m; // half of 850

        _stripeAccountMock.Setup(s => s.GetAccountForPropertyAsync(lease.PropertyId))
            .ReturnsAsync(new StripeAccountDto(
                Guid.NewGuid(), landlordId, lease.PropertyId, "acct_test_123",
                true, true, true, true, DateTime.UtcNow));

        _userServiceMock.Setup(u => u.GetProfileAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, StripeCustomerId = "cus_test_123" });

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        context.TenantPaymentMethods.Add(CreateTestPaymentMethod(tenantId));
        await context.SaveChangesAsync();

        long capturedFee = 0;
        service.SetCreateFunc(async (options, requestOptions) =>
        {
            capturedFee = options.ApplicationFeeAmount ?? 0;
            return new PaymentIntent
            {
                Id = "pi_split_fee_" + Guid.NewGuid().ToString("N")[..12],
                Amount = options.Amount ?? 0,
                AmountReceived = options.Amount ?? 0,
                Currency = options.Currency,
                Status = "succeeded",
                ClientSecret = "pi_split_fee_secret",
                Metadata = options.Metadata ?? new Dictionary<string, string>()
            };
        });

        // Act
        var result = await service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod, 0, customAmount);

        // Assert
        // PlatformFeePerMonth = 3000 (30€), proportional to 425/850 = 1500 cents = 15€.
        // The Stripe-level fee is still 1500 cents (capturedFee); the tenant-facing
        // DTO no longer exposes the fee (role-filtered, null for tenants).
        Assert.NotNull(result);
        Assert.Null(result!.PlatformFee);
        Assert.Equal(1500, capturedFee);
        Assert.Equal(customAmount, result.Amount);

        context.Dispose();
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_NegativeCustomAmount_Throws()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod, 0, -100m));
        Assert.Contains("Custom amount must be positive", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task CreateMonthlyRentPaymentAsync_ZeroCustomAmount_Throws()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var billingPeriod = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => service.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, billingPeriod, 0, 0m));
        Assert.Contains("Custom amount must be positive", ex.Message);

        context.Dispose();
    }

    // ===================================================================
    // H. Refund tests
    // ===================================================================
    //
    // The Stripe refund call goes through the virtual seam
    // StripeCreateRefundAsync (overridden in TestableStripePaymentService), so
    // tests can inspect the exact RefundCreateOptions sent to Stripe — including
    // RefundApplicationFee — and let the refund flow complete without network
    // calls. Full-refund semantics: RefundApplicationFee=true so the tenant gets
    // 100% back (the platform returns its fee, the landlord is made whole).
    // Partial refunds keep the fee with the platform (no RefundApplicationFee).

    [Fact]
    public async Task RefundMonthlyRentPaymentAsync_LandlordRefund_Succeeds()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        var originalPayment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, stripePiId: "pi_refund_full");
        context.Payments.Add(originalPayment);
        await context.SaveChangesAsync();

        // Act
        var result = await service.RefundMonthlyRentPaymentAsync(originalPayment.Id, 850m, landlordId);

        // Assert — full refund: Stripe must be told to return the application fee
        // so the tenant gets the FULL amount back (platform gives back its 30€).
        var refundOptions = Assert.Single(service.CapturedRefundOptions);
        Assert.Equal("pi_refund_full", refundOptions.PaymentIntent);
        Assert.Equal(85000, refundOptions.Amount);
        Assert.True(refundOptions.RefundApplicationFee);
        Assert.True(refundOptions.ReverseTransfer);

        // A refund Payment record is created and the original is marked Refunded.
        // Full-refund ledger: the platform returns its 30€ fee (RefundApplicationFee=true),
        // so the record must show PlatformFee = -30 and LandlordAmount = -820 (only the
        // landlord's net is reversed), NOT the pre-fix PlatformFee = 0 / LandlordAmount = -850.
        var refundRecord = await context.Payments
            .Where(p => p.LeaseId == lease.Id && p.Type == PaymentType.MonthlyRentRefund)
            .SingleAsync();
        Assert.NotEqual(originalPayment.StripePaymentIntentId, refundRecord.StripePaymentIntentId);
        await service.HandlePaymentSucceededAsync(originalPayment.StripePaymentIntentId);
        Assert.Equal(-850m, refundRecord.Amount);
        Assert.Equal(-30m, refundRecord.PlatformFee);
        Assert.Equal(-820m, refundRecord.LandlordAmount);
        Assert.Equal(tenantId, refundRecord.TenantId);
        var updated = await context.Payments.FindAsync(originalPayment.Id);
        Assert.Equal(PaymentStatus.Refunded, updated!.Status);

        context.Dispose();
    }

    [Fact]
    public async Task RefundMonthlyRentPaymentAsync_TenantRefund_ThrowsUnauthorized()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        var originalPayment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, stripePiId: "pi_refund_unauth");
        context.Payments.Add(originalPayment);
        await context.SaveChangesAsync();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => service.RefundMonthlyRentPaymentAsync(originalPayment.Id, 850m, tenantId));
        Assert.Contains("Apenas o proprietário", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task RefundMonthlyRentPaymentAsync_NonMonthlyRentPayment_Throws()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        var initialPayment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, type: PaymentType.InitialPayment, stripePiId: "pi_initial_refund");
        context.Payments.Add(initialPayment);
        await context.SaveChangesAsync();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RefundMonthlyRentPaymentAsync(initialPayment.Id, 850m, landlordId));
        Assert.Contains("Apenas pagamentos de renda mensal", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task RefundMonthlyRentPaymentAsync_PartialRefund_SetsPartiallyRefunded()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        var originalPayment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, stripePiId: "pi_refund_partial");
        context.Payments.Add(originalPayment);
        await context.SaveChangesAsync();

        // Act
        var result = await service.RefundMonthlyRentPaymentAsync(originalPayment.Id, 400m, landlordId);

        // Assert — partial refund: the application fee stays with the platform
        // (RefundApplicationFee is only set on full refunds; Stripe refunds the
        // FULL fee on partial refunds unless ApplicationFeeAmount is set on the
        // refund, so the flag must NOT be set here).
        var refundOptions = Assert.Single(service.CapturedRefundOptions);
        Assert.Equal(40000, refundOptions.Amount);
        Assert.NotEqual(true, refundOptions.RefundApplicationFee);

        // Partial-refund ledger: the fee stays with the platform, so the refund
        // record carries PlatformFee = 0 and the full refunded amount as landlord net.
        var refundRecord = await context.Payments
            .Where(p => p.LeaseId == lease.Id && p.Type == PaymentType.MonthlyRentRefund)
            .SingleAsync();
        Assert.Equal(-400m, refundRecord.Amount);
        Assert.Equal(0m, refundRecord.PlatformFee);
        Assert.Equal(-400m, refundRecord.LandlordAmount);

        var updated = await context.Payments.FindAsync(originalPayment.Id);
        Assert.Equal(PaymentStatus.PartiallyRefunded, updated!.Status);

        context.Dispose();
    }

    [Fact]
    public async Task RefundMonthlyRentPaymentAsync_RefundExceedsAmount_Throws()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        var originalPayment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, stripePiId: "pi_refund_exceed");
        context.Payments.Add(originalPayment);
        await context.SaveChangesAsync();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RefundMonthlyRentPaymentAsync(originalPayment.Id, 1000m, landlordId));
        Assert.Contains("excede", ex.Message);

        context.Dispose();
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("failed")]
    public async Task RefundDepositAsync_UnconfirmedTransferRequiresReconciliation(string status)
    {
        var lease = CreateTestLease();
        lease.Status = LeaseStatus.Expired;
        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(lease.Id)).ReturnsAsync(new LeaseAccessContext
        {
            LeaseId = lease.Id, TenantId = lease.TenantId, LandlordId = lease.LandlordId, PropertyId = lease.PropertyId
        });
        var (service, context) = CreateTestableService();
        var initial = CreateTestPayment(lease.Id, lease.TenantId, lease.LandlordId, PaymentStatus.Succeeded,
            PaymentType.InitialPayment, stripePiId: $"pi_deposit_test_{lease.Id:N}");
        initial.DepositAmount = 100;
        initial.Amount = 950;
        context.AddRange(lease, initial);
        await context.SaveChangesAsync();
        service.SetRefundResult(new Refund
        {
            Id = "re_test", Amount = 10000, Currency = "eur", PaymentIntentId = initial.StripePaymentIntentId, Status = status
        });
        for (var i = 0; i < 2; i++)
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RefundDepositAsync(lease.Id, 100, lease.LandlordId));
        Assert.Single(service.CapturedRefundOptions);
        var refund = await context.Payments.SingleAsync(p => p.Type == PaymentType.DepositRefund && p.LeaseId == lease.Id);
        Assert.Null(refund.PaidAt);
        Assert.Equal(status == "pending" ? PaymentStatus.Processing : PaymentStatus.Failed, refund.Status);
        Assert.Equal(PaymentStatus.Succeeded, initial.Status);
        context.Dispose();
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("processing")]
    [InlineData("landlord")]
    [InlineData("tenant")]
    [InlineData("currency")]
    [InlineData("capture")]
    [InlineData("dispute")]
    [InlineData("reversal")]
    public async Task RefundDepositAsync_RejectsAmbiguousOrMismatchedSource(string fault)
    {
        var lease = CreateTestLease();
        lease.Status = LeaseStatus.Expired;
        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(lease.Id)).ReturnsAsync(new LeaseAccessContext
        {
            LeaseId = lease.Id, TenantId = lease.TenantId, LandlordId = lease.LandlordId, PropertyId = lease.PropertyId
        });
        var (service, context) = CreateTestableService();
        using var db = context;
        var initial = CreateTestPayment(lease.Id, lease.TenantId, lease.LandlordId,
            PaymentStatus.Succeeded, PaymentType.InitialPayment, stripePiId: $"pi_{lease.Id:N}");
        initial.DepositAmount = 100;
        switch (fault)
        {
            case "processing":
            case "duplicate":
                var duplicate = CreateTestPayment(lease.Id, lease.TenantId, lease.LandlordId,
                    PaymentStatus.Succeeded, PaymentType.InitialPayment, stripePiId: $"pi_extra_{lease.Id:N}");
                duplicate.IdempotencyKey = Guid.NewGuid().ToString();
                duplicate.DepositAmount = 100;
                duplicate.RequiresReconciliation = fault == "duplicate";
                if (fault == "processing") duplicate.Status = PaymentStatus.Processing;
                db.Add(duplicate);
                break;
            case "landlord": initial.LandlordId = Guid.NewGuid(); break;
            case "tenant": initial.TenantId = Guid.NewGuid(); break;
            case "currency": initial.Currency = "usd"; break;
            case "capture": initial.AmountReceived = 50; break;
            case "dispute": initial.DisputeStatus = "needs_response"; break;
            case "reversal": initial.TransferReversed = 100; break;
        }
        db.AddRange(lease, initial);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RefundDepositAsync(lease.Id, 100, lease.LandlordId));
        Assert.Empty(service.CapturedRefundOptions);
        Assert.False(await db.Payments.AnyAsync(p => p.LeaseId == lease.Id && p.Type == PaymentType.DepositRefund));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExitAndDepositRequireSeparateAuthorizationsAndReconciliation(bool rentFirst)
    {
        var lease = CreateTestLease();
        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(lease.Id)).ReturnsAsync(new LeaseAccessContext
        {
            LeaseId = lease.Id, TenantId = lease.TenantId, LandlordId = lease.LandlordId, PropertyId = lease.PropertyId
        });
        var (service, context) = CreateTestableService();
        using var db = context;
        var initial = CreateTestPayment(lease.Id, lease.TenantId, lease.LandlordId,
            PaymentStatus.Succeeded, PaymentType.InitialPayment, stripePiId: $"pi_{lease.Id:N}");
        initial.DepositAmount = 100;
        initial.PlatformFee = 0;
        lease.Status = LeaseStatus.TerminatedEarly;
        var exit = new MutualExit
        {
            LeaseId = lease.Id, State = "Completed",
            PartiesJson = System.Text.Json.JsonSerializer.Serialize(new[] { new ExitParty(lease.LandlordId, "Landlord") }),
            ReturnsJson = System.Text.Json.JsonSerializer.Serialize(new[] { new ExitReturn(initial.Id, lease.TenantId, 50m, true) })
        };
        db.AddRange(lease, initial, exit);
        await db.SaveChangesAsync();
        var workflow = new MutualExitWorkflow(db, _notificationMock.Object, Mock.Of<ICatalogAccessService>(),
            Mock.Of<IServiceProvider>(), Mock.Of<ILogger<MutualExitWorkflow>>());
        async Task<bool> Offered()
        {
            var view = System.Text.Json.JsonSerializer.SerializeToElement(await workflow.ViewAsync(lease.Id, lease.LandlordId));
            return view.GetProperty("Returns")[0].GetProperty("CanReturn").GetBoolean();
        }
        Assert.True(await Offered());
        Task Rent() => service.ReturnExitRentAsync(lease.Id, lease.LandlordId, exit.Version, initial.Id, 50, null);
        Task Deposit() => service.RefundDepositAsync(lease.Id, 100, lease.LandlordId, lease.LifecycleVersion);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.ReturnExitRentAsync(lease.Id, lease.TenantId, exit.Version, initial.Id, 50, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReturnExitRentAsync(lease.Id, lease.LandlordId, exit.Version, initial.Id, 55, null));
        foreach (var rent in new[] { rentFirst, !rentFirst })
        {
            service.SetRefundResult(new Refund
            {
                Id = rent ? "re_rent" : "re_deposit", Amount = rent ? 5000 : 10000,
                Currency = "eur", Status = "succeeded", PaymentIntentId = initial.StripePaymentIntentId
            });
            await (rent ? Rent() : Deposit());
            Assert.False(await Offered());
            Assert.True(initial.RequiresReconciliation);
            await Assert.ThrowsAsync<InvalidOperationException>(Rent);
            await Assert.ThrowsAsync<InvalidOperationException>(Deposit);
            service.Refunds.Add(new Refund
            {
                Id = rent ? "re_rent" : "re_deposit", Amount = rent ? 5000 : 10000,
                Currency = "eur", Status = "succeeded", PaymentIntentId = initial.StripePaymentIntentId,
                Metadata = service.CapturedRefundOptions.Last().Metadata
            });
            var returned = service.Refunds.Sum(r => r.Amount);
            service.ChargeResult = new Charge
            {
                Id = "ch_both", PaymentIntentId = initial.StripePaymentIntentId, Amount = 85000, AmountCaptured = 85000,
                Paid = true, Currency = "eur", AmountRefunded = returned,
                Transfer = new Transfer { Id = "tr_1", Amount = 85000, AmountReversed = returned }
            };
            await service.ReconcileChargeAsync("ch_both");
            Assert.False(initial.RequiresReconciliation);
            Assert.Equal(!rent && !rentFirst, await Offered());
        }
        await Assert.ThrowsAsync<InvalidOperationException>(Rent);
        await Assert.ThrowsAsync<InvalidOperationException>(Deposit);
        Assert.Equal(150, initial.RefundedAmount);
        Assert.Equal(2, service.CapturedRefundOptions.Count);
        Assert.All(service.CapturedRefundOptions, o => Assert.Equal(initial.StripePaymentIntentId, o.PaymentIntent));
    }

    [Fact]
    public async Task RefundDepositAsync_OnlyReconciledFailureAllowsANewExplicitAttempt()
    {
        var lease = CreateTestLease();
        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(lease.Id)).ReturnsAsync(new LeaseAccessContext
        {
            LeaseId = lease.Id, TenantId = lease.TenantId, LandlordId = lease.LandlordId, PropertyId = lease.PropertyId
        });
        var (service, context) = CreateTestableService();
        using var db = context;
        var initial = CreateTestPayment(lease.Id, lease.TenantId, lease.LandlordId,
            PaymentStatus.Succeeded, PaymentType.InitialPayment, stripePiId: $"pi_{lease.Id:N}");
        initial.DepositAmount = 100;
        initial.PlatformFee = 0;
        db.AddRange(lease, initial);
        await db.SaveChangesAsync();
        Task Attempt(decimal amount, Guid? retry = null) =>
            service.RefundDepositAsync(lease.Id, amount, lease.LandlordId, lease.LifecycleVersion, retry);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Attempt(100));
        lease.Status = LeaseStatus.TerminatedEarly;
        lease.CoTenantId = Guid.NewGuid();
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Attempt(75));
        await DepositPolicy.ChangeAsync(db, lease, lease.LandlordId, "ProposeDeposit", null,
            "Vistoria", [new DepositItem("Dano", 25, "Fatura 123")]);
        await db.SaveChangesAsync();
        var proposal = await db.DepositSettlements.SingleAsync(x => x.LeaseId == lease.Id);
        await DepositPolicy.ChangeAsync(db, lease, lease.TenantId, "AcceptDeposit", proposal.Id, null, null);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Attempt(75));
        await DepositPolicy.ChangeAsync(db, lease, lease.CoTenantId.Value, "AcceptDeposit", proposal.Id, null, null);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Attempt(100));
        Assert.Empty(service.CapturedRefundOptions);
        var failure = new Refund
        {
            Id = "re_failed", Amount = 7500, Status = "failed", Currency = "eur", PaymentIntentId = initial.StripePaymentIntentId
        };
        service.SetRefundResult(failure);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Attempt(75));
        var refund = await db.Payments.SingleAsync(x => x.LeaseId == lease.Id && x.Type == PaymentType.DepositRefund);
        service.ChargeResult = new Charge
        {
            Id = "ch_deposit", PaymentIntentId = initial.StripePaymentIntentId, Amount = 85000, AmountCaptured = 85000,
            Paid = true, Currency = "eur", Transfer = new Transfer { Id = "tr_1", Amount = 85000 }
        };
        service.Refunds.Add(failure);
        await service.ReconcileChargeAsync("ch_deposit");
        Assert.Null(refund.FailedRefundVerifiedAt);
        failure.Metadata = service.CapturedRefundOptions.Single().Metadata;
        await service.ReconcileChargeAsync("ch_deposit");
        Assert.NotNull(refund.FailedRefundVerifiedAt);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Attempt(75));
        Assert.Single(service.CapturedRefundOptions);
        service.SetRefundResult(new Refund
        {
            Id = "re_retry", Amount = 7500, Currency = "eur", Status = "succeeded", PaymentIntentId = initial.StripePaymentIntentId
        });
        await Attempt(75, refund.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Attempt(75, refund.Id));
        Assert.Equal(2, service.CapturedRefundOptions.Count);
        Assert.Equal(75, initial.RefundedAmount);
        Assert.Single(db.Payments.Where(p => p.LeaseId == lease.Id && p.Type == PaymentType.DepositRefund && p.PaidAt != null));
    }

    [Fact]
    public async Task RefundDepositAsync_DoesNotRefundApplicationFee()
    {
        // Arrange — the deposit is untaxed (PlatformFee = 0 on the deposit portion),
        // so the deposit refund must NOT set RefundApplicationFee.
        var lease = CreateTestLease();
        lease.Status = LeaseStatus.Expired;
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        _leaseAccessMock.Setup(l => l.GetLeaseAccessContextAsync(lease.Id)).ReturnsAsync(new LeaseAccessContext
        {
            LeaseId = lease.Id,
            TenantId = tenantId,
            LandlordId = landlordId,
            PropertyId = lease.PropertyId,
            MonthlyRent = lease.MonthlyRent,
            AdvanceRentMonths = 0,
            LeaseStatus = "Active"
        });

        var (service, context) = CreateTestableService();
        context.Leases.Add(lease);

        var initialPayment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, type: PaymentType.InitialPayment, stripePiId: "pi_deposit_refund");
        initialPayment.Amount = 2050m;
        initialPayment.DepositAmount = 1200m;
        context.Payments.Add(initialPayment);
        await context.SaveChangesAsync();

        var objection = new LeaseDispute
        {
            LeaseId = lease.Id, DecisionId = Guid.NewGuid(), OpenedById = tenantId,
            Kind = "Deposit", IssueReason = "Deduction", DisputedAmount = 100
        };
        context.Add(objection);
        await context.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RefundDepositAsync(lease.Id, 1200m, landlordId));
        Assert.Empty(service.CapturedRefundOptions);
        objection.ResolvedAt = DateTime.UtcNow;
        await context.SaveChangesAsync();
        Assert.Empty(service.CapturedRefundOptions);

        // Only a separate instruction from the landlord may initiate a refund.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RefundDepositAsync(lease.Id, 1200m, tenantId));
        var result = await service.RefundDepositAsync(lease.Id, 1200m, landlordId);

        // Assert — no fee flag on deposit refunds (fee never charged on deposits).
        var refundOptions = Assert.Single(service.CapturedRefundOptions);
        Assert.Equal("pi_deposit_refund", refundOptions.PaymentIntent);
        Assert.Equal(120000, refundOptions.Amount);
        Assert.NotEqual(true, refundOptions.RefundApplicationFee);
        Assert.True(refundOptions.ReverseTransfer);

        var refundRecord = await context.Payments
            .Where(p => p.LeaseId == lease.Id && p.Type == PaymentType.DepositRefund)
            .SingleAsync();
        Assert.Equal(-1200m, refundRecord.Amount);
        Assert.Equal(0m, refundRecord.PlatformFee);
        var updated = await context.Payments.FindAsync(initialPayment.Id);
        Assert.Equal(PaymentStatus.PartiallyRefunded, updated!.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RefundDepositAsync(lease.Id, 1200m, landlordId));
        Assert.Single(service.CapturedRefundOptions);

        context.Dispose();
    }

    // ===================================================================
    // I. Webhook handler tests — HandlePaymentProcessingAsync
    // ===================================================================

    [Fact]
    public async Task HandlePaymentProcessingAsync_UpdatesStatusToProcessing()
    {
        // Arrange
        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            StripePaymentIntentId = "pi_processing_1",
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Pending
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentProcessingAsync("pi_processing_1");

        // Assert
        var updated = await context.Payments.FindAsync(payment.Id);
        Assert.NotNull(updated);
        Assert.Equal(PaymentStatus.Processing, updated!.Status);

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentProcessingAsync_AlreadySucceeded_NoOverwrite()
    {
        // Arrange
        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            StripePaymentIntentId = "pi_processing_success",
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Succeeded,
            PaidAt = DateTime.UtcNow.AddHours(-1)
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentProcessingAsync("pi_processing_success");

        // Assert — status should still be Succeeded
        var updated = await context.Payments.FindAsync(payment.Id);
        Assert.NotNull(updated);
        Assert.Equal(PaymentStatus.Succeeded, updated!.Status);
        Assert.NotNull(updated.PaidAt);

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentProcessingAsync_AlreadyRefunded_NoOverwrite()
    {
        // Arrange
        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            StripePaymentIntentId = "pi_processing_refunded",
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Refunded,
            PaidAt = DateTime.UtcNow.AddHours(-2)
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentProcessingAsync("pi_processing_refunded");

        // Assert — status should stay Refunded
        var updated = await context.Payments.FindAsync(payment.Id);
        Assert.NotNull(updated);
        Assert.Equal(PaymentStatus.Refunded, updated!.Status);

        context.Dispose();
    }

    // ===================================================================
    // J. Webhook handler tests — HandlePaymentCanceledAsync
    // ===================================================================

    [Fact]
    public async Task HandlePaymentCanceledAsync_UpdatesStatusToFailed()
    {
        // Arrange
        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            StripePaymentIntentId = "pi_cancel_1",
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Pending
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentCanceledAsync("pi_cancel_1");

        // Assert
        var updated = await context.Payments.FindAsync(payment.Id);
        Assert.NotNull(updated);
        Assert.Equal(PaymentStatus.Failed, updated!.Status);
        Assert.Contains("cancelado", updated.FailureReason ?? "");

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentCanceledAsync_AlreadyFailed_NoOverwrite()
    {
        // Arrange
        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            StripePaymentIntentId = "pi_cancel_failed",
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Failed,
            FailureReason = "fundos insuficientes"
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentCanceledAsync("pi_cancel_failed");

        // Assert — original failure reason should be preserved
        var updated = await context.Payments.FindAsync(payment.Id);
        Assert.NotNull(updated);
        Assert.Equal(PaymentStatus.Failed, updated!.Status);
        Assert.Equal("fundos insuficientes", updated.FailureReason);

        context.Dispose();
    }

    [Fact]
    public async Task HandlePaymentCanceledAsync_AlreadyRefunded_NoOverwrite()
    {
        // Arrange
        var (service, context) = CreateTestableService();

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            StripePaymentIntentId = "pi_cancel_refunded",
            Type = PaymentType.MonthlyRent,
            Amount = 850m,
            PlatformFee = 30m,
            LandlordAmount = 820m,
            RentAmount = 850m,
            Currency = "eur",
            Status = PaymentStatus.Refunded
        };
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        await service.HandlePaymentCanceledAsync("pi_cancel_refunded");

        // Assert — status should stay Refunded
        var updated = await context.Payments.FindAsync(payment.Id);
        Assert.NotNull(updated);
        Assert.Equal(PaymentStatus.Refunded, updated!.Status);

        context.Dispose();
    }

    // ===================================================================
    // K. Receipt generation tests
    // ===================================================================

    [Fact]
    public async Task GenerateReceiptAsync_AuthorizedUser_ReturnsPdf()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();

        var payment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, stripePiId: "pi_receipt_ok");
        context.Leases.Add(lease);
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        var pdfBytes = await service.GenerateReceiptAsync(payment.Id, tenantId);

        // Assert
        Assert.NotNull(pdfBytes);
        Assert.True(pdfBytes.Length > 0, "Receipt PDF should not be empty");

        context.Dispose();
    }

    [Fact]
    public async Task InitialMovementShowsAdvancesDepositAndRefundSeparately()
    {
        var lease = CreateTestLease();
        var (service, context) = CreateTestableService();
        using var db = context;
        var payment = CreateTestPayment(lease.Id, lease.TenantId, lease.LandlordId,
            PaymentStatus.PartiallyRefunded, PaymentType.InitialPayment);
        payment.AdvanceRentAmount = 850m;
        payment.DepositAmount = 200m;
        payment.Amount = 1900m;
        payment.RefundedAmount = 50m;
        context.Leases.Add(lease);
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        var text = ExtractPdfText(await service.GenerateReceiptAsync(payment.Id, lease.LandlordId));
        Assert.Contains("Adiantamento", text);
        Assert.Contains("Caução", text);
        Assert.Contains("Reembolso parcial", text);
    }

    [Fact]
    public async Task GenerateReceiptAsync_UnauthorizedUser_Throws()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();

        var payment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, stripePiId: "pi_receipt_unauth");
        context.Leases.Add(lease);
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        var randomUserId = Guid.NewGuid();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => service.GenerateReceiptAsync(payment.Id, randomUserId));
        Assert.Contains("permissão", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task GenerateReceiptAsync_NonSucceededPayment_Throws()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();

        var payment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Pending, stripePiId: "pi_receipt_pending");
        context.Leases.Add(lease);
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.GenerateReceiptAsync(payment.Id, tenantId));
        Assert.Contains("Comprovativo disponível apenas", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task GenerateReceiptAsync_IncludesBothNifsAndFiscalDisclaimer()
    {
        // Arrange
        var lease = CreateTestLease();
        lease.TenantNif = "234567899";
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        _userServiceMock.Setup(u => u.GetProfileAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, Name = "Inquilino Teste", Nif = "234567899" });
        _userServiceMock.Setup(u => u.GetProfileAsync(landlordId))
            .ReturnsAsync(new User { Id = landlordId, Name = "Senhorio Teste", Nif = "501468617" });

        var (service, context) = CreateTestableService();

        var payment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, stripePiId: "pi_receipt_nifs");
        context.Leases.Add(lease);
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        var pdfBytes = await service.GenerateReceiptAsync(payment.Id, tenantId);
        var text = ExtractPdfText(pdfBytes);

        // Assert
        Assert.Contains("234567899", text); // tenant NIF
        Assert.Contains("501468617", text); // landlord NIF
        // QuestPDF renders the "ti" pair as a ligature glyph, which PDF text extraction
        // cannot recover, so assert on ligature-free fragments of the disclaimer.
        Assert.Contains("Comprova", text);
        Assert.Contains("de movimento", text);
        Assert.DoesNotContain("Recibo de Renda", text);
        Assert.Contains("Documento informa", text);
        Assert.Contains("Não subs", text);
        Assert.Contains("recibo de renda eletrónico a emi", text);
        Assert.Contains("no Portal das Finanças.", text);

        context.Dispose();
    }

    [Fact]
    public async Task GenerateReceiptAsync_UsesLeaseTenantNifWhenProfileHasNone()
    {
        // Arrange
        var lease = CreateTestLease();
        lease.TenantNif = "234567899";
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        _userServiceMock.Setup(u => u.GetProfileAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, Name = "Inquilino Teste" });
        _userServiceMock.Setup(u => u.GetProfileAsync(landlordId))
            .ReturnsAsync(new User { Id = landlordId, Name = "Senhorio Teste" });

        var (service, context) = CreateTestableService();

        var payment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, stripePiId: "pi_receipt_lease_nif");
        context.Leases.Add(lease);
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        var pdfBytes = await service.GenerateReceiptAsync(payment.Id, tenantId);
        var text = ExtractPdfText(pdfBytes);

        // Assert — tenant NIF comes from the lease snapshot; landlord without NIF shows a dash
        Assert.Contains("NIF: 234567899", text);
        Assert.Contains("NIF: —", text);

        context.Dispose();
    }

    private static string ExtractPdfText(byte[] pdfBytes)
    {
        var lib = DocLib.Instance;
        using var docReader = lib.GetDocReader(pdfBytes, new PageDimensions(1));
        using var pageReader = docReader.GetPageReader(0); // Docnet page index is 0-based
        // Collapse whitespace: QuestPDF wraps long sentences across lines in the PDF.
        return System.Text.RegularExpressions.Regex.Replace(pageReader.GetText(), @"\s+", " ");
    }

    // ===================================================================
    // L. Client secret tests
    // ===================================================================

    [Fact]
    public async Task GetPaymentClientSecretAsync_PendingPayment_ReturnsSecret()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();

        var payment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Pending, stripePiId: "pi_client_secret_ok");
        context.Leases.Add(lease);
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        service.SetGetResult(new PaymentIntent
        {
            Id = "pi_client_secret_ok",
            Amount = 85000,
            Currency = "eur",
            Status = "requires_action",
            ClientSecret = "pi_client_secret_ok_secret_abc123"
        });

        // Act
        var secret = await service.GetPaymentClientSecretAsync(payment.Id, tenantId);

        // Assert
        Assert.Equal("pi_client_secret_ok_secret_abc123", secret);

        context.Dispose();
    }

    [Fact]
    public async Task GetPaymentClientSecretAsync_PendingPaymentWithPendingPrefix_ReturnsNull()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();

        var payment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Pending, stripePiId: "pending_123");
        context.Leases.Add(lease);
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        var secret = await service.GetPaymentClientSecretAsync(payment.Id, tenantId);

        // Assert
        Assert.Null(secret);

        context.Dispose();
    }

    [Fact]
    public async Task GetPaymentClientSecretAsync_SucceededPayment_ReturnsNull()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();

        var payment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Succeeded, stripePiId: "pi_succeeded_no_secret");
        context.Leases.Add(lease);
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        // Act
        var secret = await service.GetPaymentClientSecretAsync(payment.Id, tenantId);

        // Assert
        Assert.Null(secret);

        context.Dispose();
    }

    [Fact]
    public async Task GetPaymentClientSecretAsync_UnauthorizedUser_Throws()
    {
        // Arrange
        var lease = CreateTestLease();
        var tenantId = lease.TenantId;
        var landlordId = lease.LandlordId;

        var (service, context) = CreateTestableService();

        var payment = CreateTestPayment(lease.Id, tenantId, landlordId,
            status: PaymentStatus.Pending, stripePiId: "pi_secret_unauth");
        context.Leases.Add(lease);
        context.Payments.Add(payment);
        await context.SaveChangesAsync();

        var randomUserId = Guid.NewGuid();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => service.GetPaymentClientSecretAsync(payment.Id, randomUserId));
        Assert.Contains("Sem permissão", ex.Message);

        context.Dispose();
    }
}
