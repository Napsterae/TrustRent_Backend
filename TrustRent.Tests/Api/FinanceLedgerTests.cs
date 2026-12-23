using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using TrustRent.Api.Endpoints;
using TrustRent.Api.Services;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Jobs;
using Microsoft.Extensions.Logging.Abstractions;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public sealed class FinanceLedgerTests : IDisposable
{
    private readonly LeasingDbContext db = new(new DbContextOptionsBuilder<LeasingDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Lease lease = new()
    {
        Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), TenantId = Guid.NewGuid(), PropertyId = Guid.NewGuid(),
        CoTenantId = Guid.NewGuid(), TenantSharePercentage = 60, MonthlyRent = 900,
        StartDate = DateTime.UnixEpoch.AddYears(52), EndDate = DateTime.UnixEpoch.AddYears(53),
        DurationMonths = 12, Status = LeaseStatus.Expired, AdvanceAtStart = true
    };
    public FinanceLedgerTests()
    {
        db.Add(lease);
        db.SaveChanges();
    }

    private FinanceEndpoints.Input Outside() => new(Guid.NewGuid(), lease.Id, FinanceLedger.External,
        540, new(2022, 2, 7), "Transferência", new(2022, 2, 1));

    [Fact]
    public async Task PrivateEvidenceAndMovementsStayWithAuthorAcrossProfiles()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(Mock.Of<IApplicationPdfScanner>());
        builder.Services.AddSingleton(Mock.Of<ICatalogAccessService>());
        await using var app = builder.Build();
        var actor = lease.LandlordId;
        app.Use(async (http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, actor.ToString())], "test"));
            await next();
        });
        app.UseAuthorization();
        app.MapFinanceEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        var input = Outside() with { RentPeriod = null, Category = "Seguro", Description = "Seguro anual" };
        using var content = new MultipartFormDataContent();
        var pdf = new ByteArrayContent("%PDF-mocked"u8.ToArray());
        pdf.Headers.ContentType = new("application/pdf");
        content.Add(pdf, "file", "prova.pdf");
        client.DefaultRequestHeaders.Add("X-WeKaza-Document", "1");
        client.DefaultRequestHeaders.Add("X-Finance-Entry", Uri.EscapeDataString(System.Text.Json.JsonSerializer.Serialize(input)));
        var posted = await client.PostAsync("/api/finance/finance-evidence", content);
        Assert.Equal(HttpStatusCode.NoContent, posted.StatusCode);
        var url = $"/api/finance/entries/{input.Id}/file";
        Assert.Equal("%PDF-mocked", await client.GetStringAsync(url));
        Assert.Contains("Seguro anual", await client.GetStringAsync("/api/finance/statement?role=landlord&year=2022"));
        actor = lease.TenantId;
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url)).StatusCode);
        Assert.DoesNotContain("Seguro anual", await client.GetStringAsync("/api/finance/statement?role=tenant&year=2022"));
    }

    [Fact]
    public async Task ExternalReceiptRequiresOtherPartyAndNeverCreatesProviderPayments()
    {
        var input = Outside();
        await FinanceEndpoints.AddAsync(input, lease.TenantId, db, null, default);
        await FinanceEndpoints.DecideAsync(input.Id, "accept", lease.TenantId, db, default);
        await FinanceEndpoints.DecideAsync(input.Id, "accept", lease.CoTenantId!.Value, db, default);
        var row = await db.Set<FinanceEntry>().SingleAsync();
        Assert.Null(row.AcceptedAt);
        var hidden = await FinanceLedger.ReadAsync(db, [lease], lease.CoTenantId.Value, false, 2022, default);
        Assert.Empty(hidden.Lines);
        await FinanceEndpoints.DecideAsync(input.Id, "accept", lease.LandlordId, db, default);
        Assert.Equal(lease.LandlordId, row.AcceptedBy);
        var ledger = await FinanceLedger.ReadAsync(db, [lease], lease.TenantId, false, 2022, default);
        var line = Assert.Single(ledger.Lines);
        Assert.Equal("Confirmado", line.State);
        Assert.Equal(540, line.Rent);
        Assert.Empty(db.Payments);
    }

    [Fact]
    public async Task ActiveTransferNeverSettlesAndProviderConflictBlocksLaterConfirmation()
    {
        lease.Status = LeaseStatus.Active;
        await db.SaveChangesAsync();
        var input = Outside();
        await FinanceEndpoints.AddAsync(input, lease.LandlordId, db, null, default);
        await FinanceEndpoints.DecideAsync(input.Id, "accept", lease.TenantId, db, default);
        var row = await db.Set<FinanceEntry>().SingleAsync();
        Assert.Null(row.AcceptedAt);
        lease.Status = LeaseStatus.Expired;
        db.Add(new Payment { Id = Guid.NewGuid(), LeaseId = lease.Id, TenantId = lease.TenantId,
            LandlordId = lease.LandlordId, BillingMonth = input.RentPeriod, Type = PaymentType.MonthlyRent,
            Status = PaymentStatus.Processing, Amount = 540 });
        await db.SaveChangesAsync();
        await FinanceEndpoints.DecideAsync(input.Id, "accept", lease.TenantId, db, default);
        Assert.Null(row.AcceptedAt);
        var ledger = await FinanceLedger.ReadAsync(db, [lease], lease.TenantId, false, 2022, default);
        Assert.Equal("Conferir", ledger.Lines.Single(l => l.Id == input.Id).State);
    }

    [Fact]
    public async Task CompletedTenantNoticeLimitsReportingAndConfirmationEvenIfOriginalTermIsLonger()
    {
        lease.Status = LeaseStatus.Active;
        await db.SaveChangesAsync();
        var input = Outside();
        await FinanceEndpoints.AddAsync(input, lease.TenantId, db, null, default);
        lease.Status = LeaseStatus.TerminatedEarly;
        db.LeaseTerminationRequests.Add(new LeaseTerminationRequest { LeaseId = lease.Id,
            RequestedById = lease.TenantId, Status = "Completed", ProposedTerminationDate = lease.StartDate.AddDays(25) });
        await db.SaveChangesAsync();
        await FinanceEndpoints.DecideAsync(input.Id, "accept", lease.LandlordId, db, default);
        await FinanceEndpoints.AddAsync(input with { Id = Guid.NewGuid(), RentPeriod = new(2022, 3, 1) },
            lease.TenantId, db, null, default);
        Assert.Null((await db.Set<FinanceEntry>().SingleAsync()).AcceptedAt);
    }

    [Fact]
    public void ForecastExcludesPrepaidPeriodsAndUsesPayerShare()
    {
        lease.Status = LeaseStatus.Active;
        lease.AdvanceRentMonths = 2;
        var rows = FinanceLedger.Schedule(lease, 2022, lease.TenantId, lease.StartDate.AddMonths(3), [], []).ToList();
        Assert.Equal(9, rows.Count);
        Assert.Equal(540, rows[0].Rent);
        Assert.Equal("Em aberto", rows[0].State);
        Assert.Equal("Prevista", rows[1].State);
    }

    [Fact]
    public void RefundIsOneMovementDistinctFromOriginalCollectionAndFeesArePrivate()
    {
        var paid = new Payment { Id = Guid.NewGuid(), LeaseId = lease.Id, Type = PaymentType.MonthlyRent, PaidAt = lease.StartDate,
            Status = PaymentStatus.Refunded, Amount = 900, RentAmount = 900, PlatformFee = 30, RefundedAmount = 900 };
        var refund = new Payment { Id = Guid.NewGuid(), LeaseId = lease.Id, Type = PaymentType.MonthlyRentRefund, PaidAt = lease.StartDate,
            Status = PaymentStatus.Refunded, Amount = -900, PlatformFee = -30 };
        var lines = new[] { paid, refund }.Select(p => FinanceLedger.PaymentLine(p, true)).ToArray();
        Assert.All(lines, l => Assert.Equal("Confirmado", l.State));
        Assert.Equal(0, lines.Sum(l => l.Rent));
        Assert.Equal(0, lines.Sum(l => l.Fee));
        Assert.Equal(0, FinanceLedger.PaymentLine(paid, false).Fee);
        paid.AmountReceived = 0;
        Assert.Equal("Conferir", FinanceLedger.PaymentLine(paid, true).State);
    }

    [Fact]
    public async Task WithdrawalBeforeActivationCannotCreateOrConfirmRent()
    {
        lease.Status = LeaseStatus.ManagementEnded;
        await db.SaveChangesAsync();
        var input = Outside();
        await FinanceEndpoints.AddAsync(input, lease.TenantId, db, null, default);
        Assert.Empty(db.Set<FinanceEntry>());
        db.LeaseHistories.Add(new LeaseHistory { LeaseId = lease.Id, Action = "LeaseActivatedAfterPayment" });
        await db.SaveChangesAsync();
        await FinanceEndpoints.AddAsync(input, lease.TenantId, db, null, default);
        Assert.Single(db.Set<FinanceEntry>());
    }

    [Fact]
    public async Task StatementWaitsForReconciliationBeforeCountingARefund()
    {
        var original = new Payment { Id = Guid.NewGuid(), LeaseId = lease.Id, LandlordId = lease.LandlordId,
            TenantId = lease.TenantId, Type = PaymentType.MonthlyRent, Status = PaymentStatus.Refunded,
            PaidAt = lease.StartDate, Amount = 900, RefundedAmount = 900, RequiresReconciliation = true };
        var refund = new Payment { Id = Guid.NewGuid(), LeaseId = lease.Id, LandlordId = lease.LandlordId,
            TenantId = lease.TenantId, Type = PaymentType.MonthlyRentRefund, Status = PaymentStatus.Refunded,
            PaidAt = lease.StartDate, Amount = -900, StripePaymentIntentId = $"refund_{original.Id:N}" };
        db.Payments.AddRange(original, refund);
        await db.SaveChangesAsync();
        async Task<List<FinanceMovement>> Read() =>
            (await FinanceLedger.ReadAsync(db, [lease], lease.TenantId, false, 2022, default)).Lines;
        var pending = await Read();
        Assert.Equal(2, pending.Count);
        Assert.All(pending, row => Assert.Equal("Conferir", row.State));
        original.RequiresReconciliation = false;
        await db.SaveChangesAsync();
        var confirmed = await Read();
        Assert.All(confirmed, row => Assert.Equal("Confirmado", row.State));
        Assert.Equal(0m, confirmed.Sum(row => row.Rent));
    }

    [Fact]
    public async Task FinanceReviewCountsActionableExceptionsWithoutChangingPayments()
    {
        var now = DateTime.UtcNow;
        db.Payments.AddRange(new Payment { Id = Guid.NewGuid(), Status = PaymentStatus.Processing, CreatedAt = now.AddDays(-3) },
            new Payment { Id = Guid.NewGuid(), Status = PaymentStatus.Processing, CreatedAt = now.AddMinutes(-1) },
            new Payment { Id = Guid.NewGuid(), Status = PaymentStatus.Succeeded, RequiresReconciliation = true });
        db.ActivationCredits.Add(new ActivationCredit { Id = Guid.NewGuid(), State = CreditState.Review });
        db.Add(new FinanceEntry { Id = Guid.NewGuid(), LeaseId = lease.Id, RentPeriod = new(2022, 2, 1),
            AuthorId = lease.TenantId, PayerId = lease.TenantId, Description = "Transferência" });
        await db.SaveChangesAsync();
        var job = new FinanceReviewJob(db, NullLogger<FinanceReviewJob>.Instance);
        Assert.Equal(new FinanceReviewJob.Counts(2, 1, 1), await job.ReadAsync(now, default));
        await job.ExecuteAsync(default);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task AdminReviewLinksPriorYearFeesAndHoldsUnmatchedRefunds()
    {
        var payment = new Payment { Id = Guid.NewGuid(), LeaseId = lease.Id, Type = PaymentType.MonthlyRent,
            Status = PaymentStatus.Refunded, PaidAt = lease.StartDate, Amount = 900, RentAmount = 900,
            RefundedAmount = 900, PlatformFee = 30, FeeRefunded = 30, ProcessorCost = 2.45m };
        var refund = new Payment { Id = Guid.NewGuid(), LeaseId = lease.Id, Type = PaymentType.MonthlyRentRefund,
            Status = PaymentStatus.Refunded, PaidAt = lease.StartDate.AddYears(1), Amount = -900, PlatformFee = -30,
            StripePaymentIntentId = $"refund_{payment.Id:N}" };
        db.Payments.AddRange(payment, refund);
        await db.SaveChangesAsync();
        async Task<System.Text.Json.JsonElement> Year(int year)
        {
            var result = (Microsoft.AspNetCore.Http.IValueHttpResult)await FinanceEndpoints.OverviewAsync(year, db, default);
            return System.Text.Json.JsonSerializer.SerializeToElement(result.Value)[0];
        }
        var invoice = await Year(2022);
        Assert.Equal(2.45m, invoice.GetProperty("processorCost").GetDecimal());
        var key = invoice.GetProperty("draft").GetProperty("Key").GetString();
        Assert.Equal("wekaza:fee:" + payment.Id.ToString("N"), key);
        var credit = await Year(2023);
        Assert.Equal(payment.Id, credit.GetProperty("sourceId").GetGuid());
        var document = credit.GetProperty("draft");
        Assert.Equal(key, document.GetProperty("OriginalKey").GetString());
        Assert.Equal("credit_note", document.GetProperty("Kind").GetString());
        Assert.Equal(3000, document.GetProperty("AmountCents").GetInt64());
        Assert.Equal("Confirmado", credit.GetProperty("State").GetString());
        payment.RequiresReconciliation = true;
        await db.SaveChangesAsync();
        var held = await Year(2023);
        Assert.Equal("Conferir", held.GetProperty("State").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, held.GetProperty("draft").ValueKind);
        Assert.DoesNotContain("processorCost", System.Text.Json.JsonSerializer.Serialize(
            FinanceLedger.PaymentLine(payment, true)), StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose() => db.Dispose();
}
