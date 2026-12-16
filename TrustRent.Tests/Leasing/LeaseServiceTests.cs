using Hangfire;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Moq;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

public class LeaseServiceTests
{
    private readonly Mock<ICatalogAccessService> _catalogAccessMock;
    private readonly Mock<INotificationService> _notificationMock;
    private readonly Mock<IContractGenerationService> _contractGenMock;
    private readonly Mock<ISignedPdfVerificationService> _pdfVerifyMock;
    private readonly Mock<IUserService> _userServiceMock;
    private readonly Mock<ICommunicationContentService> _communicationContentMock;
    private readonly Mock<IEmailService> _emailMock;
    private readonly Mock<IBackgroundJobClient> _bgJobsMock;

    public LeaseServiceTests()
    {
        _catalogAccessMock = new Mock<ICatalogAccessService>();
        _notificationMock = new Mock<INotificationService>();
        _contractGenMock = new Mock<IContractGenerationService>();
        _pdfVerifyMock = new Mock<ISignedPdfVerificationService>();
        _userServiceMock = new Mock<IUserService>();
        _communicationContentMock = new Mock<ICommunicationContentService>();
        _emailMock = new Mock<IEmailService>();
        _bgJobsMock = new Mock<IBackgroundJobClient>();
    }

    private (LeaseService Service, LeasingDbContext Context) CreateService()
    {
        var options = new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new LeasingDbContext(options);

        var service = new LeaseService(
            context,
            _catalogAccessMock.Object,
            _notificationMock.Object,
            _contractGenMock.Object,
            _pdfVerifyMock.Object,
            _userServiceMock.Object,
            _communicationContentMock.Object,
            _emailMock.Object,
            _bgJobsMock.Object);

        return (service, context);
    }

