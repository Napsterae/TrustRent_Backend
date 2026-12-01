using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

/// <summary>
/// Processamento pelo DailyMaintenanceJob da denúncia do senhorio para necessidade de
/// habitação (Art. 1102.º CC): lembrete 30 dias antes e efetivação na data comunicada.
/// </summary>
public class HousingNeedProcessingTests
{
    private readonly Mock<INotificationService> _notificationMock = new();
    private readonly Mock<IReviewService> _reviewMock = new();
    private readonly Mock<IStripePaymentService> _paymentMock = new();
    private readonly Mock<IMonthlyRentCollectionJob> _rentJobMock = new();

    public HousingNeedProcessingTests()
    {
        _reviewMock.Setup(r => r.ProcessExpiredReviewsAsync()).Returns(Task.CompletedTask);
    }

    private DailyMaintenanceJob CreateJob(LeasingDbContext db)
        => new(db, _reviewMock.Object, _notificationMock.Object, _paymentMock.Object,
            _rentJobMock.Object, Mock.Of<ILogger<DailyMaintenanceJob>>(),
            new ConfigurationBuilder().Build());

    private static LeasingDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new LeasingDbContext(options);
    }

    private static Lease CreateActiveLease()
        => new()
        {
            Id = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Active,
            MonthlyRent = 900m,
            Deposit = 1800m,
            DurationMonths = 24,
            LeaseRegime = LeaseRegime.PermanentHousing,
            StartDate = DateTime.UtcNow.AddMonths(-13),
            EndDate = DateTime.UtcNow.AddMonths(11),
            AllowsRenewal = true,
            IsRegisteredWithTaxAuthority = true,
            ContractType = "Official"
        };

    private static LeaseTerminationRequest CreateHousingNeedRequest(Lease lease, DateTime proposedDate)
        => new()
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            RequestedById = lease.LandlordId,
            TerminationType = "HousingNeed",
            Reason = "Habitação própria",
            RequestedAt = proposedDate.AddMonths(-6),
            RequiredNoticeDays = 180,
            EarliestTerminationDate = proposedDate,
            ProposedTerminationDate = proposedDate,
            BeneficiaryName = "Maria Silva",
            BeneficiaryRelation = "Self",
            IndemnificationAmount = lease.MonthlyRent * 12m,
            IndemnificationRequired = true,
            Status = "Pending"
        };

    [Fact]
    public async Task ExecuteAsync_HousingNeedDueDatePassed_TerminatesLeaseAndCompletesRequest()
    {
        using var db = CreateContext();
        var lease = CreateActiveLease();
        var request = CreateHousingNeedRequest(lease, DateTime.UtcNow.AddDays(-2));
        db.Leases.Add(lease);
        db.LeaseTerminationRequests.Add(request);
        await db.SaveChangesAsync();

        await CreateJob(db).ExecuteAsync();

        Assert.Equal(LeaseStatus.TerminatedEarly, lease.Status);
        Assert.Equal("Completed", request.Status);
        Assert.NotNull(request.ProcessedAt);

        var logs = await db.LegalCommunicationLogs
            .Where(l => l.LeaseId == lease.Id && l.CommunicationType == "HousingNeedCompleted")
            .ToListAsync();
        Assert.Equal(2, logs.Count); // inquilino + senhorio
        Assert.All(logs, l => Assert.False(string.IsNullOrWhiteSpace(l.ContentHash)));
        Assert.Contains("1102", logs[0].Content);

        _notificationMock.Verify(n => n.SendNotificationAsync(
            It.IsAny<Guid>(), "LeaseTerminatedEarly", It.IsAny<string>(), lease.Id),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ExecuteAsync_HousingNeedWithin30Days_SendsReminderOnce()
    {
        using var db = CreateContext();
        var lease = CreateActiveLease();
        var request = CreateHousingNeedRequest(lease, DateTime.UtcNow.AddDays(20));
        db.Leases.Add(lease);
        db.LeaseTerminationRequests.Add(request);
        await db.SaveChangesAsync();

        await CreateJob(db).ExecuteAsync();

        Assert.Equal(LeaseStatus.Active, lease.Status); // ainda dentro do pré-aviso de 6 meses
        Assert.Equal("Pending", request.Status);

        var logs = await db.LegalCommunicationLogs
            .Where(l => l.LeaseId == lease.Id && l.CommunicationType == "HousingNeedUpcomingTermination")
            .ToListAsync();
        Assert.Equal(2, logs.Count); // inquilino + senhorio

        // Idempotente: segunda execução não duplica o lembrete.
        await CreateJob(db).ExecuteAsync();

        var logsAfter = await db.LegalCommunicationLogs
            .Where(l => l.LeaseId == lease.Id && l.CommunicationType == "HousingNeedUpcomingTermination")
            .ToListAsync();
        Assert.Equal(2, logsAfter.Count);
        Assert.All(logsAfter, l => Assert.Equal(request.Id, l.TerminationRequestId));
    }

    [Fact]
    public async Task ExecuteAsync_HousingNeedReminderKeyedPerRequest_CancelledEarlierRequestDoesNotSuppressNewRequest()
    {
        using var db = CreateContext();
        var lease = CreateActiveLease();
        var cancelledRequest = CreateHousingNeedRequest(lease, DateTime.UtcNow.AddDays(15));
        cancelledRequest.Status = "Cancelled";

        var newRequest = CreateHousingNeedRequest(lease, DateTime.UtcNow.AddDays(20));

        db.Leases.Add(lease);
        db.LeaseTerminationRequests.AddRange(cancelledRequest, newRequest);
        db.LegalCommunicationLogs.Add(new LegalCommunicationLog
        {
            LeaseId = lease.Id,
            TerminationRequestId = cancelledRequest.Id,
            CommunicationType = "HousingNeedUpcomingTermination",
            SenderId = Guid.Empty,
            RecipientId = lease.TenantId,
            Content = $"Lembrete anterior (Pedido: {cancelledRequest.Id}).",
            SentAt = DateTime.UtcNow.AddDays(-10),
            SenderIpAddress = "system",
            ContentHash = "prev"
        });
        await db.SaveChangesAsync();

        await CreateJob(db).ExecuteAsync();

        var newLogs = await db.LegalCommunicationLogs
            .Where(l => l.LeaseId == lease.Id
                && l.CommunicationType == "HousingNeedUpcomingTermination"
                && l.TerminationRequestId == newRequest.Id)
            .ToListAsync();
        Assert.Equal(2, newLogs.Count); // inquilino + senhorio do novo pedido
    }

    [Fact]
    public async Task ExecuteAsync_EarlyTerminationStillProcessed_BySharedTerminationPath()
    {
        using var db = CreateContext();
        var lease = CreateActiveLease();
        var request = new LeaseTerminationRequest
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            RequestedById = lease.TenantId,
            TerminationType = "EarlyTermination",
            Reason = "Denúncia antecipada",
            RequestedAt = DateTime.UtcNow.AddMonths(-5),
            ProposedTerminationDate = DateTime.UtcNow.AddDays(-1),
            Status = "Pending"
        };
        db.Leases.Add(lease);
        db.LeaseTerminationRequests.Add(request);
        await db.SaveChangesAsync();

        await CreateJob(db).ExecuteAsync();

        Assert.Equal(LeaseStatus.TerminatedEarly, lease.Status);
        Assert.Equal("Completed", request.Status);

        var logs = await db.LegalCommunicationLogs
            .Where(l => l.LeaseId == lease.Id && l.CommunicationType == "EarlyTerminationCompleted")
            .ToListAsync();
        Assert.Equal(2, logs.Count);
    }
}
