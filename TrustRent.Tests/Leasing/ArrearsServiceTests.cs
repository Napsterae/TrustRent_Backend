using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

/// <summary>
/// Testes unitários do motor legal de rendas em atraso (mora) — CC arts. 1041.º, 1083.º e 1084.º:
/// - Período de tolerância de 8 dias (dia 8 ok / dia 9 em mora)
/// - Indemnização legal de 20% (configurável enable/disable)
/// - Mapa de mora (acumulação em 3 meses, consecutivos, retries por IdempotencyKey)
/// - Elegibilidade para resolução por incumprimento aos 3 meses exatos
/// - Direito de sanação único por contrato (segunda tentativa rejeitada)
/// </summary>
public class ArrearsServiceTests
{
    private readonly Mock<INotificationService> _notificationMock = new();

    private static LeasingDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new LeasingDbContext(options);
    }

    private ArrearsService CreateService(
        LeasingDbContext db,
        int graceDays = 8,
        decimal indemnityPercent = 20m,
        bool indemnityEnabled = true,
        int resolutionArrearsMonths = 3,
        int cureDays = 30)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lease:RentGraceDays"] = graceDays.ToString(),
                ["Lease:LatePaymentIndemnityPercent"] = indemnityPercent.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Lease:LatePaymentIndemnityEnabled"] = indemnityEnabled.ToString(),
                ["Lease:BreachResolutionArrearsMonths"] = resolutionArrearsMonths.ToString(),
                ["Lease:BreachCureDays"] = cureDays.ToString()
            })
            .Build();

        return new ArrearsService(
            db,
            _notificationMock.Object,
            config,
            Mock.Of<ILogger<ArrearsService>>());
    }

    private static Lease CreateActiveLease(DateTime startDate, decimal monthlyRent = 800m, int advanceRentMonths = 0, DateTime? endDate = null)
        => new()
        {
            Id = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Active,
            MonthlyRent = monthlyRent,
            Deposit = monthlyRent * 2,
            AdvanceRentMonths = advanceRentMonths,
            DurationMonths = 24,
            StartDate = startDate,
            EndDate = endDate ?? startDate.AddMonths(24),
            AllowsRenewal = true,
            IsRegisteredWithTaxAuthority = true,
            ContractType = "Official"
        };

    private static Payment CreateMonthlyPayment(
        Lease lease,
        int year,
        int month,
        PaymentStatus status,
        DateTime? paidAt = null,
        DateTime? createdAt = null,
        string? idempotencyKey = null)
        => new()
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            TenantId = lease.TenantId,
            LandlordId = lease.LandlordId,
            StripePaymentIntentId = $"pi_{Guid.NewGuid():N}",
            IdempotencyKey = idempotencyKey ?? $"rent_{lease.Id}_{lease.TenantId}_{year:D4}-{month:D2}",
            Type = PaymentType.MonthlyRent,
            Amount = lease.MonthlyRent,
            RentAmount = lease.MonthlyRent,
            LandlordAmount = lease.MonthlyRent,
            Currency = "eur",
            Status = status,
            PaidAt = paidAt,
            CreatedAt = createdAt ?? new DateTime(year, month, lease.StartDate.Day, 6, 0, 0, DateTimeKind.Utc)
        };

    // ===================================================================
    // 1. Grace boundary (CC art. 1041.º n.º 2): day 8 ok / day 9 late
    // ===================================================================

    [Fact]
    public void ComputeLedger_Day8Unpaid_IsWithinGrace_NotLateAndZeroIndemnity()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        // StartDate Jan 1 -> first billable due date is Feb 1 (Jan covered by initial payment)
        var lease = CreateActiveLease(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1000m);

        // Day 8 after Feb 1 = Feb 9
        var asOfDay8 = new DateTime(2026, 2, 9, 12, 0, 0, DateTimeKind.Utc);
        var ledger = service.ComputeLedger(lease, Array.Empty<Payment>(), asOfDay8);

        Assert.False(ledger.IsLate);
        Assert.Equal(1, ledger.CumulativeUnpaidMonths);
        Assert.Equal(0, ledger.LateUnpaidMonths);
        Assert.Equal(0m, ledger.TotalArrearsAmount);
        Assert.Equal(0m, ledger.IndemnityAmount);
        Assert.False(ledger.LandlordMayRefuseSubsequentRent);
        Assert.False(ledger.IsResolutionEligible);

        var period = Assert.Single(ledger.UnpaidMonths);
        Assert.Equal("2026-02", period.Period);
        Assert.Equal(0, period.DaysOverdue);
        Assert.False(period.IsLate);
    }

    [Fact]
    public void ComputeLedger_Day9Unpaid_EntersLateStateAndApplies20PercentIndemnity()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var lease = CreateActiveLease(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1000m);

        // Day 9 after Feb 1 = Feb 10
        var asOfDay9 = new DateTime(2026, 2, 10, 12, 0, 0, DateTimeKind.Utc);
        var ledger = service.ComputeLedger(lease, Array.Empty<Payment>(), asOfDay9);

        Assert.True(ledger.IsLate);
        Assert.Equal(1, ledger.CumulativeUnpaidMonths);
        Assert.Equal(1, ledger.LateUnpaidMonths);
        Assert.Equal(1000m, ledger.TotalArrearsAmount);
        Assert.Equal(200m, ledger.IndemnityAmount); // 20% of 1000
        Assert.True(ledger.LandlordMayRefuseSubsequentRent);
        Assert.False(ledger.IsResolutionEligible);

        var period = Assert.Single(ledger.UnpaidMonths);
        Assert.Equal("2026-02", period.Period);
        Assert.Equal(1000m, period.Amount);
        Assert.Equal(9, period.DaysOverdue);
        Assert.True(period.IsLate);
    }

    [Fact]
    public void ComputeLedger_PaidWithinDay8_NoPenaltyAndNoArrears()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var lease = CreateActiveLease(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1000m);
        var paidDay8 = CreateMonthlyPayment(lease, 2026, 2, PaymentStatus.Succeeded,
            paidAt: new DateTime(2026, 2, 9, 10, 0, 0, DateTimeKind.Utc));

        var ledger = service.ComputeLedger(lease, new[] { paidDay8 }, new DateTime(2026, 2, 15, 0, 0, 0, DateTimeKind.Utc));

        Assert.False(ledger.IsLate);
        Assert.Empty(ledger.UnpaidMonths);
        Assert.Equal(0, ledger.CumulativeUnpaidMonths);
        Assert.Equal(0m, ledger.IndemnityAmount);
    }

    [Fact]
    public async Task UpdateLateStatesAsync_Day8DoesNotMarkLate_Day9MarksLeaseAndPaymentLate()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var lease = CreateActiveLease(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 900m);
        var failedPayment = CreateMonthlyPayment(lease, 2026, 2, PaymentStatus.Failed);
        db.Leases.Add(lease);
        db.Payments.Add(failedPayment);
        await db.SaveChangesAsync();

        // Day 8: still in grace
        await service.UpdateLateStatesAsync(new DateTime(2026, 2, 9, 8, 0, 0, DateTimeKind.Utc));
        Assert.Null(lease.LateSince);
        Assert.Null(failedPayment.MarkedLateAt);

        // Day 9: transitions into mora
        await service.UpdateLateStatesAsync(new DateTime(2026, 2, 10, 8, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new DateTime(2026, 2, 10, 0, 0, 0, DateTimeKind.Utc), lease.LateSince);
        Assert.NotNull(failedPayment.MarkedLateAt);

        _notificationMock.Verify(n => n.SendNotificationAsync(
            lease.TenantId, "RentLate", It.IsAny<string>(), lease.Id), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            lease.LandlordId, "RentLate", It.IsAny<string>(), lease.Id), Times.Once);
    }

    // ===================================================================
    // 2. Indemnity computation with enable/disable flag
    // ===================================================================

    [Theory]
    [InlineData(true, 20, 850, 170)]
    [InlineData(false, 20, 850, 0)]
    [InlineData(true, 15, 1000, 150)]
    public void ComputeLedger_IndemnityRespectsEnableFlagAndPercent(
        bool enabled, decimal percent, decimal rent, decimal expectedIndemnity)
    {
        using var db = CreateContext();
        var service = CreateService(db, graceDays: 8, indemnityPercent: percent, indemnityEnabled: enabled);
        var lease = CreateActiveLease(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), rent);

        var ledger = service.ComputeLedger(lease, Array.Empty<Payment>(), new DateTime(2026, 2, 15, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(enabled, ledger.IndemnityEnabled);
        Assert.Equal(percent, ledger.IndemnityPercent);
        Assert.Equal(expectedIndemnity, ledger.IndemnityAmount);
    }

    // ===================================================================
    // 3. Arrears accumulation across 3 months & retry period matching
    // ===================================================================

    [Fact]
    public void ComputeLedger_AccumulatesAcrossThreeMonths_WithConsecutiveAndDaysOverdue()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        // Starts Jan 1 -> billable months: Feb, Mar, Apr
        var lease = CreateActiveLease(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 750m);

        var asOf = new DateTime(2026, 4, 15, 0, 0, 0, DateTimeKind.Utc);
        var ledger = service.ComputeLedger(lease, Array.Empty<Payment>(), asOf);

        Assert.Equal(3, ledger.CumulativeUnpaidMonths);
        Assert.Equal(3, ledger.LateUnpaidMonths);
        Assert.Equal(3, ledger.ConsecutiveMissedMonths);
        Assert.Equal(2250m, ledger.TotalArrearsAmount);
        Assert.Equal(450m, ledger.IndemnityAmount); // 20% of 2250
        Assert.True(ledger.IsResolutionEligible);
        Assert.Equal(3, ledger.UnpaidMonths.Count);
        Assert.Equal(new[] { "2026-02", "2026-03", "2026-04" }, ledger.UnpaidMonths.Select(m => m.Period).ToArray());
        Assert.All(ledger.UnpaidMonths, m => Assert.Equal(750m, m.Amount));
        Assert.Equal((asOf - new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc)).Days, ledger.UnpaidMonths[0].DaysOverdue);
        Assert.Equal((asOf - new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)).Days, ledger.UnpaidMonths[1].DaysOverdue);
        Assert.Equal((asOf - new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc)).Days, ledger.UnpaidMonths[2].DaysOverdue);
    }

    [Fact]
    public void ComputeLedger_LateRetryInNextMonth_CreditsOriginalPeriodViaIdempotencyKey()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var lease = CreateActiveLease(new DateTime(2026, 1, 25, 0, 0, 0, DateTimeKind.Utc), 800m);

        // Feb 25 due payment failed, retry +14 days ran on Mar 11 (CreatedAt in March!)
        var febRetrySucceeded = CreateMonthlyPayment(
            lease, 2026, 2, PaymentStatus.Succeeded,
            paidAt: new DateTime(2026, 3, 11, 6, 0, 0, DateTimeKind.Utc),
            createdAt: new DateTime(2026, 3, 11, 6, 0, 0, DateTimeKind.Utc),
            idempotencyKey: $"rent_{lease.Id}_{lease.TenantId}_2026-02_r3");

        var ledger = service.ComputeLedger(lease, new[] { febRetrySucceeded }, new DateTime(2026, 4, 10, 0, 0, 0, DateTimeKind.Utc));

        // Feb was paid by the March retry; March (due Mar 25) is unpaid and late as of Apr 10
        var unpaid = Assert.Single(ledger.UnpaidMonths);
        Assert.Equal("2026-03", unpaid.Period);
        Assert.Equal(1, ledger.CumulativeUnpaidMonths);
        Assert.Equal(1, ledger.ConsecutiveMissedMonths);
    }

    // ===================================================================
    // 4. Resolution eligibility at exactly 3 months (CC art. 1083.º n.º 2 a))
    // ===================================================================

    [Fact]
    public async Task RequestBreachResolution_BelowThreeLateMonths_IsRejected()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        // StartDate so billable months up to today are 2 late + 1 within grace:
        // Use a fixed start date relative to UtcNow.Date to test GetArrearsLedgerAsync & RequestBreachResolutionAsync.
        var today = DateTime.UtcNow.Date;
        // Pick start date 3 months ago on today's day (so 3rd billable month is due TODAY -> still within 8-day grace!)
        var startDate = new DateTime(today.AddMonths(-3).Year, today.AddMonths(-3).Month, Math.Min(today.Day, 28), 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 800m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var ledger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.NotNull(ledger);
        Assert.Equal(3, ledger!.CumulativeUnpaidMonths);
        Assert.Equal(2, ledger.LateUnpaidMonths); // 3rd month is still within 8-day grace!
        Assert.False(ledger.IsResolutionEligible);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "3 meses", "127.0.0.1", "test"));
    }

    [Fact]
    public async Task RequestBreachResolution_AtExactlyThreeLateMonths_CreatesBreachRequestWithEvidence()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        // 3 billable months all past the 8-day grace period:
        // StartDate = (today - 10 days) minus 3 months -> billable months at -2m, -1m, 0m (all >= 10 days overdue!)
        var dueAnchor = today.AddDays(-10);
        var startDate = new DateTime(dueAnchor.AddMonths(-3).Year, dueAnchor.AddMonths(-3).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 1000m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var ledger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.NotNull(ledger);
        Assert.Equal(3, ledger!.LateUnpaidMonths);
        Assert.True(ledger.IsResolutionEligible);
        Assert.False(ledger.CureUsed);
        Assert.Null(ledger.CureDeadline);

        var req = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Rendas em atraso", "ip", "ua");

        Assert.Equal("BreachResolution", req.TerminationType);
        Assert.Equal("Pending", req.Status);
        Assert.NotNull(req.CureDeadline);
        Assert.Equal(600m, req.IndemnificationAmount); // 20% of 3 * 1000
        Assert.True(req.IndemnificationRequired);
        Assert.False(string.IsNullOrWhiteSpace(req.ArrearsEvidence));

        using var evidenceDoc = JsonDocument.Parse(req.ArrearsEvidence!);
        Assert.Equal(3, evidenceDoc.RootElement.GetProperty("LateMonths").GetInt32());
        Assert.Equal(3000m, evidenceDoc.RootElement.GetProperty("TotalArrears").GetDecimal());
        Assert.Equal(3, evidenceDoc.RootElement.GetProperty("Months").GetArrayLength());

        var afterLedger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.Equal(req.CureDeadline, afterLedger!.CureDeadline);
        Assert.NotNull(afterLedger.PendingBreachResolution);
    }

    // ===================================================================
    // 5. Cure-once enforcement (CC art. 1084.º)
    // ===================================================================

    [Fact]
    public async Task CureBreachResolution_TenantCureOnce_MarksCuredAndRejectsSecondAttempt()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var dueAnchor = today.AddDays(-10);
        var startDate = new DateTime(dueAnchor.AddMonths(-3).Year, dueAnchor.AddMonths(-3).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 800m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var breachReq = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua");

        // Cannot cure while arrears are still unpaid
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CureBreachResolutionAsync(lease.Id, lease.TenantId, "ip", "ua"));

        // Pay all 3 billable months
        var ledgerBeforeCure = await service.GetArrearsLedgerAsync(lease.Id);
        foreach (var m in ledgerBeforeCure!.UnpaidMonths)
        {
            db.Payments.Add(CreateMonthlyPayment(lease, m.Year, m.Month, PaymentStatus.Succeeded, paidAt: DateTime.UtcNow));
        }
        await db.SaveChangesAsync();

        // First cure succeeds
        await service.CureBreachResolutionAsync(lease.Id, lease.TenantId, "ip", "ua");

        Assert.Equal("Cured", breachReq.Status);
        Assert.NotNull(breachReq.CuredAt);
        Assert.True(lease.BreachCureUsed);
        Assert.NotNull(lease.BreachCureUsedAt);
        Assert.Null(lease.LateSince);

        var ledgerAfterCure = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.True(ledgerAfterCure!.CureUsed);
        Assert.Null(ledgerAfterCure.CureDeadline);

        // Second cure attempt is rejected immediately
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CureBreachResolutionAsync(lease.Id, lease.TenantId, "ip", "ua"));
        Assert.Contains("uma vez", ex.Message);

        // Even if a second BreachResolution is opened later, tenant CANNOT cure a second time
        db.LeaseTerminationRequests.Add(new LeaseTerminationRequest
        {
            LeaseId = lease.Id,
            RequestedById = lease.LandlordId,
            TerminationType = "BreachResolution",
            Status = "Pending",
            RequestedAt = DateTime.UtcNow,
            CureDeadline = DateTime.UtcNow.AddDays(30)
        });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CureBreachResolutionAsync(lease.Id, lease.TenantId, "ip", "ua"));
    }

    [Fact]
    public async Task CureBreachResolution_LandlordOrAdminConfirmation_SettlesArrearsAndConsumesCureRight()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var dueAnchor = today.AddDays(-10);
        var startDate = new DateTime(dueAnchor.AddMonths(-3).Year, dueAnchor.AddMonths(-3).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 900m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var req = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua");

        // Landlord confirms off-platform payment of arrears + 20% indemnity
        await service.CureBreachResolutionAsync(
            lease.Id, lease.LandlordId, "ip", "ua",
            isAdmin: false, confirmationNote: "Transferência bancária confirmada com 20%");

        Assert.Equal("Cured", req.Status);
        Assert.True(lease.BreachCureUsed);

        var ledger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.Equal(0, ledger!.CumulativeUnpaidMonths);
        Assert.False(ledger.IsLate);
        Assert.True(ledger.CureUsed);

        // Second confirmation by admin is also rejected (cure-once enforced)
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CureBreachResolutionAsync(lease.Id, Guid.NewGuid(), "ip", "ua", isAdmin: true));
    }

    [Fact]
    public async Task DailyMaintenanceJob_ExpiredCureDeadlineUnpaid_TerminatesLease()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var dueAnchor = today.AddDays(-10);
        var startDate = new DateTime(dueAnchor.AddMonths(-3).Year, dueAnchor.AddMonths(-3).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 800m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var req = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua");
        req.CureDeadline = DateTime.UtcNow.AddDays(-1);
        req.ProposedTerminationDate = req.CureDeadline.Value;
        await db.SaveChangesAsync();

        var reviewMock = new Mock<IReviewService>();
        reviewMock.Setup(r => r.ProcessExpiredReviewsAsync()).Returns(Task.CompletedTask);
        var job = new DailyMaintenanceJob(
            db,
            reviewMock.Object,
            _notificationMock.Object,
            Mock.Of<IStripePaymentService>(),
            Mock.Of<IMonthlyRentCollectionJob>(),
            Mock.Of<ILogger<DailyMaintenanceJob>>(),
            new ConfigurationBuilder().Build(),
            service);

        await job.ExecuteAsync();

        Assert.Equal(LeaseStatus.TerminatedEarly, lease.Status);
        Assert.Equal("Completed", req.Status);
    }

    // ===================================================================
    // 6. B1 regression: in-grace current month must NOT block cure
    // ===================================================================

    [Fact]
    public async Task DailyMaintenanceJob_LateMonthsPaid_CurrentMonthWithinGraceAtDeadline_CuresInsteadOfTerminating()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        // StartDate 4 months ago on today's day (clamped to 28):
        // Billable months are -3m, -2m, -1m (all late) and 0m (due TODAY -> within 8-day grace).
        var dueDay = Math.Min(today.Day, 28);
        var startDate = new DateTime(today.AddMonths(-4).Year, today.AddMonths(-4).Month, dueDay, 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 800m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var initialLedger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.Equal(3, initialLedger!.LateUnpaidMonths);
        Assert.Equal(4, initialLedger.CumulativeUnpaidMonths);

        var req = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua");
        req.CureDeadline = DateTime.UtcNow.AddMinutes(-5);
        req.ProposedTerminationDate = req.CureDeadline.Value;

        // Tenant pays all 3 late months inside the cure window; current month (due today) is still within grace
        foreach (var lateMonth in initialLedger.UnpaidMonths.Where(m => m.IsLate))
        {
            db.Payments.Add(CreateMonthlyPayment(lease, lateMonth.Year, lateMonth.Month, PaymentStatus.Succeeded, paidAt: DateTime.UtcNow));
        }
        await db.SaveChangesAsync();

        var reviewMock = new Mock<IReviewService>();
        reviewMock.Setup(r => r.ProcessExpiredReviewsAsync()).Returns(Task.CompletedTask);
        var job = new DailyMaintenanceJob(
            db,
            reviewMock.Object,
            _notificationMock.Object,
            Mock.Of<IStripePaymentService>(),
            Mock.Of<IMonthlyRentCollectionJob>(),
            Mock.Of<ILogger<DailyMaintenanceJob>>(),
            new ConfigurationBuilder().Build(),
            service);

        await job.ExecuteAsync();

        Assert.Equal(LeaseStatus.Active, lease.Status);
        Assert.Equal("Cured", req.Status);
        Assert.True(lease.BreachCureUsed);
        Assert.Null(lease.LateSince);
    }

    [Fact]
    public async Task CureBreachResolution_And_AutoCure_WhenOnlyInGraceMonthRemains_Succeeds()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var dueDay = Math.Min(today.Day, 28);
        var startDate = new DateTime(today.AddMonths(-4).Year, today.AddMonths(-4).Month, dueDay, 0, 0, 0, DateTimeKind.Utc);

        // 1) Tenant self-cure path
        var leaseSelfCure = CreateActiveLease(startDate, 800m);
        db.Leases.Add(leaseSelfCure);
        await db.SaveChangesAsync();

        var req1 = await service.RequestBreachResolutionAsync(leaseSelfCure.Id, leaseSelfCure.LandlordId, "Mora", "ip", "ua");
        var ledger1 = await service.GetArrearsLedgerAsync(leaseSelfCure.Id);
        foreach (var lateMonth in ledger1!.UnpaidMonths.Where(m => m.IsLate))
        {
            db.Payments.Add(CreateMonthlyPayment(leaseSelfCure, lateMonth.Year, lateMonth.Month, PaymentStatus.Succeeded, paidAt: DateTime.UtcNow));
        }
        await db.SaveChangesAsync();

        await service.CureBreachResolutionAsync(leaseSelfCure.Id, leaseSelfCure.TenantId, "ip", "ua");
        Assert.Equal("Cured", req1.Status);
        Assert.True(leaseSelfCure.BreachCureUsed);

        // 2) Auto-cure path in UpdateLateStatesAsync
        var leaseAutoCure = CreateActiveLease(startDate, 800m);
        db.Leases.Add(leaseAutoCure);
        await db.SaveChangesAsync();

        var req2 = await service.RequestBreachResolutionAsync(leaseAutoCure.Id, leaseAutoCure.LandlordId, "Mora", "ip", "ua");
        var ledger2 = await service.GetArrearsLedgerAsync(leaseAutoCure.Id);
        foreach (var lateMonth in ledger2!.UnpaidMonths.Where(m => m.IsLate))
        {
            db.Payments.Add(CreateMonthlyPayment(leaseAutoCure, lateMonth.Year, lateMonth.Month, PaymentStatus.Succeeded, paidAt: DateTime.UtcNow));
        }
        await db.SaveChangesAsync();

        await service.UpdateLateStatesAsync(DateTime.UtcNow);
        Assert.Equal("Cured", req2.Status);
        Assert.True(leaseAutoCure.BreachCureUsed);
        Assert.Null(leaseAutoCure.LateSince);
    }

    // ===================================================================
    // 7. M1 regression: split-share co-tenant cure confirmation
    // ===================================================================

    [Fact]
    public async Task CureBreachResolution_SplitCoTenant5050_LandlordConfirmation_SettlesBothPartiesWithoutReFlag()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var dueAnchor = today.AddDays(-10);
        var startDate = new DateTime(dueAnchor.AddMonths(-3).Year, dueAnchor.AddMonths(-3).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);

        var coTenantId = Guid.NewGuid();
        var lease = CreateActiveLease(startDate, 1000m);
        lease.CoTenantId = coTenantId;
        lease.TenantSharePercentage = 50m;
        lease.LateSince = today.AddDays(-30);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var beforeLedger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.Equal(3, beforeLedger!.LateUnpaidMonths);

        // Month 1: both failed; Month 2: primary succeeded, co-tenant failed; Month 3: no payments
        var m1 = beforeLedger.UnpaidMonths[0];
        var m2 = beforeLedger.UnpaidMonths[1];
        db.Payments.AddRange(
            new Payment
            {
                Id = Guid.NewGuid(), LeaseId = lease.Id, TenantId = lease.TenantId, LandlordId = lease.LandlordId,
                StripePaymentIntentId = $"pi_{Guid.NewGuid():N}",
                IdempotencyKey = $"rent_{lease.Id}_{lease.TenantId}_{m1.Period}",
                Type = PaymentType.MonthlyRent, Amount = 500m, RentAmount = 500m, LandlordAmount = 500m,
                Currency = "eur", Status = PaymentStatus.Failed,
                CreatedAt = m1.DueDate
            },
            new Payment
            {
                Id = Guid.NewGuid(), LeaseId = lease.Id, TenantId = coTenantId, LandlordId = lease.LandlordId,
                StripePaymentIntentId = $"pi_{Guid.NewGuid():N}",
                IdempotencyKey = $"rent_{lease.Id}_{coTenantId}_{m1.Period}",
                Type = PaymentType.MonthlyRent, Amount = 500m, RentAmount = 500m, LandlordAmount = 500m,
                Currency = "eur", Status = PaymentStatus.Failed,
                CreatedAt = m1.DueDate
            },
            new Payment
            {
                Id = Guid.NewGuid(), LeaseId = lease.Id, TenantId = lease.TenantId, LandlordId = lease.LandlordId,
                StripePaymentIntentId = $"pi_{Guid.NewGuid():N}",
                IdempotencyKey = $"rent_{lease.Id}_{lease.TenantId}_{m2.Period}",
                Type = PaymentType.MonthlyRent, Amount = 500m, RentAmount = 500m, LandlordAmount = 500m,
                Currency = "eur", Status = PaymentStatus.Succeeded, PaidAt = m2.DueDate, CreatedAt = m2.DueDate
            },
            new Payment
            {
                Id = Guid.NewGuid(), LeaseId = lease.Id, TenantId = coTenantId, LandlordId = lease.LandlordId,
                StripePaymentIntentId = $"pi_{Guid.NewGuid():N}",
                IdempotencyKey = $"rent_{lease.Id}_{coTenantId}_{m2.Period}",
                Type = PaymentType.MonthlyRent, Amount = 500m, RentAmount = 500m, LandlordAmount = 500m,
                Currency = "eur", Status = PaymentStatus.Failed,
                CreatedAt = m2.DueDate
            });
        await db.SaveChangesAsync();

        var req = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua");

        await service.CureBreachResolutionAsync(
            lease.Id, lease.LandlordId, "ip", "ua",
            isAdmin: false, confirmationNote: "Transferência bancária confirmada");

        Assert.Equal("Cured", req.Status);
        Assert.True(lease.BreachCureUsed);
        Assert.Null(lease.LateSince);

        var afterLedger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.Equal(0, afterLedger!.LateUnpaidMonths);
        Assert.Equal(0, afterLedger.CumulativeUnpaidMonths);
        Assert.False(afterLedger.IsLate);

        var succeededPayments = await db.Payments
            .Where(p => p.LeaseId == lease.Id && p.Status == PaymentStatus.Succeeded)
            .ToListAsync();
        Assert.Equal(6, succeededPayments.Count);
        Assert.Equal(3, succeededPayments.Count(p => p.TenantId == lease.TenantId && p.Amount == 500m));
        Assert.Equal(3, succeededPayments.Count(p => p.TenantId == coTenantId && p.Amount == 500m));

        // Subsequent daily maintenance must NOT re-flag mora or re-send RentLate notifications
        _notificationMock.Invocations.Clear();
        await service.UpdateLateStatesAsync(DateTime.UtcNow);
        Assert.Null(lease.LateSince);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            It.IsAny<Guid>(), "RentLate", It.IsAny<string>(), lease.Id), Times.Never);
    }

    [Fact]
    public async Task CureBreachResolution_SplitCoTenant100_0_AdminConfirmation_SettlesPrimaryOnlyWithoutReFlag()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var dueAnchor = today.AddDays(-10);
        var startDate = new DateTime(dueAnchor.AddMonths(-3).Year, dueAnchor.AddMonths(-3).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);

        var coTenantId = Guid.NewGuid();
        var lease = CreateActiveLease(startDate, 900m);
        lease.CoTenantId = coTenantId;
        lease.TenantSharePercentage = 100m;
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var req = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua");

        await service.CureBreachResolutionAsync(
            lease.Id, Guid.NewGuid(), "ip", "ua",
            isAdmin: true, confirmationNote: "Admin confirmou pagamento total");

        Assert.Equal("Cured", req.Status);
        var afterLedger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.Equal(0, afterLedger!.LateUnpaidMonths);
        Assert.False(afterLedger.IsLate);

        var payments = await db.Payments.Where(p => p.LeaseId == lease.Id && p.Status == PaymentStatus.Succeeded).ToListAsync();
        Assert.Equal(3, payments.Count);
        Assert.All(payments, p =>
        {
            Assert.Equal(lease.TenantId, p.TenantId);
            Assert.Equal(900m, p.Amount);
        });

        _notificationMock.Invocations.Clear();
        await service.UpdateLateStatesAsync(DateTime.UtcNow);
        Assert.Null(lease.LateSince);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            It.IsAny<Guid>(), "RentLate", It.IsAny<string>(), lease.Id), Times.Never);
    }
}