    private Lease CreateTestLease(Guid? tenantId = null, Guid? landlordId = null, LeaseStatus status = LeaseStatus.Pending)
    {
        return new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            TenantId = tenantId ?? Guid.NewGuid(),
            LandlordId = landlordId ?? Guid.NewGuid(),
            ApplicationId = Guid.NewGuid(),
            StartDate = DateTime.UtcNow.AddDays(30),
            EndDate = DateTime.UtcNow.AddDays(30).AddMonths(12),
            DurationMonths = 12,
            MonthlyRent = 800m,
            Deposit = 1600m,
            AdvanceRentMonths = 0,
            ContractType = "Informal",
            Status = status
        };
    }

    // --- GetLeaseByIdAsync ---

    [Fact]
    public async Task GetLeaseByIdAsync_ExistingLease_AuthorizedUser_ReturnsLease()
    {
        var (service, context) = CreateService();
        var tenantId = Guid.NewGuid();
        var lease = CreateTestLease(tenantId: tenantId);
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        var result = await service.GetLeaseByIdAsync(lease.Id, tenantId);

        Assert.NotNull(result);
        Assert.Equal(lease.Id, result!.Id);

        context.Dispose();
    }

    [Fact]
    public async Task GetLeaseByIdAsync_NonExistent_ReturnsNull()
    {
        var (service, context) = CreateService();

        var result = await service.GetLeaseByIdAsync(Guid.NewGuid(), Guid.NewGuid());

        Assert.Null(result);

        context.Dispose();
    }

    [Fact]
    public async Task GetLeaseByIdAsync_UnauthorizedUser_ThrowsUnauthorized()
    {
        var (service, context) = CreateService();
        var lease = CreateTestLease();
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => service.GetLeaseByIdAsync(lease.Id, Guid.NewGuid()));

        context.Dispose();
    }

    // --- GetLeaseByApplicationIdAsync ---

    [Fact]
    public async Task GetLeaseByApplicationIdAsync_Existing_ReturnsLease()
    {
        var (service, context) = CreateService();
        var tenantId = Guid.NewGuid();
        var lease = CreateTestLease(tenantId: tenantId);
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        var result = await service.GetLeaseByApplicationIdAsync(lease.ApplicationId, tenantId);

        Assert.NotNull(result);
        Assert.Equal(lease.ApplicationId, result!.ApplicationId);

        context.Dispose();
    }

    [Fact]
    public async Task GetLeaseByApplicationIdAsync_NonExistent_ReturnsNull()
    {
        var (service, context) = CreateService();

        var result = await service.GetLeaseByApplicationIdAsync(Guid.NewGuid(), Guid.NewGuid());

        Assert.Null(result);

        context.Dispose();
    }

    // --- GetSignatureStatusAsync ---

    [Fact]
    public async Task GetSignatureStatusAsync_LeaseWithSignatureRows_ReturnsStatusAndSynthesizesTopLevelSummary()
    {
        var (service, context) = CreateService();
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var landlordSignedAt = DateTime.UtcNow.AddHours(-1);
        var lease = CreateTestLease(tenantId: tenantId, landlordId: landlordId, status: LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Official";
        lease.RequiredSignaturesCount = 0;
        lease.Signatures.Add(new LeaseSignature
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            UserId = landlordId,
            Role = LeaseSignatoryRole.Landlord,
            SequenceOrder = 1,
            Signed = true,
            SignedAt = landlordSignedAt,
            SignatureVerified = true,
            SignatureCertSubject = "CMD - Senhorio"
        });
        lease.Signatures.Add(new LeaseSignature
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            UserId = tenantId,
            Role = LeaseSignatoryRole.Tenant,
            SequenceOrder = 2,
            Signed = false,
        });
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        var result = await service.GetSignatureStatusAsync(lease.Id, tenantId);

        Assert.NotNull(result);
        Assert.True(result!.LandlordSigned);
        Assert.True(result.LandlordSignatureVerified);
        Assert.Equal(landlordSignedAt, result.LandlordSignedAt);
        Assert.Equal("CMD - Senhorio", result.LandlordSignatureCertSubject);
        Assert.False(result.TenantSigned);
        Assert.Equal("AwaitingSignatures", result.LeaseStatus);
        Assert.Equal(2, result.RequiredSignaturesCount);
        Assert.Equal(1, result.SignedCount);
        Assert.Equal(2, result.Signatories.Count);
        Assert.Equal(new[] { "Landlord", "Tenant" }, result.Signatories.Select(s => s.Role).ToArray());
        Assert.True(result.Signatories[0].Signed);
        Assert.False(result.Signatories[1].Signed);

        context.Dispose();
    }

    [Fact]
    public async Task GetSignatureStatusAsync_LegacyLeaseWithoutSignatureRows_KeepsConfirmationsSeparateAndSynthesizesRequiredCount()
    {
        var (service, context) = CreateService();
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var coTenantId = Guid.NewGuid();

        var lease = CreateTestLease(tenantId: tenantId, landlordId: landlordId, status: LeaseStatus.AwaitingSignatures);
        lease.CoTenantId = coTenantId;
        lease.RequiredSignaturesCount = 0;
        lease.TermAcceptances.Add(new LeaseTermAcceptance
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            UserId = coTenantId,
            Role = LeaseSignatoryRole.CoTenant,
            AcceptedAt = DateTime.UtcNow.AddMinutes(-10),
        });

        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        var result = await service.GetSignatureStatusAsync(lease.Id, tenantId);

        Assert.NotNull(result);
        Assert.Equal(3, result!.RequiredSignaturesCount);
        Assert.Equal(0, result.SignedCount);
        Assert.Equal(new[] { "Landlord", "Tenant", "CoTenant" }, result.Signatories.Select(s => s.Role).ToArray());
        Assert.False(result.Signatories[2].Signed);
        Assert.NotNull(result.Signatories[2].AcceptedTermsAt);

        context.Dispose();
    }

    [Fact]
    public async Task GetSignatureStatusAsync_LeaseWithSignatureRows_DoesNotPromoteAcceptedTermsToSigned()
    {
        var (service, context) = CreateService();
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();

        var lease = CreateTestLease(tenantId: tenantId, landlordId: landlordId, status: LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Official";
        lease.RequiredSignaturesCount = 2;
        lease.Signatures.Add(new LeaseSignature
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            UserId = landlordId,
            Role = LeaseSignatoryRole.Landlord,
            SequenceOrder = 1,
            Signed = true,
            SignedAt = DateTime.UtcNow.AddHours(-1),
            SignatureVerified = true,
        });
        lease.Signatures.Add(new LeaseSignature
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            UserId = tenantId,
            Role = LeaseSignatoryRole.Tenant,
            SequenceOrder = 2,
            Signed = false,
            SignatureVerified = false,
        });
        lease.TermAcceptances.Add(new LeaseTermAcceptance
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            UserId = tenantId,
            Role = LeaseSignatoryRole.Tenant,
            AcceptedAt = DateTime.UtcNow.AddMinutes(-5),
        });
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        var result = await service.GetSignatureStatusAsync(lease.Id, tenantId);

        Assert.NotNull(result);
        Assert.False(result!.TenantSigned);
        Assert.Equal(1, result.SignedCount);

        var tenantSignatory = result.Signatories.Single(s => s.Role == "Tenant");
        Assert.False(tenantSignatory.Signed);
        Assert.Null(tenantSignatory.SignedAt);
        Assert.False(tenantSignatory.SignatureVerified);
        Assert.NotNull(tenantSignatory.AcceptedTermsAt);

        context.Dispose();
    }

    [Fact]
    public async Task GetSignatureStatusAsync_UnauthorizedUser_ThrowsUnauthorized()
    {
        var (service, context) = CreateService();
        var lease = CreateTestLease();
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => service.GetSignatureStatusAsync(lease.Id, Guid.NewGuid()));

        context.Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmLeaseStartDateAsync_InformalLease_NotifiesCurrentSignerWhenAcceptanceFlowStarts(bool requiresActivation)
    {
        var (service, context) = CreateService();
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var lease = CreateTestLease(tenantId: tenantId, landlordId: landlordId, status: LeaseStatus.Pending);
        lease.ContractType = "Informal";
        lease.RequiresServiceActivation = requiresActivation;
        lease.RentDeclarationId = Guid.NewGuid();
        lease.Signatures.Add(new LeaseSignature
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            UserId = landlordId,
            Role = LeaseSignatoryRole.Landlord,
            SequenceOrder = 1,
        });
        lease.Signatures.Add(new LeaseSignature
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            UserId = tenantId,
            Role = LeaseSignatoryRole.Tenant,
            SequenceOrder = 2,
        });
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(lease.ApplicationId)).ReturnsAsync(new ApplicationContext
        {
            Id = lease.ApplicationId,
            PropertyId = lease.PropertyId,
            TenantId = tenantId,
            LandlordId = landlordId,
            DurationMonths = lease.DurationMonths,
            RentDeclarationId = lease.RentDeclarationId,
            Price = lease.MonthlyRent,
            EnergyClass = "B", EnergyCertificateNumber = "SCE-123456",
            EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1),
        });
        _catalogAccessMock.Setup(c => c.UpdateApplicationStatusAsync(
            lease.ApplicationId,
            (int)ApplicationStatus.ContractPendingSignature,
            landlordId,
            It.IsAny<string>(),
            It.IsAny<string>())).Returns(Task.CompletedTask);

        var result = await service.ConfirmLeaseStartDateAsync(lease.Id, landlordId, new ConfirmLeaseStartDateDto
        {
            StartDate = DateTime.UtcNow.AddDays(15)
        });

        if (requiresActivation)
        {
            Assert.Equal(LeaseStatus.AwaitingServiceActivation.ToString(), result.Status);
            Assert.Null(result.AgreementText);
            lease.ServiceIntentId = "pi_activation";
            lease.ServiceTermsVersion = ServicePricing.Version;
            lease.ServiceAcceptedAt = DateTime.UtcNow;
            await context.SaveChangesAsync();
            result = await service.CompleteServiceActivationAsync(lease.Id, "pi_activation");
        }
        Assert.Equal(LeaseStatus.AwaitingSignatures.ToString(), result.Status);
        Assert.Contains("não substitui o contrato", result.AgreementText);
        Assert.Contains("Encerrar a gestão não termina o arrendamento", result.AgreementText);
        Assert.DoesNotContain("taxa de ativação", result.AgreementText);
        Assert.DoesNotContain(TrustRent.Shared.Contracts.DTOs.RentalDeclaration.Clause, result.AgreementText);
        await Assert.ThrowsAsync<ArgumentException>(() => service.AcceptLeaseTermsAsync(lease.Id, landlordId,
            new AcceptLeaseTermsDto { AcceptTerms = true, AcceptedDocumentHash = "stale" }));
        Assert.Empty(lease.TermAcceptances);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            landlordId,
            "lease",
            It.Is<string>(message => message.Contains("É a tua vez de confirmar")),
            lease.Id), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            landlordId,
            "lease",
            It.IsAny<string>(),
            lease.Id), Times.Exactly(requiresActivation ? 2 : 1));
        _notificationMock.Verify(n => n.SendNotificationAsync(
            tenantId,
            "lease",
            It.IsAny<string>(),
            lease.Id), Times.Once);

        await service.AcceptLeaseTermsAsync(lease.Id, landlordId,
            new AcceptLeaseTermsDto { AcceptTerms = true, AcceptedDocumentHash = result.AgreementHash });
        Assert.Equal(result.AgreementHash, Assert.Single(lease.TermAcceptances).AcceptedDocumentHash);
        Assert.False(lease.Signatures.Single(s => s.UserId == landlordId).SignatureVerified);
        var ready = await service.AcceptLeaseTermsAsync(lease.Id, tenantId,
            new AcceptLeaseTermsDto { AcceptTerms = true, AcceptedDocumentHash = result.AgreementHash });
        Assert.Equal("AwaitingPayment", ready.Status);
        Assert.Null(ready.ContractSignedAt);
        Assert.Null(lease.ContractFilePath);
        _bgJobsMock.Verify(j => j.Create(It.Is<Hangfire.Common.Job>(job =>
            job.Type == typeof(TrustRent.Modules.Leasing.Jobs.IContractGenerationJob)),
            It.IsAny<Hangfire.States.IState>()), Times.Never);
        Assert.Equal(2, lease.TermAcceptances.Count);
        Assert.All(lease.Signatures, signature => Assert.False(signature.SignatureVerified));
        context.Dispose();
    }

    [Fact]
    public async Task UploadRequiresPreviousVersionAndOnlyNotifiesNextSigner()
    {
        var (service, db) = CreateService();
        var lease = CreateTestLease(status: LeaseStatus.PendingLandlordSignature);
        lease.ContractType = "Official";
        lease.Signatures.AddRange([
            new() { UserId = lease.LandlordId, Role = LeaseSignatoryRole.Landlord, SequenceOrder = 1 },
            new() { UserId = lease.TenantId, Role = LeaseSignatoryRole.Tenant, SequenceOrder = 2 }
        ]);
        var original = SigningEvidenceTests.Contract();
        var path = Path.GetTempFileName();
        await File.WriteAllBytesAsync(path, original);
        try
        {
            lease.ContractFilePath = path;
            lease.ContractFileHash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(original));
            db.Add(lease);
            await db.SaveChangesAsync();
            _contractGenMock.Setup(c => c.GetContractBytesAsync(It.IsAny<string>())).Returns((string file) => File.ReadAllBytesAsync(file));
            _userServiceMock.Setup(u => u.GetProfileDtoAsync(lease.LandlordId)).ReturnsAsync(new UserProfileDto(
                lease.LandlordId, "Test Seal", "owner@example.test", null, null, null, null, null, null, false,
                null, "email", null, null, null, true, false, true, null, true, null, true, null, 0));
            var (signed, fingerprint) = SigningEvidenceTests.Seal(original);
            _pdfVerifyMock.Setup(v => v.VerifySignaturesAsync(It.IsAny<byte[]>(), 1)).ReturnsAsync(
                new PdfSignatureVerificationResult(true, 1, [new("Test Seal", "CN=Test Seal", DateTime.UtcNow, true, true, fingerprint)],
                    [Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(signed))]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UploadSignedContractAsync(
                lease.Id, lease.LandlordId, SigningEvidenceTests.Contract("Other property"), "wrong.pdf"));
            await service.UploadSignedContractAsync(lease.Id, lease.LandlordId, signed, "signed.pdf");
            Assert.Equal(LeaseStatus.PendingTenantSignature, lease.Status);
            _notificationMock.Verify(n => n.SendNotificationAsync(lease.TenantId, "lease", It.IsAny<string>(), lease.Id), Times.Once);
            Assert.Equal(signed, await service.GenerateContractAsync(lease.Id, lease.TenantId));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GenerateContractAsync(lease.Id, Guid.NewGuid()));
            await File.WriteAllBytesAsync(lease.ContractFilePath!, original);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GenerateContractAsync(lease.Id, lease.TenantId));
        }
        finally
        {
            File.Delete(path);
            if (lease.LandlordSignedFilePath != null) File.Delete(lease.LandlordSignedFilePath);
            db.Dispose();
        }
    }

    [Fact]
    public async Task RetiredCmdCannotRecordASignature()
    {
        var (service, context) = CreateService();
        var lease = CreateTestLease(status: LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Official";
        context.Leases.Add(lease);
        await context.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConfirmSignatureAsync(lease.Id, lease.TenantId, new ConfirmLeaseSignatureDto()));
        Assert.False(lease.TenantSigned);
        context.Dispose();
    }

    // --- GetLeasesForTenantAsync ---

    [Fact]
    public async Task GetLeasesForTenantAsync_MultipleLeases_ReturnsOrderedByDate()
    {
        var (service, context) = CreateService();
        var tenantId = Guid.NewGuid();

        var lease1 = CreateTestLease(tenantId: tenantId);
        lease1.CreatedAt = DateTime.UtcNow.AddDays(-10);
        var lease2 = CreateTestLease(tenantId: tenantId);
        lease2.CreatedAt = DateTime.UtcNow;

        context.Leases.AddRange(lease1, lease2);
        await context.SaveChangesAsync();

        var result = (await service.GetLeasesForTenantAsync(tenantId)).ToList();

        Assert.Equal(2, result.Count);
        Assert.Equal(lease2.Id, result[0].Id); // Most recent first

        context.Dispose();
    }

    [Fact]
    public async Task GetLeasesForTenantAsync_NoLeases_ReturnsEmpty()
    {
        var (service, context) = CreateService();

        var result = await service.GetLeasesForTenantAsync(Guid.NewGuid());

        Assert.Empty(result);

        context.Dispose();
    }

    [Theory]
    [InlineData(LeaseStatus.Active)]
    [InlineData(LeaseStatus.AwaitingSignatures)]
    [InlineData(LeaseStatus.Expired)]
    public async Task Withdrawal_IsPrivateAndIdempotent_PreservesLeaseAndRetriesFailedReceipt(LeaseStatus status)
    {
        var (service, context) = CreateService();
        using var db = context;
        var lease = CreateTestLease(status: status);
        var end = lease.EndDate;
        db.Add(lease);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.WithdrawManagementAsync(lease.Id, lease.LandlordId));
        lease.RequiresServiceActivation = true;
        lease.ServiceAcceptedAt = lease.ServicePaidAt = DateTime.UtcNow.AddDays(-30);
        await db.SaveChangesAsync();
        _userServiceMock.Setup(u => u.GetProfileAsync(lease.LandlordId)).ReturnsAsync(
            new TrustRent.Modules.Identity.Models.User { Id = lease.LandlordId, Email = "owner@example.test" });
        _emailMock.SetupSequence(m => m.SendEmailAsync("owner@example.test", It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<EmailSendOptions>())).ThrowsAsync(new IOException()).Returns(Task.CompletedTask);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.WithdrawManagementAsync(lease.Id, lease.TenantId));
        var receipt = await service.WithdrawManagementAsync(lease.Id, lease.LandlordId);
        Assert.Null(receipt.SentAt);
        Assert.Equal(receipt, await service.WithdrawManagementAsync(lease.Id, lease.LandlordId));
        Assert.Equal(status == LeaseStatus.Expired ? status : LeaseStatus.ManagementEnded, lease.Status);
        Assert.Equal(end, lease.EndDate);
        Assert.NotNull(lease.ServicePaidAt);
        var document = await db.ManagementDocuments.SingleAsync();
        document.RetryAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        var job = new TrustRent.Modules.Leasing.Jobs.ManagementEmailJob(db, _userServiceMock.Object,
            _emailMock.Object, Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustRent.Modules.Leasing.Jobs.ManagementEmailJob>.Instance);
        await job.RetryAsync();
        await job.RetryAsync();
        Assert.NotNull(document.SentAt);
        Assert.Equal(2, document.Attempts);
        Assert.Equal(receipt.Hash, ManagementDocument.Digest(document.Body));
        Assert.Empty(db.Payments);
        _catalogAccessMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EndManagement_LandlordOnly_RetainsLeaseAndHistory_NotifiesBothTenantsOnce()
    {
        var (service, context) = CreateService();
        using var db = context;
        var lease = CreateTestLease(status: LeaseStatus.Active);
        lease.CoTenantId = Guid.NewGuid();
        lease.ServicePaidAt = DateTime.UtcNow;
        var end = lease.EndDate;
        db.Add(lease);
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.EndManagementAsync(lease.Id, lease.TenantId));
        await service.EndManagementAsync(lease.Id, lease.LandlordId);
        await service.EndManagementAsync(lease.Id, lease.LandlordId);
        Assert.Equal(LeaseStatus.ManagementEnded, lease.Status);
        Assert.Equal(end, lease.EndDate);
        Assert.NotNull(lease.ManagementEndedAt);
        Assert.NotNull(lease.ServicePaidAt);
        Assert.Equal("ManagementEnded", Assert.Single(lease.History).Action);
        Assert.NotNull(await service.GetLeaseByIdAsync(lease.Id, lease.TenantId));
        Assert.Throws<InvalidOperationException>(() => LeaseValidator.ValidateCancel(lease, lease.LandlordId));
        foreach (var actor in new[] { lease.TenantId, lease.CoTenantId.Value })
            _notificationMock.Verify(n => n.SendNotificationAsync(actor, "lease", It.IsAny<string>(), lease.Id), Times.Once);
        _catalogAccessMock.VerifyNoOtherCalls();
    }

    // --- CancelLeaseAsync ---

    [Fact]
    public async Task CancelLeaseAsync_PendingLease_CancelsAndNotifies()
    {
        var (service, context) = CreateService();
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var lease = CreateTestLease(tenantId: tenantId, landlordId: landlordId, status: LeaseStatus.Pending);
        context.Leases.Add(lease);
        await context.SaveChangesAsync();

        _catalogAccessMock.Setup(c => c.UpdateApplicationStatusAsync(
            lease.ApplicationId, It.IsAny<int>(), tenantId, It.IsAny<string>(), It.IsAny<string>()))
            .Returns(Task.CompletedTask);

        var dto = new TrustRent.Modules.Leasing.Contracts.DTOs.CancelLeaseDto { Reason = "Mudança de planos" };
        var result = await service.CancelLeaseAsync(lease.Id, tenantId, dto);

        Assert.Equal(LeaseStatus.Cancelled.ToString(), result.Status);
        _notificationMock.Verify(n => n.SendNotificationAsync(landlordId, "lease", It.IsAny<string>(), lease.Id), Times.Once);
        _catalogAccessMock.Verify(c => c.UpdateApplicationStatusAsync(
            lease.ApplicationId, It.IsAny<int>(), tenantId, It.IsAny<string>(), It.IsAny<string>()), Times.Once);

        context.Dispose();
    }

    [Fact]
    public async Task CancelLeaseAsync_NonExistentLease_ThrowsKeyNotFound()
    {
        var (service, context) = CreateService();

        var dto = new TrustRent.Modules.Leasing.Contracts.DTOs.CancelLeaseDto { Reason = "Reason" };

        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.CancelLeaseAsync(Guid.NewGuid(), Guid.NewGuid(), dto));

        context.Dispose();
    }

    [Fact]
    public async Task ActivateLeaseAsync_NotifiesCoTenantAndGuarantorWhenAwaitingPaymentStarts()
    {
        var (service, context) = CreateService();
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var coTenantId = Guid.NewGuid();
        var guarantorId = Guid.NewGuid();

        var lease = CreateTestLease(tenantId: tenantId, landlordId: landlordId, status: LeaseStatus.PendingGuarantorSignature);
        lease.CoTenantId = coTenantId;
        lease.GuarantorUserId = guarantorId;
        context.Leases.Add(lease);

        _catalogAccessMock.Setup(c => c.UpdateApplicationStatusAsync(
            lease.ApplicationId,
            (int)ApplicationStatus.AwaitingPayment,
            Guid.Empty,
            It.IsAny<string>(),
            It.IsAny<string>())).Returns(Task.CompletedTask);

        var method = typeof(LeaseService).GetMethod("ActivateLeaseAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var task = method!.Invoke(service, new object[] { lease }) as Task;
        Assert.NotNull(task);
        await task!;

        Assert.Equal(LeaseStatus.AwaitingPayment, lease.Status);
        // Tenant gets 2 notifications: the "payment required" + the "add payment method" prompt (G5)
        _notificationMock.Verify(n => n.SendNotificationAsync(tenantId, "payment", It.IsAny<string>(), lease.Id), Times.AtLeastOnce);
        _notificationMock.Verify(n => n.SendNotificationAsync(landlordId, "payment", It.IsAny<string>(), lease.Id), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(coTenantId, "payment", It.Is<string>(s => s.Contains("pagamento inicial")), lease.Id), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(guarantorId, "payment", It.Is<string>(s => s.Contains("pagamento inicial")), lease.Id), Times.Once);

        context.Dispose();
    }

    [Theory]
    [InlineData(1000, 1020)]
    [InlineData(500, 900)]
    public void RentEstimator_UsesMunicipalThresholdAndLastRent(decimal rent, decimal expected)
    {
        var result = RentEstimator.Calculate(new(rent, "Lisboa", "Lisboa", "T1"), new IneCoefficientService(), new(2026, 12, 14));
        Assert.Equal(expected, result.EstimatedLimit);
    }

    [Fact]
    public void RentEstimator_DatesOptionalButMustBeConsistent()
    {
        var input = new RentEstimateInput(1000m, "Lisboa", "Lisboa", "T1", new(2024, 1, 1));
        var today = new DateOnly(2026, 12, 14);
        var coefficients = new IneCoefficientService();
        Assert.Throws<ArgumentException>(() => RentEstimator.Calculate(input, coefficients, today));
        var result = RentEstimator.Calculate(input with { LastEnd = new(2025, 12, 1) }, coefficients, today);
        Assert.Equal(1042.04m, result.EstimatedLimit);
    }

    // --- B4 / B5 / A3: Lease initiation rules ---

    private static ApplicationContext CreateValidAppContext(
        Guid appId,
        Guid propertyId,
        Guid tenantId,
        Guid landlordId,
        int durationMonths = 12,
        LeaseRegime? leaseRegime = LeaseRegime.PermanentHousing,
        bool hasOfficialContract = false,
        decimal price = 1000m,
        bool pre1951Exempt = false)
        => new()
        {
            Id = appId,
            PropertyId = propertyId,
            TenantId = tenantId,
            LandlordId = landlordId,
            DurationMonths = durationMonths,
            Status = (int)ApplicationStatus.Accepted,
            Price = price,
            RentDeclarationId = Guid.NewGuid(),
            EnergyClass = "B", EnergyCertificateNumber = "SCE-123456",
            EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1),
            Deposit = price,
            AdvanceRentMonths = 0,
            LeaseRegime = leaseRegime,
            HasOfficialContract = hasOfficialContract,
            UsageLicenseNumber = hasOfficialContract && !pre1951Exempt ? "LU-100/2020" : null,
            UsageLicenseDate = hasOfficialContract && !pre1951Exempt ? "2020-02-10" : null,
            UsageLicenseIssuer = hasOfficialContract && !pre1951Exempt ? "Câmara Municipal de Lisboa" : null,
            UsageLicensePre1951Exempt = pre1951Exempt
        };

    [Fact]
    public async Task InitiateLeaseProcedureAsync_NoDurationStipulated_DefaultsTo60Months()
    {
        var (service, context) = CreateService();
        var appId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var startDate = DateTime.UtcNow.AddDays(10);

        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appId))
            .ReturnsAsync(CreateValidAppContext(appId, Guid.NewGuid(), Guid.NewGuid(), landlordId, durationMonths: 0));

        var result = await service.InitiateLeaseProcedureAsync(appId, landlordId, new InitiateLeaseProcedureDto
        {
            ProposedStartDate = startDate
        });

        Assert.Equal(60, result.DurationMonths);
        Assert.False(result.IsOpenEnded);
        Assert.True(result.AllowsRenewal);
        Assert.NotNull(result.EndDate);
        Assert.Equal(startDate.AddMonths(60).ToUniversalTime().Date, result.EndDate!.Value.Date);

        context.Dispose();
    }

    [Fact]
    public async Task InitiateLeaseProcedureAsync_DurationAbove30Years_ClampsTo360Months()
    {
        var (service, context) = CreateService();
        var appId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var startDate = DateTime.UtcNow.AddDays(10);

        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appId))
            .ReturnsAsync(CreateValidAppContext(appId, Guid.NewGuid(), Guid.NewGuid(), landlordId, durationMonths: 420));

        var result = await service.InitiateLeaseProcedureAsync(appId, landlordId, new InitiateLeaseProcedureDto
        {
            ProposedStartDate = startDate
        });

        Assert.Equal(360, result.DurationMonths);
        Assert.NotNull(result.EndDate);
        Assert.Equal(startDate.AddMonths(360).ToUniversalTime().Date, result.EndDate!.Value.Date);

        context.Dispose();
    }

    [Fact]
    public async Task InitiateLeaseProcedureAsync_OpenEnded_SetsNoRenewalAndOpenEndedRegime()
    {
        var (service, context) = CreateService();
        var appId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();

        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appId))
            .ReturnsAsync(CreateValidAppContext(appId, Guid.NewGuid(), Guid.NewGuid(), landlordId, durationMonths: 0, leaseRegime: LeaseRegime.PermanentHousing));

        var result = await service.InitiateLeaseProcedureAsync(appId, landlordId, new InitiateLeaseProcedureDto
        {
            ProposedStartDate = DateTime.UtcNow.AddDays(10),
            IsOpenEnded = true
        });

        Assert.True(result.IsOpenEnded);
        Assert.Equal("OpenEnded", result.DurationType);
        Assert.Equal(LeaseRegime.OpenEnded, result.LeaseRegime);
        Assert.Equal(0, result.DurationMonths);
        Assert.False(result.AllowsRenewal);
        Assert.Null(result.EndDate);

        var persisted = await context.Leases.FindAsync(result.Id);
        Assert.NotNull(persisted);
        Assert.Equal(Lease.OpenEndedSentinelEndDate, persisted!.EndDate);
        Assert.Equal(LeaseRegime.PermanentHousing, persisted.HousingPurpose);

        context.Dispose();
    }

    [Fact]
    public async Task InitiateLeaseProcedureAsync_OfficialContractWithoutUsageLicenseOrExempt_ThrowsInvalidOperationException()
    {
        var (service, context) = CreateService();
        var appId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var appCtx = CreateValidAppContext(appId, Guid.NewGuid(), Guid.NewGuid(), landlordId, hasOfficialContract: true);
        appCtx.UsageLicenseNumber = null;

        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appId)).ReturnsAsync(appCtx);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.InitiateLeaseProcedureAsync(appId, landlordId, new InitiateLeaseProcedureDto
            {
                ProposedStartDate = DateTime.UtcNow.AddDays(10)
            }));

        Assert.Contains("1070", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task InitiateLeaseProcedureAsync_OfficialContractWithPre1951Exemption_Succeeds()
    {
        var (service, context) = CreateService();
        var appId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var appCtx = CreateValidAppContext(appId, Guid.NewGuid(), Guid.NewGuid(), landlordId, hasOfficialContract: true, pre1951Exempt: true);

        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appId)).ReturnsAsync(appCtx);

        var result = await service.InitiateLeaseProcedureAsync(appId, landlordId, new InitiateLeaseProcedureDto
        {
            ProposedStartDate = DateTime.UtcNow.AddDays(10)
        });

        Assert.Equal("Official", result.ContractType);
        Assert.True((await context.Leases.FindAsync(result.Id))!.AdvanceAtStart);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmLeaseStartDateAsync(result.Id, landlordId,
            new ConfirmLeaseStartDateDto { StartDate = result.StartDate }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmLeaseStartDateAsync(result.Id, appCtx.TenantId,
            new ConfirmLeaseStartDateDto { StartDate = result.StartDate.AddDays(1) }));
        var confirmed = await service.ConfirmLeaseStartDateAsync(result.Id, appCtx.TenantId,
            new ConfirmLeaseStartDateDto { StartDate = DateTime.UtcNow.AddDays(10) });
        Assert.Equal("AwaitingServiceActivation", confirmed.Status);
        _bgJobsMock.Verify(j => j.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>()), Times.Never);
        var saved = await context.Leases.FindAsync(result.Id);
        saved!.ServiceIntentId = "pi_platform";
        saved.ServiceTermsVersion = ServicePricing.VersionFor(saved);
        saved.ServiceAcceptedAt = DateTime.UtcNow;
        await context.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CompleteServiceActivationAsync(result.Id, "wrong"));
        confirmed = await service.CompleteServiceActivationAsync(result.Id, "pi_platform");
        await service.CompleteServiceActivationAsync(result.Id, "pi_platform");
        Assert.Equal("GeneratingContract", confirmed.Status);
        Assert.Null(confirmed.AgreementText);
        _bgJobsMock.Verify(j => j.Create(It.Is<Hangfire.Common.Job>(job =>
            job.Type == typeof(TrustRent.Modules.Leasing.Jobs.IContractGenerationJob)),
            It.IsAny<Hangfire.States.IState>()), Times.Once);

        context.Dispose();
    }

    [Fact]
    public async Task InitiateLeaseProcedureAsync_NoPriorLease_AllowsAnyRent()
    {
        var (service, context) = CreateService();
        var appId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appId))
            .ReturnsAsync(CreateValidAppContext(appId, Guid.NewGuid(), Guid.NewGuid(), landlordId, price: 2500m));

        var result = await service.InitiateLeaseProcedureAsync(appId, landlordId, new InitiateLeaseProcedureDto
        {
            ProposedStartDate = DateTime.UtcNow.AddDays(10)
        });

        Assert.Equal(2500m, result.MonthlyRent);

        context.Dispose();
    }

    [Fact]
    public async Task InitiateLeaseProcedureAsync_PriorLeaseSignedBeforeStatutoryWindow_NoRentCap()
    {
        var (service, context) = CreateService();
        var propertyId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var appId = Guid.NewGuid();

        context.Leases.Add(new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = propertyId,
            TenantId = Guid.NewGuid(),
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Expired,
            MonthlyRent = 500m,
            DurationMonths = 12,
            StartDate = new DateTime(2018, 10, 6),
            EndDate = new DateTime(2023, 10, 6)
        });
        await context.SaveChangesAsync();

        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appId))
            .ReturnsAsync(CreateValidAppContext(appId, propertyId, Guid.NewGuid(), landlordId, price: 1200m));

        var result = await service.InitiateLeaseProcedureAsync(appId, landlordId, new InitiateLeaseProcedureDto
        {
            ProposedStartDate = DateTime.UtcNow.AddDays(10)
        });

        Assert.Equal(1200m, result.MonthlyRent);

        context.Dispose();
    }

    [Fact]
    public async Task InitiateLeaseProcedureAsync_QualifyingPriorContract_BlocksRentAbove2Percent()
    {
        var (service, context) = CreateService();
        var propertyId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var currentYear = DateTime.UtcNow.Year;

        var priorLease = new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = propertyId,
            TenantId = Guid.NewGuid(),
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Expired,
            MonthlyRent = 1000m,
            ContractSignedAt = new DateTime(2023, 10, 6),
            DurationMonths = 12,
            StartDate = new DateTime(currentYear, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = DateTime.UtcNow.AddMonths(-1)
        };
        context.Leases.Add(priorLease);
        await context.SaveChangesAsync();

        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appId))
            .ReturnsAsync(CreateValidAppContext(appId, propertyId, Guid.NewGuid(), landlordId, price: 1050m));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.InitiateLeaseProcedureAsync(appId, landlordId, new InitiateLeaseProcedureDto
            {
                ProposedStartDate = DateTime.UtcNow.AddDays(10)
            }));

        Assert.Contains("34.º", ex.Message);
        Assert.Contains("56/2023", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task InitiateLeaseProcedureAsync_QualifyingPriorContract_AllowsRentWithin2Percent()
    {
        var (service, context) = CreateService();
        var propertyId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var currentYear = DateTime.UtcNow.Year;

        context.Leases.Add(new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = propertyId,
            TenantId = Guid.NewGuid(),
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.TerminatedEarly,
            MonthlyRent = 1000m,
            ContractSignedAt = new DateTime(2023, 10, 6),
            DurationMonths = 12,
            StartDate = new DateTime(currentYear, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = DateTime.UtcNow.AddMonths(6),
            UpdatedAt = DateTime.UtcNow.AddDays(-15)
        });
        await context.SaveChangesAsync();

        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appId))
            .ReturnsAsync(CreateValidAppContext(appId, propertyId, Guid.NewGuid(), landlordId, price: 1020m));

        var result = await service.InitiateLeaseProcedureAsync(appId, landlordId, new InitiateLeaseProcedureDto
        {
            ProposedStartDate = DateTime.UtcNow.AddDays(10)
        });

        Assert.Equal(1020m, result.MonthlyRent);

        context.Dispose();
    }

    [Fact]
    public async Task InitiateLeaseProcedureAsync_PriorLeaseWithOmittedIneYears_Allows2PercentPlusAccumulatedIne()
    {
        var (service, context) = CreateService();
        var propertyId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var currentYear = DateTime.UtcNow.Year;

        var priorLease = new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = propertyId,
            TenantId = Guid.NewGuid(),
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Expired,
            MonthlyRent = 1000m,
            ContractSignedAt = new DateTime(2023, 10, 6),
            DurationMonths = 24,
            StartDate = new DateTime(currentYear - 2, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = DateTime.UtcNow.AddDays(-5)
        };
        context.Leases.Add(priorLease);
        await context.SaveChangesAsync();

        var ineService = new IneCoefficientService();
        var (omittedCoeff, _) = ineService.GetAccumulatedCoefficient(currentYear - 2);
        var expectedMax = RentIncreaseRequest.CalculateNewRent(1000m, 1.02m * omittedCoeff);

        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appId))
            .ReturnsAsync(CreateValidAppContext(appId, propertyId, Guid.NewGuid(), landlordId, price: expectedMax));

        var result = await service.InitiateLeaseProcedureAsync(appId, landlordId, new InitiateLeaseProcedureDto
        {
            ProposedStartDate = DateTime.UtcNow.AddDays(10)
        });

        Assert.Equal(expectedMax, result.MonthlyRent);

        context.Dispose();
    }

    [Fact]
    public async Task InitiateLeaseProcedureAsync_CancelledPriorLease_DoesNotTrigger2PercentCap()
    {
        var (service, context) = CreateService();
        var propertyId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var appId = Guid.NewGuid();

        context.Leases.Add(new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = propertyId,
            TenantId = Guid.NewGuid(),
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Cancelled,
            MonthlyRent = 500m,
            DurationMonths = 12,
            StartDate = DateTime.UtcNow.AddMonths(-2),
            EndDate = DateTime.UtcNow.AddMonths(10)
        });
        await context.SaveChangesAsync();

        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appId))
            .ReturnsAsync(CreateValidAppContext(appId, propertyId, Guid.NewGuid(), landlordId, price: 1500m));

        var result = await service.InitiateLeaseProcedureAsync(appId, landlordId, new InitiateLeaseProcedureDto
        {
            ProposedStartDate = DateTime.UtcNow.AddDays(10)
        });

        Assert.Equal(1500m, result.MonthlyRent);

        context.Dispose();
    }

    [Fact]
    public async Task InitiateLeaseProcedureAsync_PriorLeaseWithCurrentYearIncrease_DoesNotDoubleCountCurrentYearIne()
    {
        var (service, context) = CreateService();
        var propertyId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var appIdWithin = Guid.NewGuid();
        var appIdAbove = Guid.NewGuid();
        var currentYear = DateTime.UtcNow.Year;

        var priorLease = new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = propertyId,
            TenantId = Guid.NewGuid(),
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Expired,
            MonthlyRent = 1000m,
            ContractSignedAt = new DateTime(2023, 10, 6),
            DurationMonths = 24,
            StartDate = new DateTime(currentYear - 2, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = DateTime.UtcNow.AddDays(-5)
        };
        context.Leases.Add(priorLease);
        context.RentIncreaseRequests.Add(new RentIncreaseRequest
        {
            LeaseId = priorLease.Id,
            RequestedById = landlordId,
            CurrentRent = 978.09m,
            ProposedRent = 1000m,
            CoefficientApplied = 1.0224m,
            CoefficientYear = currentYear,
            Applied = true,
            Status = "Effective",
            EffectiveDate = DateTime.UtcNow.AddMonths(-3),
            ContestationDeadline = DateTime.UtcNow.AddMonths(-3),
            ProcessedAt = DateTime.UtcNow.AddMonths(-3)
        });
        await context.SaveChangesAsync();

        // Apenas +2% (1020€) é permitido — o coeficiente INE do ano corrente já foi aplicado no contrato anterior.
        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appIdWithin))
            .ReturnsAsync(CreateValidAppContext(appIdWithin, propertyId, Guid.NewGuid(), landlordId, price: 1020m));
        var okResult = await service.InitiateLeaseProcedureAsync(appIdWithin, landlordId, new InitiateLeaseProcedureDto
        {
            ProposedStartDate = DateTime.UtcNow.AddDays(10)
        });
        Assert.Equal(1020m, okResult.MonthlyRent);

        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appIdAbove))
            .ReturnsAsync(CreateValidAppContext(appIdAbove, propertyId, Guid.NewGuid(), landlordId, price: 1021m));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.InitiateLeaseProcedureAsync(appIdAbove, landlordId, new InitiateLeaseProcedureDto
            {
                ProposedStartDate = DateTime.UtcNow.AddDays(10)
            }));

        context.Dispose();
    }

    [Fact]
    public async Task InitiateLeaseProcedureAsync_OpenEnded_WithNonPermanentPurpose_PreservesHousingPurpose()
    {
        var (service, context) = CreateService();
        var appId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();

        var application = CreateValidAppContext(appId, Guid.NewGuid(), Guid.NewGuid(), landlordId, durationMonths: 6, leaseRegime: LeaseRegime.NonPermanentHousing);
        application.NonPermanentReason = "Formação profissional";
        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(appId)).ReturnsAsync(application);

        var result = await service.InitiateLeaseProcedureAsync(appId, landlordId, new InitiateLeaseProcedureDto
        {
            ProposedStartDate = DateTime.UtcNow.AddDays(10),
            IsOpenEnded = true
        });

        Assert.True(result.IsOpenEnded);
        Assert.Equal(LeaseRegime.OpenEnded, result.LeaseRegime);

        var persisted = await context.Leases.FindAsync(result.Id);
        Assert.NotNull(persisted);
        Assert.Equal(LeaseRegime.OpenEnded, persisted!.LeaseRegime);
        Assert.Equal(LeaseRegime.NonPermanentHousing, persisted.HousingPurpose);

        context.Dispose();
    }

    [Fact]
    public async Task NonPermanentLease_KeepsPurposeAndDoesNotAutoRenew()
    {
        var (service, context) = CreateService();
        var application = CreateValidAppContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            durationMonths: 6, leaseRegime: LeaseRegime.NonPermanentHousing);
        _catalogAccessMock.Setup(c => c.GetApplicationContextAsync(application.Id)).ReturnsAsync(application);
        var dto = new InitiateLeaseProcedureDto { ProposedStartDate = DateTime.UtcNow.AddDays(10) };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.InitiateLeaseProcedureAsync(application.Id, application.LandlordId, dto));
        application.NonPermanentReason = "Férias ou lazer";
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.InitiateLeaseProcedureAsync(application.Id, application.LandlordId, dto));
        application.NonPermanentReason = "Formação académica";
        var lease = await service.InitiateLeaseProcedureAsync(application.Id, application.LandlordId, dto);
        Assert.Equal(application.NonPermanentReason, lease.TemporaryPurpose);
        Assert.False(lease.AllowsRenewal);
        context.Dispose();
    }
}
