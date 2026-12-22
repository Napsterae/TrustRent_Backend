using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Catalog;

public class ApplicationServiceTests
{
    private readonly Mock<INotificationService> _notificationMock;
    private readonly Mock<ILeasingAccessService> _leasingAccessMock;
    private readonly Mock<IUserService> _userServiceMock;
    private readonly Mock<IUserRepository> _userRepositoryMock;

    public ApplicationServiceTests()
    {
        _notificationMock = new Mock<INotificationService>();
        _leasingAccessMock = new Mock<ILeasingAccessService>();
        _userServiceMock = new Mock<IUserService>();
        _userRepositoryMock = new Mock<IUserRepository>();
    }

    private (ApplicationService Service, CatalogDbContext Context) CreateService()
    {
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new CatalogDbContext(options);

        var service = new ApplicationService(context, _notificationMock.Object, _leasingAccessMock.Object, _userServiceMock.Object, _userRepositoryMock.Object, new ServiceCollection().BuildServiceProvider());
        return (service, context);
    }

    private Property CreateTestProperty(Guid? landlordId = null)
    {
        return new Property
        {
            Id = Guid.NewGuid(),
            LandlordId = landlordId ?? Guid.NewGuid(),
            Title = "Test Property",
            Description = "A test property",
            Price = 800m,
            PropertyType = "Apartment",
            Typology = "T2",
            Area = 80m,
            Rooms = 2,
            Bathrooms = 1,
            Floor = "3",
            District = "Lisboa",
            Municipality = "Lisboa",
            Parish = "Arroios",
            DoorNumber = "1A",
            Street = "Rua Test",
            PostalCode = "1000-001",
            IsPublic = true,
            RentDeclarationId = Guid.NewGuid(),
            EnergyClass = "A", EnergyCertificateNumber = "SCE-123456",
            EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1),
            IsUnderMaintenance = false
        };
    }

    // --- SubmitApplicationAsync ---

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuspendedParticipantCannotStartANewApplication(bool owner)
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        var tenant = Guid.NewGuid();
        context.Properties.Add(property);
        await context.SaveChangesAsync();
        _userServiceMock.Setup(s => s.GetProfileAsync(owner ? property.LandlordId : tenant))
            .ReturnsAsync(new TrustRent.Modules.Identity.Models.User { IsSuspended = true });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SubmitApplicationAsync(property.Id, tenant, new SubmitApplicationDto { DurationMonths = 12 }));
        Assert.Empty(context.Applications);
    }

    [Fact]
    public async Task SubmitApplicationAsync_ValidData_CreatesApplication()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var tenantId = Guid.NewGuid();
        var dto = new SubmitApplicationDto
        {
            ShareProfile = true, // Legacy clients cannot consent to profile access during submission.
            Message = "I'm interested in this property",
            TenantNif = "234567899",
            WantsVisit = true,
            DurationMonths = 12,
            SelectedDates = new List<string> { "2025-02-01", "2025-02-05" }
        };

        var result = await service.SubmitApplicationAsync(property.Id, tenantId, dto);

        Assert.NotNull(result);
        Assert.False((await context.Applications.SingleAsync()).ShareProfile);
        Assert.Equal("Pending", result.Status);
        Assert.Equal(property.Id, result.PropertyId);

        // Verify notification sent to landlord
        _notificationMock.Verify(n => n.SendNotificationAsync(
            property.LandlordId, "application", It.IsAny<string>(), It.IsAny<Guid>()), Times.Once);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_WhenDurationIsNotAccepted_ThrowsException()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        property.AcceptedPeriodicities.Add(new PropertyPeriodicity { Id = Guid.NewGuid(), PropertyId = property.Id, DurationMonths = 36 });
        property.AcceptedPeriodicities.Add(new PropertyPeriodicity { Id = Guid.NewGuid(), PropertyId = property.Id, DurationMonths = 48 });
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<Exception>(() => service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), new SubmitApplicationDto
        {
            Message = "I'm interested in this property",
            TenantNif = "234567899",
            DurationMonths = 60
        }));

        Assert.Contains("periodicidade aceite", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_WhenPropertyHasNoAcceptedPeriodicities_AllowsManualDuration()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        property.LeaseRegime = LeaseRegime.NonPermanentHousing;
        property.NonPermanentReason = "Formação académica";
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var result = await service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), new SubmitApplicationDto
        {
            Message = "I'm interested in this property",
            TenantNif = "234567899",
            DurationMonths = 9
        });

        Assert.NotNull(result);
        Assert.Equal(9, result.DurationMonths);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_PermanentHousingWithoutAcceptedPeriodicities_StillRequiresMinimumDuration()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        property.LeaseRegime = LeaseRegime.PermanentHousing;
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<Exception>(() => service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), new SubmitApplicationDto
        {
            Message = "I'm interested in this property",
            TenantNif = "234567899",
            DurationMonths = 6
        }));

        Assert.Contains("12 meses", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_PropertyNotFound_ThrowsException()
    {
        var (service, context) = CreateService();

        var dto = new SubmitApplicationDto { Message = "Test", TenantNif = "234567899", DurationMonths = 12 };

        await Assert.ThrowsAsync<Exception>(
            () => service.SubmitApplicationAsync(Guid.NewGuid(), Guid.NewGuid(), dto));

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_PropertyNotPublic_ThrowsException()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        property.IsPublic = false;
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = new SubmitApplicationDto { Message = "Test", TenantNif = "234567899", DurationMonths = 12 };

        var ex = await Assert.ThrowsAsync<Exception>(
            () => service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), dto));
        Assert.Contains("não está disponível", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_PropertyAlreadyRented_ThrowsException()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        property.TenantId = Guid.NewGuid(); // Already has a tenant
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = new SubmitApplicationDto { Message = "Test", TenantNif = "234567899", DurationMonths = 12 };

        var ex = await Assert.ThrowsAsync<Exception>(
            () => service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), dto));
        Assert.Contains("arrendado", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_LandlordApplyingToOwnProperty_ThrowsException()
    {
        var (service, context) = CreateService();
        var landlordId = Guid.NewGuid();
        var property = CreateTestProperty(landlordId: landlordId);
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var dto = new SubmitApplicationDto { Message = "Test", TenantNif = "234567899", DurationMonths = 12 };

        var ex = await Assert.ThrowsAsync<Exception>(
            () => service.SubmitApplicationAsync(property.Id, landlordId, dto));
        Assert.Contains("proprietário", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_WhenUserAlreadyApplied_ThrowsInvalidOperationException()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        var tenantId = Guid.NewGuid();

        context.Properties.Add(property);
        context.Applications.Add(new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = tenantId,
            Message = "Primeira candidatura",
            DurationMonths = 12,
            Status = ApplicationStatus.Pending
        });
        await context.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SubmitApplicationAsync(property.Id, tenantId, new SubmitApplicationDto
        {
            Message = "Segunda tentativa",
            TenantNif = "234567899",
            DurationMonths = 12
        }));

        Assert.Contains("Já existe uma candidatura tua", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_NotificationFailure_DoesNotAbortSubmission()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        _notificationMock
            .Setup(n => n.SendNotificationAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid?>()))
            .ThrowsAsync(new Exception("notification failed"));

        var result = await service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), new SubmitApplicationDto
        {
            Message = "I'm interested in this property",
            TenantNif = "234567899",
            DurationMonths = 12
        });

        Assert.NotNull(result);
        Assert.Equal(property.Id, result.PropertyId);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_UnregisteredCoTenantEmail_DoesNotBlockSubmission()
    {
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new CatalogDbContext(options);

        var property = CreateTestProperty();
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var tenantId = Guid.NewGuid();
        var inviteServiceMock = new Mock<ICoTenantInviteService>();
        inviteServiceMock
            .Setup(s => s.CreateInviteAsync(It.IsAny<Guid>(), tenantId, It.IsAny<CreateCoTenantInviteDto>(), It.IsAny<string?>()))
            .ReturnsAsync(new CoTenantInviteDto { Id = Guid.NewGuid(), ApplicationId = Guid.NewGuid(), InviteeEmail = "missing@test.pt", Status = "Pending" });

        _userRepositoryMock.Setup(r => r.GetByIdAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, Email = "tenant@test.pt", Name = "Tenant" });
        _userRepositoryMock.Setup(r => r.GetByIdAsync(property.LandlordId))
            .ReturnsAsync(new User { Id = property.LandlordId, Email = "landlord@test.pt", Name = "Landlord" });
        _userRepositoryMock.Setup(r => r.GetByEmailAsync("missing@test.pt"))
            .ReturnsAsync((User?)null);

        var serviceProvider = new ServiceCollection()
            .AddSingleton(inviteServiceMock.Object)
            .BuildServiceProvider();

        var service = new ApplicationService(context, _notificationMock.Object, _leasingAccessMock.Object, _userServiceMock.Object, _userRepositoryMock.Object, serviceProvider);

        var result = await service.SubmitApplicationAsync(property.Id, tenantId, new SubmitApplicationDto
        {
            Message = "I'm interested in this property",
            TenantNif = "234567899",
            DurationMonths = 12,
            CoTenantEmail = "missing@test.pt"
        });

        Assert.NotNull(result);
        inviteServiceMock.Verify(s => s.CreateInviteAsync(It.IsAny<Guid>(), tenantId, It.Is<CreateCoTenantInviteDto>(dto => dto.Email == "missing@test.pt"), It.IsAny<string?>()), Times.Once);

        context.Dispose();
    }

    // --- Tenant NIF (obrigatorio, DL 160/2006 arts. 2.o-3.o) ---

    [Fact]
    public async Task SubmitApplicationAsync_MissingNif_ThrowsException()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<Exception>(() => service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), new SubmitApplicationDto
        {
            Message = "I'm interested in this property",
            TenantNif = "",
            DurationMonths = 12
        }));

        Assert.Contains("NIF", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_NifWithInvalidCheckDigit_ThrowsException()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<Exception>(() => service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), new SubmitApplicationDto
        {
            Message = "I'm interested in this property",
            TenantNif = "234567891", // check digit should be 9
            DurationMonths = 12
        }));

        Assert.Contains("NIF inv", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_NifWithWrongLength_ThrowsException()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<Exception>(() => service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), new SubmitApplicationDto
        {
            Message = "I'm interested in this property",
            TenantNif = "23456789", // only 8 digits
            DurationMonths = 12
        }));

        Assert.Contains("NIF", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_ValidNif_IsStoredOnApplication()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var tenantId = Guid.NewGuid();
        var result = await service.SubmitApplicationAsync(property.Id, tenantId, new SubmitApplicationDto
        {
            Message = "I'm interested in this property",
            TenantNif = "234567899",
            DurationMonths = 12
        });

        Assert.NotNull(result);
        var stored = await context.Applications.SingleAsync(a => a.TenantId == tenantId);
        Assert.Equal("234567899", stored.TenantNif);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_ValidNif_PopulatesUserProfileNifWhenEmpty()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var tenantId = Guid.NewGuid();
        await service.SubmitApplicationAsync(property.Id, tenantId, new SubmitApplicationDto
        {
            Message = "I'm interested in this property",
            TenantNif = "234567899",
            DurationMonths = 12
        });

        _userServiceMock.Verify(u => u.PopulateNifIfEmptyAsync(tenantId, "234567899"), Times.Once);

        context.Dispose();
    }

    // --- GetApplicationByIdAsync ---

    [Fact]
    public async Task GetApplicationByIdAsync_ExistingApplication_ReturnsDto()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);

        var application = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = Guid.NewGuid(),
            Message = "Test",
            DurationMonths = 12,
            Status = ApplicationStatus.Pending
        };
        context.Applications.Add(application);
        await context.SaveChangesAsync();

        _leasingAccessMock.Setup(l => l.GetLeaseByApplicationIdAsync(application.Id))
            .ReturnsAsync((TrustRent.Shared.Contracts.DTOs.LeaseDto?)null);

        var result = await service.GetApplicationByIdAsync(application.Id, application.TenantId);

        Assert.NotNull(result);
        Assert.Equal(application.Id, result!.Id);

        context.Dispose();
    }

    [Fact]
    public async Task GetApplicationByIdAsync_NonExistent_ReturnsNull()
    {
        var (service, context) = CreateService();

        var result = await service.GetApplicationByIdAsync(Guid.NewGuid(), Guid.NewGuid());

        Assert.Null(result);

        context.Dispose();
    }

    // --- GetApplicationsForPropertyAsync ---

    [Fact]
    public async Task GetApplicationsForPropertyAsync_MultipleApps_ReturnsAll()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);

        context.Applications.AddRange(
            new Application { Id = Guid.NewGuid(), PropertyId = property.Id, TenantId = Guid.NewGuid(), Message = "App 1", DurationMonths = 12, Status = ApplicationStatus.Pending },
            new Application { Id = Guid.NewGuid(), PropertyId = property.Id, TenantId = Guid.NewGuid(), Message = "App 2", DurationMonths = 6, Status = ApplicationStatus.GuarantorRequested }
        );
        await context.SaveChangesAsync();

        _leasingAccessMock.Setup(l => l.GetLeasesByApplicationIdsAsync(It.IsAny<IEnumerable<Guid>>()))
            .ReturnsAsync(new Dictionary<Guid, TrustRent.Shared.Contracts.DTOs.LeaseDto>());

        var result = (await service.GetApplicationsForPropertyAsync(property.Id, property.LandlordId)).ToList();

        Assert.Equal(2, result.Count);
        Assert.Equal("App 1", Assert.Single(result.Where(a => a.RequiresLandlordReview)).Message);

        context.Dispose();
    }

    // --- GetApplicationsForTenantAsync ---

    [Fact]
    public async Task GetApplicationsForTenantAsync_ReturnsOnlyTenantApps()
    {
        var (service, context) = CreateService();
        var tenantId = Guid.NewGuid();
        var property = CreateTestProperty();
        context.Properties.Add(property);

        context.Applications.AddRange(
            new Application { Id = Guid.NewGuid(), PropertyId = property.Id, TenantId = tenantId, Message = "Mine", DurationMonths = 12, Status = ApplicationStatus.Pending },
            new Application { Id = Guid.NewGuid(), PropertyId = property.Id, TenantId = Guid.NewGuid(), Message = "Other", DurationMonths = 12, Status = ApplicationStatus.Pending }
        );
        await context.SaveChangesAsync();

        _leasingAccessMock.Setup(l => l.GetLeasesByApplicationIdsAsync(It.IsAny<IEnumerable<Guid>>()))
            .ReturnsAsync(new Dictionary<Guid, TrustRent.Shared.Contracts.DTOs.LeaseDto>());

        var result = (await service.GetApplicationsForTenantAsync(tenantId)).ToList();

        Assert.Single(result);

        context.Dispose();
    }

    [Fact]
    public async Task GetApplicationsForTenantAsync_IncludesCoTenantApps()
    {
        var (service, context) = CreateService();
        var tenantId = Guid.NewGuid();
        var coTenantId = Guid.NewGuid();
        var property = CreateTestProperty();
        context.Properties.Add(property);

        context.Applications.AddRange(
            new Application { Id = Guid.NewGuid(), PropertyId = property.Id, TenantId = tenantId, CoTenantUserId = coTenantId, Message = "Joint", DurationMonths = 12, Status = ApplicationStatus.Pending },
            new Application { Id = Guid.NewGuid(), PropertyId = property.Id, TenantId = Guid.NewGuid(), Message = "Other", DurationMonths = 12, Status = ApplicationStatus.Pending }
        );
        await context.SaveChangesAsync();

        _leasingAccessMock.Setup(l => l.GetLeasesByApplicationIdsAsync(It.IsAny<IEnumerable<Guid>>()))
            .ReturnsAsync(new Dictionary<Guid, TrustRent.Shared.Contracts.DTOs.LeaseDto>());

        var result = (await service.GetApplicationsForTenantAsync(coTenantId)).ToList();

        Assert.Single(result);
        Assert.Equal(coTenantId, result[0].CoTenantUserId);

        context.Dispose();
    }

    [Fact]
    public async Task UpdateVisitStatus_CoTenantCannotConfirmInterest()
    {
        var (service, context) = CreateService();
        var coTenantId = Guid.NewGuid();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        var application = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = Guid.NewGuid(),
            CoTenantUserId = coTenantId,
            Message = "Joint",
            DurationMonths = 12,
            Status = ApplicationStatus.VisitAccepted
        };
        context.Applications.Add(application);
        await context.SaveChangesAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.UpdateVisitStatusAsync(application.Id, coTenantId, new UpdateApplicationVisitDto { Action = "TenantConfirmInterest" }));

        context.Dispose();
    }

    [Fact]
    public async Task UpdateVisitStatus_AcceptApplication_AssignsTenantAndDelistsProperty()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty(); // IsPublic = true
        context.Properties.Add(property);
        var tenantId = Guid.NewGuid();
        var application = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = tenantId,
            Message = "Approve me",
            DurationMonths = 12,
            Status = ApplicationStatus.InterestConfirmed
        };
        context.Applications.Add(application);
        await context.SaveChangesAsync();

        await service.UpdateVisitStatusAsync(application.Id, property.LandlordId, new UpdateApplicationVisitDto { Action = "Accepted" });

        var updated = await context.Properties.FindAsync(property.Id);
        Assert.Equal(tenantId, updated!.TenantId);
        Assert.False(updated.IsPublic); // approval must delist the property

        context.Dispose();
    }

    [Fact]
    public async Task GetApplicationByIdAsync_GuarantorAcceptedButNotApproved_ReturnsObserverApplication()
    {
        var (service, context) = CreateService();
        var guarantorUserId = Guid.NewGuid();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        var application = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = Guid.NewGuid(),
            Message = "Needs guarantor",
            DurationMonths = 12,
            Status = ApplicationStatus.GuarantorReview,
            GuarantorRequirementStatus = GuarantorRequirementStatus.LandlordReviewing
        };
        application.Guarantors.Add(new Guarantor
        {
            Id = Guid.NewGuid(),
            ApplicationId = application.Id,
            UserId = guarantorUserId,
            InvitedByUserId = application.TenantId,
            InviteStatus = GuarantorInviteStatus.Accepted,
            ExpiresAt = DateTime.UtcNow.AddDays(5)
        });
        context.Applications.Add(application);
        await context.SaveChangesAsync();

        var result = await service.GetApplicationByIdAsync(application.Id, guarantorUserId);

        Assert.NotNull(result);
        Assert.True(result.IsCurrentUserGuarantor);
        Assert.Equal("Guarantor", result.CurrentUserRole);

        context.Dispose();
    }

    // --- Approval gate: an unresolved obligatory guarantor requirement blocks final approval ---

    [Theory]
    [InlineData(GuarantorRequirementStatus.Requested)]
    [InlineData(GuarantorRequirementStatus.Submitted)]
    [InlineData(GuarantorRequirementStatus.LandlordReviewing)]
    [InlineData(GuarantorRequirementStatus.Rejected)]
    public async Task UpdateVisitStatus_Accept_BlockedWhileGuarantorRequirementUnresolved(GuarantorRequirementStatus requirementStatus)
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        var application = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = Guid.NewGuid(),
            Message = "Needs guarantor",
            DurationMonths = 12,
            Status = ApplicationStatus.InterestConfirmed,
            IsGuarantorRequired = true,
            GuarantorRequirementStatus = requirementStatus
        };
        context.Applications.Add(application);
        await context.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.UpdateVisitStatusAsync(application.Id, property.LandlordId, new UpdateApplicationVisitDto { Action = "Accepted" }));

        Assert.Contains("requer um fiador aprovado ou dispensado", ex.Message);
        var updated = await context.Applications.FirstAsync(a => a.Id == application.Id);
        Assert.Equal(ApplicationStatus.InterestConfirmed, updated.Status); // unchanged

        context.Dispose();
    }

    [Fact]
    public async Task Approval_RechecksListingAndInvitations_AndPreservesPreviousRental()
    {
        var (service, context) = CreateService();
        using var db = context;
        var property = CreateTestProperty();
        Application Candidate(ApplicationStatus status) => new()
        {
            Id = Guid.NewGuid(), PropertyId = property.Id, TenantId = Guid.NewGuid(), Status = status, DurationMonths = 12
        };
        var chosen = Candidate(ApplicationStatus.InterestConfirmed);
        var other = Candidate(ApplicationStatus.Pending);
        var historical = Candidate(ApplicationStatus.LeaseActive);
        var invite = new ApplicationCoTenantInvite { Id = Guid.NewGuid(), ApplicationId = chosen.Id, InviteeEmail = "co@example.test" };
        db.AddRange(property, chosen, other, historical, invite);
        await db.SaveChangesAsync();
        Task Approve() => service.UpdateVisitStatusAsync(chosen.Id, property.LandlordId, new UpdateApplicationVisitDto { Action = "Accepted" });
        await Assert.ThrowsAsync<InvalidOperationException>(Approve);
        invite.Status = CoTenantInviteStatus.Cancelled;
        property.EnergyCertificateExpiryDate = DateTime.UtcNow.AddDays(-1);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(Approve);
        property.EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1);
        await db.SaveChangesAsync();
        await Approve();
        Assert.False(property.IsPublic);
        Assert.Equal(chosen.TenantId, property.TenantId);
        Assert.Equal(ApplicationStatus.Rejected, other.Status);
        Assert.Equal(ApplicationStatus.LeaseActive, historical.Status);
        foreach (var action in new[] { "CounterPropose", "Accepted", "Reject" })
        {
            foreach (var candidate in new[] { chosen, other })
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateVisitStatusAsync(
                    candidate.Id, property.LandlordId, new UpdateApplicationVisitDto { Action = action }));
        }
        Assert.Equal(ApplicationStatus.Accepted, chosen.Status);
        Assert.Equal(ApplicationStatus.Rejected, other.Status);
        Assert.Equal(chosen.TenantId, property.TenantId);
    }

    [Fact]
    public async Task UpdateVisitStatus_Accept_AllowedWhenGuarantorRequirementApproved()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        var application = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = Guid.NewGuid(),
            Message = "Approve me",
            DurationMonths = 12,
            Status = ApplicationStatus.InterestConfirmed,
            IsGuarantorRequired = true,
            GuarantorRequirementStatus = GuarantorRequirementStatus.Approved
        };
        context.Applications.Add(application);
        await context.SaveChangesAsync();

        await service.UpdateVisitStatusAsync(application.Id, property.LandlordId, new UpdateApplicationVisitDto { Action = "Accepted" });

        var updated = await context.Applications.FirstAsync(a => a.Id == application.Id);
        Assert.Equal(ApplicationStatus.Accepted, updated.Status);
        Assert.Equal(property.TenantId, application.TenantId);

        context.Dispose();
    }

    [Fact]
    public async Task UpdateVisitStatus_Accept_AllowedWhenGuarantorRequirementWaived()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        var application = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = Guid.NewGuid(),
            Message = "Approve me",
            DurationMonths = 12,
            Status = ApplicationStatus.InterestConfirmed,
            IsGuarantorRequired = true,
            GuarantorRequirementStatus = GuarantorRequirementStatus.Waived
        };
        context.Applications.Add(application);
        await context.SaveChangesAsync();

        await service.UpdateVisitStatusAsync(application.Id, property.LandlordId, new UpdateApplicationVisitDto { Action = "Accepted" });

        var updated = await context.Applications.FirstAsync(a => a.Id == application.Id);
        Assert.Equal(ApplicationStatus.Accepted, updated.Status);

        context.Dispose();
    }

    [Fact]
    public async Task UpdateVisitStatus_Accept_UnaffectedWhenNoGuarantorRequired()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        var application = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = Guid.NewGuid(),
            Message = "Approve me",
            DurationMonths = 12,
            Status = ApplicationStatus.InterestConfirmed,
            IsGuarantorRequired = false,
            GuarantorRequirementStatus = GuarantorRequirementStatus.NotRequested
        };
        context.Applications.Add(application);
        await context.SaveChangesAsync();

        await service.UpdateVisitStatusAsync(application.Id, property.LandlordId, new UpdateApplicationVisitDto { Action = "Accepted" });

        var updated = await context.Applications.FirstAsync(a => a.Id == application.Id);
        Assert.Equal(ApplicationStatus.Accepted, updated.Status);

        context.Dispose();
    }

    // --- B4: Duração padrão (5 anos), teto 30 anos e contratos sem prazo ---

    [Theory]
    [InlineData("rejected")]
    [InlineData("flagged")]
    public async Task NewApplication_DeniedWhenVisibilityConflictsWithModeration(string status)
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        property.IsPublic = true;
        property.ModerationStatus = status;
        context.Properties.Add(property);
        await context.SaveChangesAsync();
        var error = await Assert.ThrowsAsync<Exception>(() => service.SubmitApplicationAsync(
            property.Id, Guid.NewGuid(), new SubmitApplicationDto
            {
                TenantNif = "234567899", DurationMonths = 12, Message = "Candidatura de teste"
            }));
        Assert.Contains("não está disponível", error.Message);
        Assert.Empty(context.Applications);
        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_ZeroDuration_DefaultsTo60Months()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        property.LeaseRegime = LeaseRegime.PermanentHousing;
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var result = await service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), new SubmitApplicationDto
        {
            Message = "Candidatura sem duração explícita",
            TenantNif = "234567899",
            DurationMonths = 0
        });

        Assert.Equal(60, result.DurationMonths);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_DurationAbove360Months_ClampsTo360Months()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        property.LeaseRegime = LeaseRegime.PermanentHousing;
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var result = await service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), new SubmitApplicationDto
        {
            Message = "Candidatura acima de 30 anos",
            TenantNif = "234567899",
            DurationMonths = 480
        });

        Assert.Equal(360, result.DurationMonths);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_NegativeDuration_ThrowsException()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<Exception>(() => service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), new SubmitApplicationDto
        {
            Message = "Duração negativa",
            TenantNif = "234567899",
            DurationMonths = -6
        }));

        Assert.Contains("duração válida", ex.Message);

        context.Dispose();
    }

    [Fact]
    public async Task SubmitApplicationAsync_OpenEndedRegime_SetsDurationZero()
    {
        var (service, context) = CreateService();
        var property = CreateTestProperty();
        property.LeaseRegime = LeaseRegime.OpenEnded;
        context.Properties.Add(property);
        await context.SaveChangesAsync();

        var result = await service.SubmitApplicationAsync(property.Id, Guid.NewGuid(), new SubmitApplicationDto
        {
            Message = "Contrato sem prazo",
            TenantNif = "234567899",
            DurationMonths = 24
        });

        Assert.Equal(0, result.DurationMonths);

        context.Dispose();
    }
}
