using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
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

    private static BreachNotice FormalNotice => new("AR-123", DateOnly.FromDateTime(DateTime.UtcNow));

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
        int resolutionArrearsMonths = 3)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lease:RentGraceDays"] = graceDays.ToString(),
                ["Lease:LatePaymentIndemnityPercent"] = indemnityPercent.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Lease:LatePaymentIndemnityEnabled"] = indemnityEnabled.ToString(),
                ["Lease:BreachResolutionArrearsMonths"] = resolutionArrearsMonths.ToString()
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
            AmountReceived = status == PaymentStatus.Succeeded ? lease.MonthlyRent : null,
            InitiatedAt = paidAt,
            ProviderConfirmedAt = paidAt,
            PaidAt = paidAt,
            CreatedAt = createdAt ?? new DateTime(year, month, lease.StartDate.Day, 6, 0, 0, DateTimeKind.Utc)
        };

    // ===================================================================
    // 1. Grace boundary (CC art. 1041.º n.º 2): day 8 ok / day 9 late
    // ===================================================================

    [Fact]
    public async Task HeldDates_ExcludeOnlyCoveredRentFromDebtPenaltiesAndRepeatedDelay()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(start);
        var item = new LeaseDispute { HoldFrom = start.AddMonths(3), LeaseId = lease.Id };
        lease.Disputes.Add(item);
        db.Add(lease);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var day = start.AddMonths(5).AddDays(10);
        var ledger = service.ComputeLedger(lease, [], day);
        Assert.Equal(1600m, ledger.TotalArrearsAmount);
        Assert.Equal(320m, ledger.IndemnityAmount);
        Assert.Equal(2, ledger.LateEvents12Months);
        Assert.True(await RentDisputePolicy.HeldAsync(db, lease.Id, day));
        item.ResolvedAt = start.AddMonths(4).AddDays(2);
        Assert.Equal(2400m, service.ComputeLedger(lease, [], day).TotalArrearsAmount);
        Assert.True(RentDisputePolicy.Held(lease, start.AddMonths(4)));
        Assert.False(RentDisputePolicy.Held(lease, start.AddMonths(5)));
    }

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
        Assert.Equal(8, period.DaysOverdue);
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

    [Theory]
    [InlineData(false, false, 2, false)]
    [InlineData(true, false, 2, false)]
    [InlineData(true, true, 1, false)]
    [InlineData(true, true, 2, true)]
    public async Task GuarantorReminder_OnlyForSignedCoveredRent(bool official, bool signed, int month, bool expected)
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var lease = CreateActiveLease(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 900m);
        lease.ContractType = official ? "Official" : "Informal";
        lease.GuarantorRecordId = Guid.NewGuid();
        lease.GuaranteeLimit = official ? 950 : null;
        lease.GuaranteeThrough = official ? new DateOnly(2026, month, 28) : null;
        lease.Signatures.Add(new LeaseSignature { LeaseId = lease.Id, UserId = lease.GuarantorRecordId.Value,
            Role = LeaseSignatoryRole.Guarantor, SequenceOrder = 3, Signed = signed });
        db.Leases.Add(lease);
        db.Payments.Add(CreateMonthlyPayment(lease, 2026, 2, PaymentStatus.Failed));
        await db.SaveChangesAsync();

        await service.UpdateLateStatesAsync(new DateTime(2026, 2, 10, 8, 0, 0, DateTimeKind.Utc));
        _notificationMock.Verify(n => n.SendNotificationAsync(lease.LandlordId, "RentLate",
            It.Is<string>(msg => msg.Contains("fiador") == expected), lease.Id), Times.Once);
    }

    [Theory]
    [InlineData(PaymentStatus.Refunded)]
    [InlineData(PaymentStatus.PartiallyRefunded)]
    public void ReturnedRent_DoesNotAutomaticallyCreateArrears(PaymentStatus status)
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var lease = CreateActiveLease(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 900m);
        var original = CreateMonthlyPayment(lease, 2026, 2, status);
        original.PaidAt = lease.StartDate.AddMonths(1);
        var ledger = service.ComputeLedger(lease, new[] { original }, original.PaidAt.Value.AddDays(12));
        Assert.False(ledger.IsLate);
        Assert.Equal(0m, ledger.TotalArrearsAmount);
    }

    [Fact]
    public async Task UpdateLateStatesAsync_Day8DoesNotMarkLate_Day9MarksOnlyLeaseLate()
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
        Assert.Null(failedPayment.MarkedLateAt);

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
        Assert.False(ledger.IsResolutionEligible);
        Assert.True(service.ComputeLedger(lease, Array.Empty<Payment>(), new DateTime(2026, 5, 1)).IsResolutionEligible);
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
    // 4. Resolution eligibility at exactly 3 months (CC art. 1083.º n.º 3)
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
    public async Task RequestBreachResolution_AfterThreeElapsedMonths_CreatesBreachRequestWithEvidence()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        // 4 billable months all past the 8-day grace period:
        // StartDate = (today - 10 days) minus 4 months -> billable months at -3m, -2m, -1m, 0m (all >= 10 days overdue!)
        var dueAnchor = today.AddDays(-10);
        var startDate = new DateTime(dueAnchor.AddMonths(-4).Year, dueAnchor.AddMonths(-4).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 1000m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var ledger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.NotNull(ledger);
        Assert.Equal(4, ledger!.LateUnpaidMonths);
        Assert.True(ledger.IsResolutionEligible);
        Assert.False(ledger.CureUsed);
        Assert.Null(ledger.CureDeadline);

        var req = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Rendas em atraso", "ip", "ua", notice: FormalNotice);

        Assert.Equal("BreachResolution", req.TerminationType);
        Assert.Equal("Pending", req.Status);
        Assert.NotNull(req.CureDeadline);
        Assert.Equal(req.RequestedAt.Date.AddMonths(1), req.CureDeadline.Value.Date);
        Assert.Null(req.IndemnificationAmount);
        Assert.False(req.IndemnificationRequired);
        Assert.False(string.IsNullOrWhiteSpace(req.ArrearsEvidence));

        using var evidenceDoc = JsonDocument.Parse(req.ArrearsEvidence!);
        Assert.Equal(4, evidenceDoc.RootElement.GetProperty("LateMonths").GetInt32());
        Assert.Equal(4000m, evidenceDoc.RootElement.GetProperty("TotalArrears").GetDecimal());
        Assert.Equal(4, evidenceDoc.RootElement.GetProperty("Months").GetArrayLength());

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
        var startDate = new DateTime(dueAnchor.AddMonths(-4).Year, dueAnchor.AddMonths(-4).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 800m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var breachReq = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua", notice: FormalNotice);

        // Cannot cure while arrears are still unpaid
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CureBreachResolutionAsync(lease.Id, lease.TenantId, "ip", "ua"));

        // Pay all billable months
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
    public async Task CureBreachResolution_LandlordOrAdminCannotManufacturePaymentOrConsumeCureRight()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var dueAnchor = today.AddDays(-10);
        var startDate = new DateTime(dueAnchor.AddMonths(-4).Year, dueAnchor.AddMonths(-4).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 900m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var req = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua", notice: FormalNotice);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CureBreachResolutionAsync(lease.Id, lease.LandlordId, "ip", "ua",
                confirmationNote: "Transferência confirmada"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CureBreachResolutionAsync(lease.Id, Guid.NewGuid(), "ip", "ua", isAdmin: true));
        Assert.Empty(db.Payments);
        Assert.Equal("Pending", req.Status);
        Assert.False(lease.BreachCureUsed);
        Assert.False((await service.GetArrearsLedgerAsync(lease.Id))!.CanCure);
    }

    [Fact]
    public async Task DailyMaintenanceJob_ExpiredCureDeadlineUnpaid_RequiresReview()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var dueAnchor = today.AddDays(-10);
        var startDate = new DateTime(dueAnchor.AddMonths(-4).Year, dueAnchor.AddMonths(-4).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 800m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var req = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua", notice: FormalNotice);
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

        Assert.Equal(LeaseStatus.Active, lease.Status);
        Assert.Equal("NeedsReview", req.Status);
        Assert.False(lease.BreachCureUsed);
        Assert.Single(db.LeaseHistories, h => h.Action == "BreachReview");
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

        var req = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua", notice: FormalNotice);
        req.CureDeadline = DateTime.UtcNow.AddMinutes(-5);
        req.ProposedTerminationDate = req.CureDeadline.Value;

        // Tenant pays all 3 late months inside the cure window; current month (due today) is still within grace
        foreach (var lateMonth in initialLedger.UnpaidMonths.Where(m => m.IsLate))
        {
            db.Payments.Add(CreateMonthlyPayment(lease, lateMonth.Year, lateMonth.Month, PaymentStatus.Succeeded, paidAt: req.CureDeadline.Value.AddMinutes(-1)));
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

    [Theory]
    [InlineData("Pending")]
    [InlineData("NeedsReview")]
    public async Task DisputedBreach_PreservesDeadlineWithoutAutomaticCureOrDuplicateRequests(string status)
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var lease = CreateActiveLease(DateTime.UtcNow.Date.AddMonths(-5), 800m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();
        var request = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua", notice: FormalNotice);
        request.Status = status;
        request.DisputedAt = DateTime.UtcNow;
        request.DisputedById = lease.TenantId;
        await db.SaveChangesAsync();

        var ledger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.NotNull(request.CureDeadline);
        Assert.Equal(request.CureDeadline, ledger!.CureDeadline);
        Assert.Equal(status, ledger.PendingBreachResolution!.Status);
        Assert.False(ledger.CanCure);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CureBreachResolutionAsync(lease.Id, lease.TenantId, "ip", "ua"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua", notice: FormalNotice));
        Assert.False(lease.BreachCureUsed);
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

        var req1 = await service.RequestBreachResolutionAsync(leaseSelfCure.Id, leaseSelfCure.LandlordId, "Mora", "ip", "ua", notice: FormalNotice);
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

        var req2 = await service.RequestBreachResolutionAsync(leaseAutoCure.Id, leaseAutoCure.LandlordId, "Mora", "ip", "ua", notice: FormalNotice);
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

    // ===================================================================
    // 8. Repetição de atrasos (CC art. 1083.º n.º 4 e n.º 6) — contador rolante
    // ===================================================================

    [Fact]
    public void ComputeLedger_FrequencyCounter_AccumulatesInRolling12Months_OldEventsDropOut()
    {
        var lease = CreateActiveLease(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1000m);
        var payments = new List<Payment>();

        // Pagos dentro da tolerância (dia 5, vencimento dia 1, tolerância até dia 9).
        var paidMonths = new[] { (2025, 5), (2025, 6), (2025, 7), (2025, 9), (2025, 10), (2025, 11), (2026, 1) };
        foreach (var (year, month) in paidMonths)
            payments.Add(CreateMonthlyPayment(lease, year, month, PaymentStatus.Succeeded,
                paidAt: new DateTime(year, month, 5, 0, 0, 0, DateTimeKind.Utc)));

        // Sem pagamento: fev/mar/abr/ago/dez 2025, fev/mar 2026.
        // Janela rolante em 2026-03-15 começa em 2025-03-15: fev/mar 2025 ficam de fora.
        var asOf1 = new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Utc);
        var ledger1 = service_ComputeLedger(lease, payments, asOf1);

        Assert.Equal(5, ledger1.LateEvents12Months); // abr/ago/dez 2025 + fev/mar 2026
        Assert.Equal(5, ledger1.LateEvents.Count);
        Assert.False(ledger1.FrequencyResolutionEligible); // sem aviso por registo
        Assert.Null(ledger1.RegisteredNoticeSentAt);

        // 12 meses depois os atrasos antigos saem da janela: em 2026-05-20 a janela começa
        // em 2025-05-20 e o atraso de abr/2025 deixa de contar (abr e mai 2026 pagos).
        payments.Add(CreateMonthlyPayment(lease, 2026, 4, PaymentStatus.Succeeded,
            paidAt: new DateTime(2026, 4, 5, 0, 0, 0, DateTimeKind.Utc)));
        payments.Add(CreateMonthlyPayment(lease, 2026, 5, PaymentStatus.Succeeded,
            paidAt: new DateTime(2026, 5, 5, 0, 0, 0, DateTimeKind.Utc)));

        var asOf2 = new DateTime(2026, 5, 20, 0, 0, 0, DateTimeKind.Utc);
        var ledger2 = service_ComputeLedger(lease, payments, asOf2);

        Assert.Equal(4, ledger2.LateEvents12Months); // ago/dez 2025 + fev/mar 2026
        Assert.DoesNotContain(ledger2.LateEvents, e => e.Period == "2025-04");
        Assert.DoesNotContain(ledger2.LateEvents, e => e.Period == "2025-02");
        Assert.Contains(ledger2.LateEvents, e => e.Period == "2025-08");
    }

    [Fact]
    public void ComputeLedger_Frequency_EligibleAtExactly5EventsWithNoticeSent()
    {
        var lease = CreateActiveLease(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1000m);
        lease.RegisteredLatePaymentNoticeSentAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var payments = new List<Payment>();

        var paidMonths = new[] { (2025, 5), (2025, 6), (2025, 7), (2025, 9), (2025, 10), (2025, 11), (2026, 1) };
        foreach (var (year, month) in paidMonths)
            payments.Add(CreateMonthlyPayment(lease, year, month, PaymentStatus.Succeeded,
                paidAt: new DateTime(year, month, 5, 0, 0, 0, DateTimeKind.Utc)));

        var asOf = new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Utc);
        var ledger = service_ComputeLedger(lease, payments, asOf);

        Assert.Equal(5, ledger.LateEvents12Months);
        Assert.True(ledger.FrequencyResolutionEligible); // 5 atrasos (> 4) + aviso enviado
        Assert.Equal(lease.RegisteredLatePaymentNoticeSentAt, ledger.RegisteredNoticeSentAt);
    }

    [Fact]
    public void ComputeLedger_Frequency_IneligibleAtExactly4Events()
    {
        var lease = CreateActiveLease(new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc), 1000m);
        lease.RegisteredLatePaymentNoticeSentAt = new DateTime(2025, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        var payments = new List<Payment>();

        var paidMonths = new[] { (2025, 8), (2025, 10), (2025, 12), (2026, 2), (2026, 3) };
        foreach (var (year, month) in paidMonths)
            payments.Add(CreateMonthlyPayment(lease, year, month, PaymentStatus.Succeeded,
                paidAt: new DateTime(year, month, 5, 0, 0, 0, DateTimeKind.Utc)));

        // Sem pagamento: jul/set/nov 2025 + jan 2026 = 4 atrasos na janela.
        var asOf = new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Utc);
        var ledger = service_ComputeLedger(lease, payments, asOf);

        Assert.Equal(4, ledger.LateEvents12Months);
        Assert.False(ledger.FrequencyResolutionEligible); // 4 atrasos não chega (> 4 exigido)
    }

    [Theory]
    [InlineData(9, 9)]
    [InlineData(9, 16)]
    [InlineData(null, 16)]
    [InlineData(16, null)]
    [InlineData(null, null)]
    public void CallbackOrProcessingDelayAloneNeverEstablishesLatePayment(int? start, int? confirmation)
    {
        using var db = CreateContext();
        var lease = CreateActiveLease(new DateTime(2026, 1, 1), 1000m);
        var payment = CreateMonthlyPayment(lease, 2026, 2, PaymentStatus.Succeeded, new DateTime(2026, 2, 20));
        payment.InitiatedAt = start.HasValue ? new DateTime(2026, 2, start.Value) : null;
        payment.ProviderConfirmedAt = confirmation.HasValue ? new DateTime(2026, 2, confirmation.Value) : null;
        var ledger = CreateService(db).ComputeLedger(lease, new[] { payment }, new DateTime(2026, 2, 24));
        Assert.Empty(ledger.LateEvents);
        Assert.True(Assert.Single(ledger.Periods).Paid);
        Assert.Equal(payment.ProviderConfirmedAt ?? payment.PaidAt, ledger.Periods.Single().PaidAt);
    }

    [Fact]
    public void ComputeLedger_PaidAfterGrace_CountsAsLateEventEvenThoughMoraIsExtinguished()
    {
        var lease = CreateActiveLease(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1000m);
        var payments = new List<Payment>
        {
            // fev/2026 pago no dia 20 — a tolerância (até dia 9) já tinha expirado.
            CreateMonthlyPayment(lease, 2026, 2, PaymentStatus.Succeeded,
                paidAt: new DateTime(2026, 2, 20, 0, 0, 0, DateTimeKind.Utc)),
            // mar/2026 pago dentro da tolerância — isola o atraso histórico de fev/2026.
            CreateMonthlyPayment(lease, 2026, 3, PaymentStatus.Succeeded,
                paidAt: new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc))
        };

        var asOf = new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Utc);
        var ledger = service_ComputeLedger(lease, payments, asOf);

        Assert.Equal(0, ledger.LateUnpaidMonths); // mora atual extinta (renda paga)
        Assert.False(ledger.IsLate);
        Assert.Equal(1, ledger.LateEvents12Months); // mas o atraso histórico conta para o n.º 4

        var evt = Assert.Single(ledger.LateEvents);
        Assert.Equal("2026-02", evt.Period);
        Assert.False(evt.StillUnpaid);
        Assert.Equal(new DateTime(2026, 2, 20, 0, 0, 0, DateTimeKind.Utc), evt.PaidAt);
        Assert.False(ledger.FrequencyResolutionEligible); // sem aviso por registo
    }

    private ArrearsLedgerDto service_ComputeLedger(Lease lease, List<Payment> payments, DateTime asOf)
        => CreateService(new LeasingDbContext(new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options))
            .ComputeLedger(lease, payments, asOf);

    [Fact]
    public async Task UpdateLateStatesAsync_RemindsLandlordWithoutClaimingRegisteredDelivery_OnceOnly()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        // 3 períodos vencidos sem pagamento: dez/2025, jan/2026 e fev/2026 (tolerância até dia 9).
        var lease = CreateActiveLease(new DateTime(2025, 11, 1, 0, 0, 0, DateTimeKind.Utc), 800m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var asOf = new DateTime(2026, 2, 20, 8, 0, 0, DateTimeKind.Utc);
        await service.UpdateLateStatesAsync(asOf);

        Assert.Null(lease.RegisteredLatePaymentNoticeSentAt);

        var logs = await db.LegalCommunicationLogs
            .Where(l => l.LeaseId == lease.Id && l.CommunicationType == "LatePaymentNoticeReminder")
            .ToListAsync();
        var log = Assert.Single(logs);
        Assert.False(string.IsNullOrWhiteSpace(log.ContentHash));
        Assert.Equal(64, log.ContentHash.Length);
        Assert.Contains("1083.º n.º 6", log.Content);
        Assert.Contains("1083.º n.º 4", log.Content);

        _notificationMock.Verify(n => n.SendNotificationAsync(
            It.IsAny<Guid>(), "LatePaymentNoticeReminder", It.IsAny<string>(), lease.Id),
            Times.Once);

        // Segunda execução não duplica o aviso (uma única vez por contrato).
        await service.UpdateLateStatesAsync(asOf.AddDays(1));

        var logsAfter = await db.LegalCommunicationLogs
            .Where(l => l.LeaseId == lease.Id && l.CommunicationType == "LatePaymentNoticeReminder")
            .ToListAsync();
        Assert.Single(logsAfter);
    }

    [Fact]
    public async Task RequestBreachResolution_LateFrequencyGround_AtExactly5EventsWithNotice_CreatesRequestWithoutCureDeadline()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var day = Math.Min(today.Day, 28);
        // 6 meses de faturação: 5 sem pagamento (atrasos) + mês corrente pago dentro da tolerância.
        var startDate = new DateTime(today.AddMonths(-6).Year, today.AddMonths(-6).Month, day, 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 1000m);
        lease.RegisteredLatePaymentNoticeSentAt = today.AddMonths(-2);
        db.Leases.Add(lease);
        db.Payments.Add(CreateMonthlyPayment(lease, today.Year, today.Month, PaymentStatus.Succeeded, paidAt: today));
        await db.SaveChangesAsync();

        var ledger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.NotNull(ledger);
        Assert.Equal(5, ledger!.LateEvents12Months);
        Assert.True(ledger.FrequencyResolutionEligible);

        // A later ledger cannot justify resolution before the warning or the fifth delay.
        foreach (var invalidDay in new[] { today.AddMonths(-2), today.AddMonths(-1) })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RequestBreachResolutionAsync(
                lease.Id, lease.LandlordId, "Repetição de atrasos", "ip", "ua", false,
                BreachResolutionGround.LateFrequency, FormalNotice with { ServedOn = DateOnly.FromDateTime(invalidDay) }));
        }

        var req = await service.RequestBreachResolutionAsync(
            lease.Id, lease.LandlordId, "Repetição de atrasos", "ip", "ua",
            isAdmin: false, BreachResolutionGround.LateFrequency, FormalNotice);

        Assert.Equal("BreachResolution", req.TerminationType);
        Assert.Equal("Pending", req.Status);
        Assert.Null(req.CureDeadline); // fundamento n.º 4 não abre sanação (Art. 1084.º CC)
        Assert.True(req.ProposedTerminationDate >= today);
        Assert.False(string.IsNullOrWhiteSpace(req.ArrearsEvidence));

        using var evidenceDoc = JsonDocument.Parse(req.ArrearsEvidence!);
        Assert.Equal("LateFrequency", evidenceDoc.RootElement.GetProperty("Ground").GetString());
        Assert.Equal(5, evidenceDoc.RootElement.GetProperty("LateEvents12Months").GetInt32());
        Assert.NotNull(evidenceDoc.RootElement.GetProperty("RegisteredNoticeSentAt"));
        Assert.Equal(5, evidenceDoc.RootElement.GetProperty("Events").GetArrayLength());
    }

    [Fact]
    public async Task RequestBreachResolution_LateFrequencyGround_AtOnly4Events_IsRejected()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var day = Math.Min(today.Day, 28);
        // 5 meses de faturação: 4 sem pagamento + mês corrente pago = 4 atrasos (insuficiente).
        var startDate = new DateTime(today.AddMonths(-5).Year, today.AddMonths(-5).Month, day, 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 1000m);
        lease.RegisteredLatePaymentNoticeSentAt = today.AddMonths(-2);
        db.Leases.Add(lease);
        db.Payments.Add(CreateMonthlyPayment(lease, today.Year, today.Month, PaymentStatus.Succeeded, paidAt: today));
        await db.SaveChangesAsync();

        var ledger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.Equal(4, ledger!.LateEvents12Months);
        Assert.False(ledger.FrequencyResolutionEligible);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RequestBreachResolutionAsync(
                lease.Id, lease.LandlordId, "Repetição de atrasos", "ip", "ua",
                isAdmin: false, BreachResolutionGround.LateFrequency));
    }

    [Fact]
    public async Task RequestBreachResolution_LateFrequencyGround_WithoutRegisteredNotice_IsRejected()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var day = Math.Min(today.Day, 28);
        // 5 atrasos mas sem aviso escrito por registo (Art. 1083.º n.º 6 CC) — inelegível.
        var startDate = new DateTime(today.AddMonths(-6).Year, today.AddMonths(-6).Month, day, 0, 0, 0, DateTimeKind.Utc);
        var lease = CreateActiveLease(startDate, 1000m);
        Assert.Null(lease.RegisteredLatePaymentNoticeSentAt);
        db.Leases.Add(lease);
        db.Payments.Add(CreateMonthlyPayment(lease, today.Year, today.Month, PaymentStatus.Succeeded, paidAt: today));
        await db.SaveChangesAsync();

        var ledger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.Equal(5, ledger!.LateEvents12Months);
        Assert.False(ledger.FrequencyResolutionEligible); // pré-requisito do aviso em falta

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RequestBreachResolutionAsync(
                lease.Id, lease.LandlordId, "Repetição de atrasos", "ip", "ua",
                isAdmin: false, BreachResolutionGround.LateFrequency));
        Assert.Contains("1083.º n.º 6", ex.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SplitRent_CorrectedPayerIsNeverRemindedAboutOtherShare(bool primaryPaid)
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var lease = CreateActiveLease(new DateTime(2026, 1, 1), 1000m);
        lease.CoTenantId = Guid.NewGuid();
        lease.TenantSharePercentage = 50;
        var payer = primaryPaid ? lease.TenantId : lease.CoTenantId.Value;
        var other = primaryPaid ? lease.CoTenantId.Value : lease.TenantId;
        var due = lease.StartDate.AddMonths(1);
        var today = due.AddDays(19);
        Payment Share(Guid id, bool paid)
        {
            var row = CreateMonthlyPayment(lease, 2026, 2, paid ? PaymentStatus.Succeeded : PaymentStatus.Failed,
                paid ? due.AddDays(2) : null, idempotencyKey: $"rent_{lease.Id}_{id}_2026-02{(paid ? "_r1" : "")}");
            row.TenantId = id;
            row.Amount = row.RentAmount = 500m;
            row.AmountReceived = paid ? 500m : null;
            return row;
        }
        var failed = Share(payer, false);
        failed.MarkedLateAt = today;
        var unpaid = Share(other, false);
        var settled = Share(payer, true);
        db.AddRange(lease, failed, settled, unpaid);
        await db.SaveChangesAsync();

        var shares = RentEvidence.Evaluate(lease, due, 1000m, [failed, settled, unpaid], today, due.AddDays(8));
        Assert.Equal(RentPunctuality.WithinGrace, shares.Single(s => s.TenantId == payer).Timing);
        Assert.Equal(RentPunctuality.Unknown, shares.Single(s => s.TenantId == other).Timing);
        var ledger = service.ComputeLedger(lease, [failed, settled, unpaid], today);
        Assert.Equal(500m, ledger.TotalArrearsAmount);
        Assert.Single(ledger.LateEvents);
        Assert.DoesNotContain(payer.ToString(), System.Text.Json.JsonSerializer.Serialize(ledger));
        Assert.DoesNotContain(other.ToString(), System.Text.Json.JsonSerializer.Serialize(ledger));

        await service.UpdateLateStatesAsync(today);
        await service.UpdateLateStatesAsync(today);
        Assert.Null(failed.MarkedLateAt);
        Assert.Null(unpaid.MarkedLateAt);
        _notificationMock.Verify(n => n.SendNotificationAsync(payer, "RentLate", It.IsAny<string>(), lease.Id), Times.Never);
        _notificationMock.Verify(n => n.SendNotificationAsync(other, "RentLate",
            It.Is<string>(text => text.Contains("500")), lease.Id), Times.Once);

        db.Add(Share(other, true));
        await db.SaveChangesAsync();
        await service.UpdateLateStatesAsync(today);
        Assert.Null(lease.LateSince);
        Assert.Empty(service.ComputeLedger(lease, db.Payments.ToList(), today).LateEvents);
    }

    [Theory]
    [InlineData("refund")]
    [InlineData("dispute")]
    [InlineData("reversed")]
    [InlineData("duplicate")]
    [InlineData("short")]
    [InlineData("processing")]
    [InlineData("unreconciled")]
    public void UncertainShareIsNeitherAnAdverseEventNorAConfirmedSettlement(string reason)
    {
        using var db = CreateContext();
        var lease = CreateActiveLease(new DateTime(2026, 1, 1), 1000m);
        var row = CreateMonthlyPayment(lease, 2026, 2, PaymentStatus.Succeeded, new DateTime(2026, 2, 15));
        var attempts = new List<Payment> { row };
        switch (reason)
        {
            case "refund": row.RefundedAmount = 300; break;
            case "dispute": row.DisputeStatus = "needs_response"; break;
            case "reversed": row.TransferReversed = 1000m; break;
            case "duplicate": attempts.Add(CreateMonthlyPayment(lease, 2026, 2, PaymentStatus.Succeeded, row.PaidAt)); break;
            case "short": row.AmountReceived = 900m; break;
            case "processing": row.Status = PaymentStatus.Processing; break;
            case "unreconciled": row.RequiresReconciliation = true; break;
        }
        var ledger = CreateService(db).ComputeLedger(lease, attempts, new DateTime(2026, 2, 20));
        Assert.True(ledger.RequiresPaymentReview);
        Assert.Empty(ledger.LateEvents);
        Assert.Empty(ledger.Periods);
        Assert.Equal(0m, ledger.TotalArrearsAmount);
    }

    [Fact]
    public void FailedAttemptWithinGraceAndLaterSuccessfulRetryAreOneObligationWithUnknownTiming()
    {
        var lease = CreateActiveLease(new DateTime(2026, 1, 1), 1000m);
        var due = lease.StartDate.AddMonths(1);
        var first = CreateMonthlyPayment(lease, 2026, 2, PaymentStatus.Failed);
        first.InitiatedAt = due;
        var retry = CreateMonthlyPayment(lease, 2026, 2, PaymentStatus.Succeeded, due.AddDays(10));
        var result = Assert.Single(RentEvidence.Evaluate(lease, due, 1000m, [first, retry], due.AddDays(19), due.AddDays(8)));
        Assert.Equal(RentShareState.Verified, result.State);
        Assert.Equal(RentPunctuality.Unknown, result.Timing);
        retry.TenantId = Guid.NewGuid();
        retry.BillingMonth = DateOnly.FromDateTime(due);
        var alternate = Assert.Single(RentEvidence.Evaluate(lease, due, 1000m, [retry], due.AddDays(19), due.AddDays(8)));
        Assert.Equal(RentShareState.Covered, alternate.State);
        Assert.Equal(RentPunctuality.Unknown, alternate.Timing);
    }

    [Fact]
    public void UnknownReceiptCannotBecomeADefaultOrAConfirmedPayment()
    {
        var lease = CreateActiveLease(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1000m);
        var row = CreateMonthlyPayment(lease, 2026, 2, PaymentStatus.Succeeded);
        row.IdempotencyKey = null;
        var ledger = service_ComputeLedger(lease, [row], lease.StartDate.AddMonths(1).AddDays(18));
        Assert.True(ledger.RequiresPaymentReview);
        Assert.Empty(ledger.Periods);
        Assert.False(ledger.IsResolutionEligible);
        Assert.Empty(ledger.LateEvents);
    }

    [Fact]
    public void ComputeLedger_NonSplitLeasePaidWithinGraceByAlternatePayer_DoesNotCountAsLateEvent()
    {
        var lease = CreateActiveLease(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1000m);
        var alternatePayerId = Guid.NewGuid();
        var payments = new List<Payment>
        {
            new()
            {
                Id = Guid.NewGuid(),
                LeaseId = lease.Id,
                TenantId = alternatePayerId,
                LandlordId = lease.LandlordId,
                Type = PaymentType.MonthlyRent,
                Status = PaymentStatus.Succeeded,
                Amount = lease.MonthlyRent,
                StripePaymentIntentId = $"pi_{Guid.NewGuid():N}",
                IdempotencyKey = $"monthly-{lease.Id}-2026-02",
                CreatedAt = new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc),
                PaidAt = new DateTime(2026, 2, 5, 10, 0, 0, DateTimeKind.Utc)
            }
        };

        var ledger = service_ComputeLedger(lease, payments, new DateTime(2026, 2, 20, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(0, ledger.LateEvents12Months);
        Assert.Empty(ledger.LateEvents);
        Assert.Equal(0, ledger.LateUnpaidMonths);
    }

    [Fact]
    public async Task CureBreachResolution_SplitCoTenant5050_LandlordCannotSettleMissingShare()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var dueAnchor = today.AddDays(-10);
        var startDate = new DateTime(dueAnchor.AddMonths(-4).Year, dueAnchor.AddMonths(-4).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);

        var coTenantId = Guid.NewGuid();
        var lease = CreateActiveLease(startDate, 1000m);
        lease.CoTenantId = coTenantId;
        lease.TenantSharePercentage = 50m;
        lease.LateSince = today.AddDays(-30);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var beforeLedger = await service.GetArrearsLedgerAsync(lease.Id);
        Assert.Equal(4, beforeLedger!.LateUnpaidMonths);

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

        var req = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua", notice: FormalNotice);

        var before = await db.Payments.OrderBy(p => p.Id).Select(p => new { p.Id, p.Status }).ToListAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CureBreachResolutionAsync(
            lease.Id, lease.LandlordId, "ip", "ua", isAdmin: false, confirmationNote: "Pago"));
        Assert.Equal("Pending", req.Status);
        Assert.False(lease.BreachCureUsed);
        Assert.True((await service.GetArrearsLedgerAsync(lease.Id))!.LateUnpaidMonths > 0);
        Assert.Equal(before, await db.Payments.OrderBy(p => p.Id).Select(p => new { p.Id, p.Status }).ToListAsync());
    }

    [Fact]
    public async Task CureBreachResolution_SplitCoTenant100_0_AdminCannotSettleMissingShare()
    {
        using var db = CreateContext();
        var service = CreateService(db);
        var today = DateTime.UtcNow.Date;
        var dueAnchor = today.AddDays(-10);
        var startDate = new DateTime(dueAnchor.AddMonths(-4).Year, dueAnchor.AddMonths(-4).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);

        var coTenantId = Guid.NewGuid();
        var lease = CreateActiveLease(startDate, 900m);
        lease.CoTenantId = coTenantId;
        lease.TenantSharePercentage = 100m;
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var req = await service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, "Mora", "ip", "ua", notice: FormalNotice);

        var before = await db.Payments.OrderBy(p => p.Id).Select(p => new { p.Id, p.Status }).ToListAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CureBreachResolutionAsync(
            lease.Id, Guid.NewGuid(), "ip", "ua", isAdmin: true, confirmationNote: "Pago"));
        Assert.Equal("Pending", req.Status);
        Assert.False(lease.BreachCureUsed);
        Assert.True((await service.GetArrearsLedgerAsync(lease.Id))!.LateUnpaidMonths > 0);
        Assert.Equal(before, await db.Payments.OrderBy(p => p.Id).Select(p => new { p.Id, p.Status }).ToListAsync());
    }

    [Fact]
    public void Ledger_ExcludesInitialAndFinalCredits_AndUsesHistoricalSplitRent()
    {
        using var db = CreateContext();
        var lease = CreateActiveLease(new DateTime(2026, 1, 31), 1020m, 2, new DateTime(2026, 7, 31));
        lease.CoTenantId = Guid.NewGuid();
        lease.TenantSharePercentage = 60m;
        var paid = CreateMonthlyPayment(lease, 2026, 2, PaymentStatus.Succeeded,
            paidAt: new DateTime(2026, 3, 1), createdAt: new DateTime(2026, 3, 1),
            idempotencyKey: $"rent_{lease.Id}_{lease.TenantId}_2026-02_r1");
        paid.AmountReceived = paid.RentAmount = paid.Amount = 600m;
        var increase = new RentIncreaseRequest
        {
            LeaseId = lease.Id, Applied = true, CurrentRent = 1000m, ProposedRent = 1020m,
            EffectiveDate = new DateTime(2026, 4, 1)
        };
        var ledger = CreateService(db).ComputeLedger(lease, [paid], new DateTime(2026, 7, 31), [increase]);
        Assert.Equal(new[] { "2026-02", "2026-03", "2026-04" }, ledger.UnpaidMonths.Select(m => m.Period));
        Assert.Equal(28, ledger.UnpaidMonths[0].DueDate.Day);
        Assert.Equal(400m, ledger.UnpaidMonths[0].Amount);
        Assert.Equal(2420m, ledger.TotalArrearsAmount);
        Assert.Equal(484m, ledger.IndemnityAmount);
    }

    [Fact]
    public async Task BreachResolution_RequiresServiceEvidenceAndRejectsFutureDates()
    {
        using var db = CreateContext();
        var lease = CreateActiveLease(DateTime.UtcNow.AddMonths(-7));
        db.Leases.Add(lease);
        await db.SaveChangesAsync();
        var service = CreateService(db);
        foreach (var notice in new BreachNotice?[] { null, FormalNotice with { Reference = " " },
                     FormalNotice with { ServedOn = FormalNotice.ServedOn.AddDays(1) } })
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RequestBreachResolutionAsync(lease.Id, lease.LandlordId, null, null, null, notice: notice));
        Assert.Empty(db.LeaseTerminationRequests);
    }
}
