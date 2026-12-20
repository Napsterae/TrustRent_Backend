using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Modules.Leasing.Mappers;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

public class DailyMaintenanceJobFiscalAlertsTests
{
    private readonly Mock<INotificationService> _notificationMock = new();
    private readonly Mock<IReviewService> _reviewMock = new();
    private readonly Mock<IStripePaymentService> _paymentMock = new();
    private readonly Mock<IMonthlyRentCollectionJob> _rentJobMock = new();

    public DailyMaintenanceJobFiscalAlertsTests()
    {
        _reviewMock.Setup(r => r.ProcessExpiredReviewsAsync()).Returns(Task.CompletedTask);
    }

    private DailyMaintenanceJob CreateJob(LeasingDbContext db)
        => new(
            db,
            _reviewMock.Object,
            _notificationMock.Object,
            _paymentMock.Object,
            _rentJobMock.Object,
            Mock.Of<ILogger<DailyMaintenanceJob>>(),
            new ConfigurationBuilder().Build());

    private static LeasingDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new LeasingDbContext(options);
    }

    private static Lease CreateLease(
        DateTime startDate,
        decimal monthlyRent = 850m,
        string contractType = "Official",
        bool isRegistered = false)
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
            DurationMonths = 12,
            AllowsRenewal = true,
            StartDate = startDate,
            EndDate = startDate.AddMonths(12),
            ContractType = contractType,
            LeaseRegime = LeaseRegime.PermanentHousing,
            TaxDocumentSubmitted = isRegistered
        };

    // --- G1: Prazo legal = fim do mês seguinte ao início do contrato (Portaria 98-A/2015) ---

    [Theory]
    [InlineData(2026, 1, 31, 2026, 2, 28)] // Jan 31 -> Feb 28 (ano não bissexto)
    [InlineData(2024, 1, 31, 2024, 2, 29)] // Jan 31 -> Feb 29 (ano bissexto)
    [InlineData(2026, 1, 1, 2026, 2, 28)]
    [InlineData(2026, 3, 31, 2026, 4, 30)]
    [InlineData(2026, 4, 10, 2026, 5, 31)]
    [InlineData(2026, 12, 15, 2027, 1, 31)] // Transição de ano
    public void GetTaxRegistrationDeadline_ReturnsEndOfFollowingMonth(
        int startYear, int startMonth, int startDay,
        int expectedYear, int expectedMonth, int expectedDay)
    {
        var start = new DateTime(startYear, startMonth, startDay, 0, 0, 0, DateTimeKind.Utc);
        var deadline = DailyMaintenanceJob.GetTaxRegistrationDeadline(start);

        Assert.Equal(new DateTime(expectedYear, expectedMonth, expectedDay, 0, 0, 0, DateTimeKind.Utc), deadline);
    }

    [Theory]
    [InlineData(1000, 100.00)]
    [InlineData(850, 85.00)]
    [InlineData(755.55, 75.56)]
    public void CalculateImpostoDoSelo_ReturnsTenPercentOfMonthlyRent(decimal rent, decimal expectedStampDuty)
    {
        Assert.Equal(expectedStampDuty, DailyMaintenanceJob.CalculateImpostoDoSelo(rent));
    }

    [Fact]
    public async Task ProcessTaxRegistrationAlertsAsync_RelativeToRealDeadline_SendsSeloReminderAtT21_T7_T0()
    {
        using var db = CreateContext();
        // Início a 31/01/2026 => prazo legal = 28/02/2026; renda 850€ => Imposto do Selo 85,00€
        var lease = CreateLease(new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc), monthlyRent: 850m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var job = CreateJob(db);

        // T-21 (2026-02-07)
        await job.ProcessTaxRegistrationAlertsAsync(new DateTime(2026, 2, 7, 7, 0, 0, DateTimeKind.Utc));
        // T-7 (2026-02-21)
        await job.ProcessTaxRegistrationAlertsAsync(new DateTime(2026, 2, 21, 7, 0, 0, DateTimeKind.Utc));
        // T-0 (2026-02-28) e repetição no mesmo dia não deve duplicar
        await job.ProcessTaxRegistrationAlertsAsync(new DateTime(2026, 2, 28, 7, 0, 0, DateTimeKind.Utc));
        await job.ProcessTaxRegistrationAlertsAsync(new DateTime(2026, 2, 28, 12, 0, 0, DateTimeKind.Utc));

        _notificationMock.Verify(n => n.SendNotificationAsync(
            lease.LandlordId,
            "TaxRegistrationAlert",
            It.Is<string>(m =>
                m.Contains("28/02/2026") &&
                m.Contains("Modelo 2") &&
                m.Contains("85,00€") &&
                m.Contains("Verba 2 TGIS") &&
                m.Contains("Portaria 98-A/2015")),
            lease.Id),
            Times.Exactly(3));
    }

    [Fact]
    public async Task ProcessTaxRegistrationAlertsAsync_MissedExactT21_FiresCatchUpAtT20AndDeduplicates()
    {
        using var db = CreateContext();
        // Início a 31/01/2026 => prazo legal = 28/02/2026 (T-21 = 07/02/2026)
        var lease = CreateLease(new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc), monthlyRent: 850m);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var job = CreateJob(db);

        // Job falha T-21 (07/02) e corre pela primeira vez a T-20 (08/02), depois novamente a T-19 (09/02)
        await job.ProcessTaxRegistrationAlertsAsync(new DateTime(2026, 2, 8, 7, 0, 0, DateTimeKind.Utc));
        await job.ProcessTaxRegistrationAlertsAsync(new DateTime(2026, 2, 9, 7, 0, 0, DateTimeKind.Utc));

        _notificationMock.Verify(n => n.SendNotificationAsync(
            lease.LandlordId,
            "TaxRegistrationAlert",
            It.Is<string>(m =>
                m.Contains("Lembrete fiscal") &&
                m.Contains("28/02/2026") &&
                m.Contains("85,00€")),
            lease.Id),
            Times.Once);

        Assert.Equal(1, await db.LegalCommunicationLogs.CountAsync(
            l => l.LeaseId == lease.Id && l.CommunicationType == "TaxRegistrationAlert_T21"));
    }

    [Fact]
    public async Task ProcessTaxRegistrationAlertsAsync_InformalUnregisteredLease_SendsPersistentFiscalWarning()
    {
        using var db = CreateContext();
        var lease = CreateLease(
            new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc),
            monthlyRent: 1200m,
            contractType: "Informal",
            isRegistered: false);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var job = CreateJob(db);

        // Dias arbitrários fora dos patamares T-21/T-7/T-0 devem emitir aviso fiscal persistente
        await job.ProcessTaxRegistrationAlertsAsync(new DateTime(2026, 2, 10, 7, 0, 0, DateTimeKind.Utc));
        await job.ProcessTaxRegistrationAlertsAsync(new DateTime(2026, 2, 11, 7, 0, 0, DateTimeKind.Utc));

        _notificationMock.Verify(n => n.SendNotificationAsync(
            lease.LandlordId,
            "InformalLeaseFiscalWarning",
            It.Is<string>(m =>
                m.Contains("Registo na AT ainda não confirmado", StringComparison.OrdinalIgnoreCase) &&
                m.Contains("Modelo 2") &&
                m.Contains("120,00€") &&
                m.Contains("Verba 2 TGIS") &&
                m.Contains("Portaria 98-A/2015") &&
                m.Contains("28/02/2026")),
            lease.Id),
            Times.Exactly(2));

        var dto = lease.ToDto();
        Assert.Equal(new DateTime(2026, 2, 28, 0, 0, 0, DateTimeKind.Utc), dto.TaxRegistrationDeadline);
        Assert.Equal(120.00m, dto.ImpostoDoSeloAmount);
        Assert.NotNull(dto.FiscalWarning);
        Assert.Contains("120,00€", dto.FiscalWarning);
    }

    [Fact]
    public async Task ProcessTaxRegistrationAlertsAsync_UnregisteredPastDeadline_SendsOverdueAlertAndTenantClsGuidanceOnce()
    {
        using var db = CreateContext();
        var lease = CreateLease(
            new DateTime(2024, 1, 31, 0, 0, 0, DateTimeKind.Utc),
            monthlyRent: 900m,
            contractType: "Official",
            isRegistered: false);
        lease.CoTenantId = Guid.NewGuid();
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        var job = CreateJob(db);

        // Ano bissexto: prazo = 29/02/2024 -> 01/03/2024 já expirou
        await job.ProcessTaxRegistrationAlertsAsync(new DateTime(2024, 3, 1, 7, 0, 0, DateTimeKind.Utc));
        await job.ProcessTaxRegistrationAlertsAsync(new DateTime(2024, 3, 2, 7, 0, 0, DateTimeKind.Utc));

        _notificationMock.Verify(n => n.SendNotificationAsync(
            lease.LandlordId,
            "TaxRegistrationAlert",
            It.Is<string>(m =>
                m.Contains("PRAZO EXPIRADO") &&
                m.Contains("29/02/2024") &&
                m.Contains("90,00€") &&
                m.Contains("Verba 2 TGIS") &&
                m.Contains("Portaria 98-A/2015")),
            lease.Id),
            Times.Once);

        Assert.DoesNotContain(await db.LegalCommunicationLogs.ToListAsync(), x => x.CommunicationType == "TaxRegistrationAlert_T0");
        _notificationMock.Verify(n => n.SendNotificationAsync(
            lease.CoTenantId!.Value, "TenantClsGuidance",
            It.Is<string>(m => m.Contains("Se o senhorio não comunicou")), lease.Id), Times.Once);

        _notificationMock.Verify(n => n.SendNotificationAsync(
            lease.TenantId,
            "TenantClsGuidance",
            It.Is<string>(m =>
                m.Contains("CLS") &&
                m.Contains("Portal das Finanças") &&
                m.Contains("Portaria 106/2025/1") &&
                m.Contains("29/02/2024")),
            lease.Id),
            Times.Once);
    }

    [Fact]
    public async Task DeclaredWithoutDocumentStopsInitialRemindersButPreservesTheInitialEstimate()
    {
        using var db = CreateContext();
        var lease = CreateLease(new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc), monthlyRent: 960m);
        lease.TaxDeclaredAt = DateTime.UtcNow;
        lease.InitialMonthlyRent = 900m;
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        await CreateJob(db).ProcessTaxRegistrationAlertsAsync(new DateTime(2026, 3, 5, 7, 0, 0, DateTimeKind.Utc));
        Assert.Empty(db.LegalCommunicationLogs);
        Assert.Null(lease.ToDto().FiscalWarning);
        Assert.False(lease.ToDto().TaxDocumentSubmitted);
        Assert.Equal(90m, lease.ToDto().ImpostoDoSeloAmount);
        Assert.Contains("28/02/2026", TrustRent.Modules.Leasing.Services.LeaseBoundaryProcessor.EndFilingReminder(lease.StartDate));
    }

    [Fact]
    public async Task ProcessTaxRegistrationAlertsAsync_RegisteredLease_SendsNoAlertsAndClearsDtoWarning()
    {
        using var db = CreateContext();
        var lease = CreateLease(
            new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc),
            monthlyRent: 900m,
            contractType: "Informal",
            isRegistered: true);
        db.Leases.Add(lease);
        await db.SaveChangesAsync();

        await CreateJob(db).ProcessTaxRegistrationAlertsAsync(new DateTime(2026, 3, 5, 7, 0, 0, DateTimeKind.Utc));

        _notificationMock.Verify(n => n.SendNotificationAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid?>()),
            Times.Never);
        Assert.Null(lease.ToDto().FiscalWarning);
    }
}
