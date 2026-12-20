using System.Globalization;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Moq;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Mappers;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Repositories;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Catalog;

public class PropertyServiceTests
{
    private readonly Mock<ICatalogUnitOfWork> _uowMock;
    private readonly Mock<IBackgroundJobClient> _bgJobsMock;
    private readonly Mock<IUserService> _userServiceMock;
    private readonly Mock<ILeasingAccessService> _leasingAccessMock;
    private readonly Mock<IPropertyRepository> _propertyRepoMock;

    public PropertyServiceTests()
    {
        _uowMock = new Mock<ICatalogUnitOfWork>();
        _bgJobsMock = new Mock<IBackgroundJobClient>();
        _userServiceMock = new Mock<IUserService>();
        _leasingAccessMock = new Mock<ILeasingAccessService>();
        _propertyRepoMock = new Mock<IPropertyRepository>();
        _uowMock.Setup(u => u.Properties).Returns(_propertyRepoMock.Object);
    }

    private (PropertyService Service, CatalogDbContext Context) CreateServiceWithContext()
    {
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new CatalogDbContext(options);

        return (new PropertyService(_uowMock.Object, _bgJobsMock.Object, context, _userServiceMock.Object, _leasingAccessMock.Object), context);
    }

    private PropertyService CreateService() => CreateServiceWithContext().Service;

    [Fact]
    public async Task SuspendedOwnerCannotCreateAListing()
    {
        var (service, db) = CreateServiceWithContext();
        var id = Guid.NewGuid();
        _userServiceMock.Setup(s => s.GetProfileAsync(id))
            .ReturnsAsync(new TrustRent.Modules.Identity.Models.User { IsSuspended = true });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreatePropertyAsync(id, CreateValidPropertyDto(), [], [], 0, []));
        Assert.Empty(db.Properties);
    }

    private static CreatePropertyDto CreateValidPropertyDto() => new()
    {
        Title = "Test",
        Description = "Descricao",
        Price = 500m,
        PropertyType = "Apartamento",
        Typology = "T1",
        Area = 50m,
        Rooms = 1,
        Bathrooms = 1,
        Floor = "1",
        District = "Lisboa",
        Municipality = "Lisboa",
        Parish = "Arroios",
        DoorNumber = "1",
        Street = "Rua Teste",
        PostalCode = "1000-001",
        AdvanceRentMonths = 0,
        LeaseRegime = "PermanentHousing"
    };

    private static List<int> CreateValidAcceptedPeriodicities() => new() { 36 };

    [Theory]
    [InlineData(null)]
    [InlineData("outdated")]
    public async Task PublicListing_RequiresCurrentDeclaration(string? version)
    {
        var (service, db) = CreateServiceWithContext();
        var dto = CreatePublishablePropertyDto();
        dto.AcceptedDeclarationVersion = version;
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreatePropertyAsync(Guid.NewGuid(), dto, [], [], 0, [], acceptedPeriodicities: [36]));
        Assert.Empty(db.RentDeclarations.Local);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publication_CapturesDeclarationWithoutRentHistory(bool generateContract)
    {
        var (service, db) = CreateServiceWithContext();
        var dto = CreatePublishablePropertyDto();
        var owner = Guid.NewGuid();
        dto.HasOfficialContract = generateContract;
        dto.DeclarationIp = "127.0.0.1";
        var result = await service.CreatePropertyAsync(owner, dto, [], [], 0, [], acceptedPeriodicities: [36]);
        var evidence = Assert.Single(db.RentDeclarations.Local);
        Assert.Equal(owner, evidence.LandlordId);
        Assert.Equal(result.PropertyId, evidence.PropertyId);
        Assert.Equal(dto.DeclarationIp, evidence.IpAddress);
        Assert.True(DeclarationEvidence.IsIntact(evidence));
        Assert.DoesNotContain("LastRent", evidence.Snapshot);
        using var snapshot = System.Text.Json.JsonDocument.Parse(evidence.Snapshot);
        Assert.Equal(generateContract, snapshot.RootElement.GetProperty("Property").GetProperty("HasOfficialContract").GetBoolean());
        Assert.Equal(generateContract, snapshot.RootElement.GetProperty("Clause").GetString() != null);
        Assert.Null(result.ModerationWarning);
        _propertyRepoMock.Verify(r => r.AddAsync(It.Is<Property>(p => p.IsPublic && p.RentDeclarationId == evidence.Id
            && p.HasOfficialContract == generateContract)), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyListing_StaysHiddenUntilOwnerRepublishesWithCurrentDeclaration(bool generateContract)
    {
        await using var db = CreateServiceWithContext().Context;
        using var uow = new CatalogUnitOfWork(db);
        var service = new PropertyService(uow, _bgJobsMock.Object, db, _userServiceMock.Object, _leasingAccessMock.Object);
        var owner = Guid.NewGuid();
        var dto = CreatePublishablePropertyDto();
        dto.HasOfficialContract = generateContract;
        var currentVersion = dto.AcceptedDeclarationVersion;
        dto.AcceptedDeclarationVersion = null;
        var legacy = dto.ToEntity(owner);
        legacy.IsUnderMaintenance = false;
        db.Properties.Add(legacy);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Task<string?> Save(Guid actor) => service.UpdatePropertyAsync(
            legacy.Id, actor, dto, [], [], [], -1, null, acceptedPeriodicities: [36]);

        Assert.True(legacy.IsPublic);
        Assert.True(legacy.ToSummaryDto().RequiresDeclaration);
        Assert.Empty((await service.SearchPropertiesAsync(new PropertySearchQuery())).Items);
        dto.IsPublic = false;
        dto.Price = 600m;
        await Save(owner);
        db.ChangeTracker.Clear();
        var draft = await db.Properties.AsNoTracking().SingleAsync();
        Assert.False(draft.IsPublic);
        Assert.Equal(600m, draft.Price);
        Assert.Null(draft.RentDeclarationId);

        dto.IsPublic = true;
        await Assert.ThrowsAsync<ArgumentException>(() => Save(owner));
        db.ChangeTracker.Clear();
        dto.AcceptedDeclarationVersion = currentVersion;
        await Assert.ThrowsAsync<Exception>(() => Save(Guid.NewGuid()));
        Assert.Empty(await db.RentDeclarations.ToListAsync());
        Assert.Empty((await service.SearchPropertiesAsync(new PropertySearchQuery())).Items);

        await Save(owner);
        db.ChangeTracker.Clear();
        var evidence = await db.RentDeclarations.SingleAsync();
        Assert.True(DeclarationEvidence.IsIntact(evidence));
        Assert.Equal(owner, evidence.LandlordId);
        Assert.Equal(legacy.Id, evidence.PropertyId);
        var published = await db.Properties.SingleAsync();
        Assert.Equal(evidence.Id, published.RentDeclarationId);
        Assert.False(published.ToSummaryDto().RequiresDeclaration);
        Assert.Equal(legacy.Id, Assert.Single((await service.SearchPropertiesAsync(new PropertySearchQuery())).Items).Id);
    }

    // --- GetPropertyByIdAsync ---

    [Fact]
    public async Task GetPropertyByIdAsync_Existing_ReturnsProperty()
    {
        var propertyId = Guid.NewGuid();
        var property = new Property
        {
            Id = propertyId,
            Title = "Test",
            LandlordId = Guid.NewGuid()
        };
        _propertyRepoMock.Setup(r => r.GetByIdWithImagesAsync(propertyId)).ReturnsAsync(property);

        var service = CreateService();
        var result = await service.GetPropertyByIdAsync(propertyId);

        Assert.NotNull(result);
        Assert.Equal(propertyId, result!.Id);
    }

    [Fact]
    public async Task GetPropertyByIdAsync_NonExistent_ReturnsNull()
    {
        _propertyRepoMock.Setup(r => r.GetByIdWithImagesAsync(It.IsAny<Guid>())).ReturnsAsync((Property?)null);

        var service = CreateService();
        var result = await service.GetPropertyByIdAsync(Guid.NewGuid());

        Assert.Null(result);
    }

    // --- GetPropertiesByLandlordAsync ---

    [Fact]
    public async Task GetPropertiesByLandlordAsync_ReturnsPropertySummaries()
    {
        var landlordId = Guid.NewGuid();
        var properties = new List<Property>
        {
            new() { Id = Guid.NewGuid(), Title = "Prop 1", LandlordId = landlordId, Images = new List<PropertyImage> { new() { Id = Guid.NewGuid(), Url = "http://test.com/1.jpg", IsMain = true } } },
            new() { Id = Guid.NewGuid(), Title = "Prop 2", LandlordId = landlordId, Images = new List<PropertyImage>() }
        };
        _propertyRepoMock.Setup(r => r.GetByLandlordIdWithImagesAsync(landlordId)).ReturnsAsync(properties);

        var service = CreateService();
        var result = (await service.GetPropertiesByLandlordAsync(landlordId)).ToList();

        Assert.Equal(2, result.Count);
    }

    // --- GetAllAmenitiesAsync ---

    [Fact]
    public async Task GetAllAmenitiesAsync_ReturnsAmenities()
    {
        var amenities = new List<Amenity>
        {
            new() { Id = Guid.NewGuid(), Name = "Wi-Fi", IconName = "wifi", Category = "Tech" },
            new() { Id = Guid.NewGuid(), Name = "Parking", IconName = "car", Category = "Facility" }
        };
        _propertyRepoMock.Setup(r => r.GetAllAmenitiesAsync()).ReturnsAsync(amenities);

        var service = CreateService();
        var result = (await service.GetAllAmenitiesAsync()).ToList();

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task SearchPropertiesAsync_WhenUserHasApplication_AnnotatesPropertySearchDto()
    {
        var (service, context) = CreateServiceWithContext();
        var tenantId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var applicationId = Guid.NewGuid();

        _propertyRepoMock
            .Setup(r => r.SearchAsync(It.IsAny<PropertySearchQuery>(), It.IsAny<IReadOnlyCollection<Guid>>()))
            .ReturnsAsync((new[]
            {
                new Property
                {
                    Id = propertyId,
                    Title = "Test",
                    District = "Lisboa",
                    Municipality = "Lisboa",
                    Parish = "Arroios",
                    Price = 950m,
                    PropertyType = "Apartamento",
                    Typology = "T2",
                    Area = 80m,
                    Rooms = 2,
                    Bathrooms = 1,
                    AllowsPets = true,
                    HasOfficialContract = true,
                    Images = new List<PropertyImage>()
                }
            }, 1));

        context.Applications.Add(new Application
        {
            Id = applicationId,
            PropertyId = propertyId,
            TenantId = tenantId,
            Message = "Aplicacao ativa",
            DurationMonths = 12,
            Status = ApplicationStatus.Pending,
            CreatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        var result = await service.SearchPropertiesAsync(new PropertySearchQuery(), tenantId);
        var item = Assert.Single(result.Items);

        Assert.True(item.HasSubmittedApplication);
        Assert.True(item.HasActiveApplication);
        Assert.Equal(applicationId, item.ExistingApplicationId);
        Assert.Equal("Pending", item.ExistingApplicationStatus);
        Assert.Equal("Lisboa", item.District);
        Assert.Equal("Lisboa", item.Municipality);
        Assert.Equal("Arroios", item.Parish);
    }

    // --- ValidateFinancialTerms (tested through CreatePropertyAsync) ---

    [Fact]
    public async Task CreatePropertyAsync_PersistsPropertyBeforeEnqueueingUploadJob()
    {
        var service = CreateService();
        var landlordId = Guid.NewGuid();
        var dto = CreateValidPropertyDto();

        var creationResult = await service.CreatePropertyAsync(
            landlordId,
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(),
            0,
            Enumerable.Empty<FileDto>(),
            acceptedPeriodicities: CreateValidAcceptedPeriodicities());

        var propertyId = creationResult.PropertyId;
        Assert.NotEqual(Guid.Empty, propertyId);
        _propertyRepoMock.Verify(r => r.AddAsync(It.Is<Property>(p => p.Id == propertyId && p.LandlordId == landlordId && p.IsUnderMaintenance)), Times.Once);
        _uowMock.Verify(u => u.SaveChangesAsync(), Times.Once);
        _bgJobsMock.Verify(bg => bg.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Once);
    }

    [Fact]
    public async Task CreatePropertyAsync_WithAcceptedPeriodicities_AddsThemToProperty()
    {
        var service = CreateService();
        var landlordId = Guid.NewGuid();
        Property? capturedProperty = null;

        _propertyRepoMock
            .Setup(r => r.AddAsync(It.IsAny<Property>()))
            .Callback<Property>(property => capturedProperty = property)
            .Returns(Task.CompletedTask);

        var dto = new CreatePropertyDto
        {
            Title = "Test",
            Description = "Descricao",
            Price = 850m,
            AdvanceRentMonths = 0,
            LeaseRegime = "PermanentHousing"
        };

        await service.CreatePropertyAsync(
            landlordId,
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(),
            0,
            Enumerable.Empty<FileDto>(),
            acceptedPeriodicities: new List<int> { 36, 48, 60 });

        Assert.NotNull(capturedProperty);
        Assert.Equal(new[] { 36, 48, 60 }, capturedProperty!.AcceptedPeriodicities.Select(p => p.DurationMonths).OrderBy(months => months));
    }

    [Fact]
    public async Task CreatePropertyAsync_WithoutLeaseRegime_ThrowsException()
    {
        var service = CreateService();
        var dto = CreateValidPropertyDto();
        dto.LeaseRegime = string.Empty;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreatePropertyAsync(Guid.NewGuid(), dto,
                Enumerable.Empty<FileDto>(),
                new List<string>(), 0,
                Enumerable.Empty<FileDto>(),
                acceptedPeriodicities: CreateValidAcceptedPeriodicities()));

        Assert.Contains("habitacao permanente", ex.Message);
    }

    [Fact]
    public async Task CreatePropertyAsync_WithoutAcceptedPeriodicities_ThrowsException()
    {
        var service = CreateService();
        var dto = CreateValidPropertyDto();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreatePropertyAsync(Guid.NewGuid(), dto,
                Enumerable.Empty<FileDto>(),
                new List<string>(), 0,
                Enumerable.Empty<FileDto>(),
                acceptedPeriodicities: new List<int>()));

        Assert.Contains("periodicidade", ex.Message);
    }

    [Fact]
    public async Task UpdatePropertyAsync_UpdatesAcceptedPeriodicitiesCollection()
    {
        var service = CreateService();
        var propertyId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var property = new Property
        {
            Id = propertyId,
            LandlordId = landlordId,
            Title = "Original",
            Description = "Descricao original",
            Price = 900m,
            PropertyType = "Apartamento",
            Typology = "T2",
            Area = 75m,
            Rooms = 2,
            Bathrooms = 1,
            Floor = "2",
            District = "Lisboa",
            Municipality = "Lisboa",
            Parish = "Arroios",
            Street = "Rua do Teste",
            DoorNumber = "10",
            PostalCode = "1000-001",
            AcceptedPeriodicities = new List<PropertyPeriodicity>
            {
                new() { Id = Guid.NewGuid(), PropertyId = propertyId, DurationMonths = 36 },
                new() { Id = Guid.NewGuid(), PropertyId = propertyId, DurationMonths = 48 }
            }
        };

        _propertyRepoMock
            .Setup(r => r.GetByIdAndLandlordWithImagesAsync(propertyId, landlordId))
            .ReturnsAsync(property);

        var dto = new CreatePropertyDto
        {
            Title = "Atualizado",
            Description = "Descricao atualizada",
            Price = 950m,
            PropertyType = "Apartamento",
            Typology = "T2",
            Area = 80m,
            Rooms = 2,
            Bathrooms = 1,
            Floor = "3",
            Street = "Rua do Teste",
            District = "Lisboa",
            Municipality = "Lisboa",
            Parish = "Arroios",
            DoorNumber = "10",
            PostalCode = "1000-001",
            AdvanceRentMonths = 0,
            LeaseRegime = "PermanentHousing"
        };

        await service.UpdatePropertyAsync(
            propertyId,
            landlordId,
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(),
            new List<Guid>(),
            -1,
            null,
            acceptedPeriodicities: new List<int> { 36, 60 });

        Assert.Equal(new[] { 36, 60 }, property.AcceptedPeriodicities.Select(p => p.DurationMonths).OrderBy(months => months));
        _uowMock.Verify(u => u.SaveChangesAsync(), Times.Once);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    public async Task Publication_RejectsAdvancesExceedingShortestOfferedTerm(int shortest, int advances)
    {
        var dto = CreateValidPropertyDto();
        dto.LeaseRegime = "NonPermanentHousing";
        dto.NonPermanentReason = "Formação académica";
        dto.IsPublic = true;
        dto.AdvanceRentMonths = advances;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateService().CreatePropertyAsync(Guid.NewGuid(), dto, [], [], 0, [],
                acceptedPeriodicities: [shortest, 6]));
        Assert.Contains("duração mais curta", error.Message);
    }

    [Fact]
    public async Task CreatePropertyAsync_AdvanceRentTooHigh_ThrowsException()
    {
        var service = CreateService();
        var dto = CreateValidPropertyDto();
        dto.AdvanceRentMonths = 3; // Max is 2

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreatePropertyAsync(Guid.NewGuid(), dto,
                Enumerable.Empty<FileDto>(),
                new List<string>(), 0,
                Enumerable.Empty<FileDto>(),
                acceptedPeriodicities: CreateValidAcceptedPeriodicities()));
    }

    [Fact]
    public async Task CreatePropertyAsync_NegativeDeposit_ThrowsException()
    {
        var service = CreateService();
        var dto = CreateValidPropertyDto();
        dto.Deposit = -100m;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreatePropertyAsync(Guid.NewGuid(), dto,
                Enumerable.Empty<FileDto>(),
                new List<string>(), 0,
                Enumerable.Empty<FileDto>(),
                acceptedPeriodicities: CreateValidAcceptedPeriodicities()));
    }

    [Fact]
    public async Task CreatePropertyAsync_DepositExceedsTwoMonthsRent_ThrowsException()
    {
        var service = CreateService();
        var dto = CreateValidPropertyDto();
        dto.Deposit = 1100m; // Max = 500 * 2 = 1000

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreatePropertyAsync(Guid.NewGuid(), dto,
                Enumerable.Empty<FileDto>(),
                new List<string>(), 0,
                Enumerable.Empty<FileDto>(),
                acceptedPeriodicities: CreateValidAcceptedPeriodicities()));
    }

    [Fact]
    public async Task CreatePropertyAsync_ZeroPriceWithDeposit_ThrowsException()
    {
        var service = CreateService();
        var dto = CreateValidPropertyDto();
        dto.Price = 0m;
        dto.Deposit = 500m;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreatePropertyAsync(Guid.NewGuid(), dto,
                Enumerable.Empty<FileDto>(),
                new List<string>(), 0,
                Enumerable.Empty<FileDto>(),
                acceptedPeriodicities: CreateValidAcceptedPeriodicities()));
    }

    // --- Publication compliance gate (DL 101-D/2020; CC art. 1070.º; DL 160/2006) ---

    private static CreatePropertyDto CreatePublishablePropertyDto() => new()
    {
        Title = "Test",
        Description = "Descricao",
        Price = 500m,
        PropertyType = "Apartamento",
        Typology = "T1",
        Area = 50m,
        Rooms = 1,
        Bathrooms = 1,
        Floor = "1",
        District = "Lisboa",
        Municipality = "Lisboa",
        Parish = "Arroios",
        DoorNumber = "1",
        Street = "Rua Teste",
        PostalCode = "1000-001",
        AdvanceRentMonths = 0,
        LeaseRegime = "PermanentHousing",
        IsPublic = true,
        AcceptedDeclarationVersion = TrustRent.Shared.Contracts.DTOs.RentalDeclaration.Version,
        EnergyClass = "B",
        EnergyCertificateNumber = "SCE-123456",
        EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1).ToString("yyyy-MM-dd"),
        UsageLicenseNumber = "LU-123",
        UsageLicenseDate = "2020-01-01",
        UsageLicenseIssuer = "Câmara Municipal de Lisboa"
    };

    [Fact]
    public async Task CreatePropertyAsync_PublicWithoutEnergyCertificate_ThrowsException()
    {
        var service = CreateService();
        var dto = CreatePublishablePropertyDto();
        dto.EnergyCertificateNumber = null;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreatePropertyAsync(Guid.NewGuid(), dto,
                Enumerable.Empty<FileDto>(),
                new List<string>(), 0,
                Enumerable.Empty<FileDto>(),
                acceptedPeriodicities: CreateValidAcceptedPeriodicities()));

        Assert.Contains("Certificado Energético", exception.Message);
    }

    [Fact]
    public async Task CreatePropertyAsync_PublicWithExpiredEnergyCertificate_ThrowsException()
    {
        var service = CreateService();
        var dto = CreatePublishablePropertyDto();
        dto.EnergyCertificateExpiryDate = DateTime.UtcNow.AddMonths(-6).ToString("yyyy-MM-dd");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreatePropertyAsync(Guid.NewGuid(), dto,
                Enumerable.Empty<FileDto>(),
                new List<string>(), 0,
                Enumerable.Empty<FileDto>(),
                acceptedPeriodicities: CreateValidAcceptedPeriodicities()));

        Assert.Contains("caducado", exception.Message);
    }

    [Fact]
    public void ParseExpiry_PtPtDates_ParsedDeterministicallyUnderEnUsCulture()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

            Assert.Equal(new DateTime(2026, 5, 7), PropertyPublicationValidator.ParseExpiry("07/05/2026"));
            Assert.Equal(new DateTime(2028, 5, 13), PropertyPublicationValidator.ParseExpiry("13/05/2028"));
            Assert.Equal(new DateTime(2028, 5, 13), PropertyPublicationValidator.ParseExpiry("2028-05-13"));
            Assert.Null(PropertyPublicationValidator.ParseExpiry("05-13-2028"));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public async Task CreatePropertyAsync_PublicWithPtPtExpiredEnergyCertificate_ThrowsEvenUnderEnUsCulture()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

            var service = CreateService();
            var dto = CreatePublishablePropertyDto();
            dto.EnergyCertificateExpiryDate = "07/05/2026"; // 7 May 2026 (expired), NOT 5 July

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.CreatePropertyAsync(Guid.NewGuid(), dto,
                    Enumerable.Empty<FileDto>(),
                    new List<string>(), 0,
                    Enumerable.Empty<FileDto>(),
                    acceptedPeriodicities: CreateValidAcceptedPeriodicities()));

            Assert.Contains("caducado", exception.Message);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public async Task CreatePropertyAsync_PublicWithPtPtValidDayOver12EnergyCertificate_AllowsPublicationUnderEnUsCulture()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

            var service = CreateService();
            var dto = CreatePublishablePropertyDto();
            dto.EnergyCertificateExpiryDate = "13/05/2028"; // 13 May 2028

            var result = await service.CreatePropertyAsync(Guid.NewGuid(), dto,
                Enumerable.Empty<FileDto>(),
                new List<string>(), 0,
                Enumerable.Empty<FileDto>(),
                acceptedPeriodicities: CreateValidAcceptedPeriodicities());

            Assert.NotEqual(Guid.Empty, result.PropertyId);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public async Task CreatePropertyAsync_PublicWithoutUsageLicense_ThrowsException()
    {
        var service = CreateService();
        var dto = CreatePublishablePropertyDto();
        dto.UsageLicenseNumber = null;
        dto.UsageLicenseDate = null;
        dto.UsageLicenseIssuer = null;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreatePropertyAsync(Guid.NewGuid(), dto,
                Enumerable.Empty<FileDto>(),
                new List<string>(), 0,
                Enumerable.Empty<FileDto>(),
                acceptedPeriodicities: CreateValidAcceptedPeriodicities()));

        Assert.Contains("Licença de Utilização", exception.Message);
    }

    [Fact]
    public async Task CreatePropertyAsync_PublicWithPre1951Exemption_AllowsPublication()
    {
        var service = CreateService();
        var dto = CreatePublishablePropertyDto();
        dto.UsageLicenseNumber = null;
        dto.UsageLicenseDate = null;
        dto.UsageLicenseIssuer = null;
        dto.UsageLicensePre1951Exempt = true;
        dto.UsageLicensePre1951Proof = "Edifício de 1948 — caderneta predial disponível";

        var result = await service.CreatePropertyAsync(
            Guid.NewGuid(),
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(), 0,
            Enumerable.Empty<FileDto>(),
            acceptedPeriodicities: CreateValidAcceptedPeriodicities());

        Assert.NotEqual(Guid.Empty, result.PropertyId);
        Assert.Null(result.ModerationWarning);
    }

    [Fact]
    public async Task CreatePropertyAsync_PublicWithValidDocuments_AllowsPublication()
    {
        var service = CreateService();
        var dto = CreatePublishablePropertyDto();

        var result = await service.CreatePropertyAsync(
            Guid.NewGuid(),
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(), 0,
            Enumerable.Empty<FileDto>(),
            acceptedPeriodicities: CreateValidAcceptedPeriodicities());

        Assert.NotEqual(Guid.Empty, result.PropertyId);
        Assert.Null(result.ModerationWarning);
    }

    [Fact]
    public async Task CreatePropertyAsync_PrivateWithoutDocuments_DoesNotThrow()
    {
        var service = CreateService();
        var dto = CreateValidPropertyDto();
        dto.IsPublic = false;

        var result = await service.CreatePropertyAsync(
            Guid.NewGuid(),
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(), 0,
            Enumerable.Empty<FileDto>(),
            acceptedPeriodicities: CreateValidAcceptedPeriodicities());

        Assert.NotEqual(Guid.Empty, result.PropertyId);
    }

    [Fact]
    public async Task UpdatePropertyAsync_PublicWithoutEnergyCertificate_ThrowsException()
    {
        var service = CreateService();
        var propertyId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        _propertyRepoMock
            .Setup(r => r.GetByIdAndLandlordWithImagesAsync(propertyId, landlordId))
            .ReturnsAsync(new Property { Id = propertyId, LandlordId = landlordId });

        var dto = CreatePublishablePropertyDto();
        dto.EnergyCertificateNumber = null;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.UpdatePropertyAsync(
                propertyId,
                landlordId,
                dto,
                Enumerable.Empty<FileDto>(),
                new List<string>(),
                new List<Guid>(),
                -1,
                null,
                acceptedPeriodicities: CreateValidAcceptedPeriodicities()));

        Assert.Contains("Certificado Energético", exception.Message);
    }

    // --- Listing text moderation (CC art. 1067.º-A; Lei 13/2017) ---

    [Fact]
    public async Task CreatePropertyAsync_DiscriminatoryText_HoldsPublicationAndStoresReason()
    {
        var service = CreateService();
        var dto = CreatePublishablePropertyDto();
        dto.Description = "Ótimo T1 no centro. Sem estudantes, por favor.";

        Property? capturedProperty = null;
        _propertyRepoMock
            .Setup(r => r.AddAsync(It.IsAny<Property>()))
            .Callback<Property>(property => capturedProperty = property)
            .Returns(Task.CompletedTask);

        var result = await service.CreatePropertyAsync(
            Guid.NewGuid(),
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(), 0,
            Enumerable.Empty<FileDto>(),
            acceptedPeriodicities: CreateValidAcceptedPeriodicities());

        Assert.NotNull(result.ModerationWarning);
        Assert.NotNull(capturedProperty);
        Assert.False(capturedProperty!.IsPublic);
        Assert.Equal("flagged", capturedProperty.ModerationStatus);
        Assert.NotNull(capturedProperty.ModerationReason);
        Assert.Contains("discriminatória", capturedProperty.ModerationReason!);
    }

    [Fact]
    public async Task UpdatePropertyAsync_DiscriminatoryText_ForcesPrivateAndFlags()
    {
        var service = CreateService();
        var propertyId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var property = new Property
        {
            Id = propertyId,
            LandlordId = landlordId,
            Title = "Original",
            Description = "Descricao original",
            IsPublic = true,
            ModerationStatus = "approved"
        };
        _propertyRepoMock
            .Setup(r => r.GetByIdAndLandlordWithImagesAsync(propertyId, landlordId))
            .ReturnsAsync(property);

        var dto = CreatePublishablePropertyDto();
        dto.Title = "T2 só para mulheres";

        var warning = await service.UpdatePropertyAsync(
            propertyId,
            landlordId,
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(),
            new List<Guid>(),
            -1,
            null,
            acceptedPeriodicities: CreateValidAcceptedPeriodicities());

        Assert.NotNull(warning);
        Assert.False(property.IsPublic);
        Assert.Equal("flagged", property.ModerationStatus);
        Assert.NotNull(property.ModerationReason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectedEdit_StaysPrivateThroughFlagAndCorrection(bool publish)
    {
        var service = CreateService();
        var property = new Property
        {
            Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), ModerationStatus = "rejected",
            ModerationReason = "Decisão anterior", RejectionNotice = "Corrige o anúncio.",
            ModeratedAt = DateTime.UtcNow, ModeratedByAdminId = Guid.NewGuid()
        };
        _propertyRepoMock.Setup(r => r.GetByIdAndLandlordWithImagesAsync(property.Id, property.LandlordId))
            .ReturnsAsync(property);
        var dto = CreatePublishablePropertyDto();
        dto.ReviewNote = " Já fiz a correção. ";
        var title = dto.Title;
        dto.Title = "T2 só para mulheres";
        async Task<string?> Save() => await service.UpdatePropertyAsync(property.Id, property.LandlordId, dto,
            Enumerable.Empty<FileDto>(), [], [], -1, null, acceptedPeriodicities: CreateValidAcceptedPeriodicities());
        await Save();
        var version = property.ModerationVersion;
        Assert.Equal("rejected", property.ModerationStatus);
        Assert.False(property.IsPublic);
        dto.Title = title;
        dto.IsPublic = publish;
        var warning = await Save();
        Assert.NotEqual(version, property.ModerationVersion);
        Assert.False(property.IsPublic);
        Assert.Equal("rejected", property.ModerationStatus);
        Assert.Equal("Decisão anterior", property.ModerationReason);
        Assert.Equal("Corrige o anúncio.", property.RejectionNotice);
        Assert.Equal(publish, property.ReviewRequestedAt.HasValue);
        Assert.Equal(publish ? "Já fiz a correção." : null, property.ReviewNote);
        Assert.Equal(publish, warning != null);
    }

    [Fact]
    public async Task UpdatePropertyAsync_CleanText_ReleasesPreviousFlag()
    {
        var service = CreateService();
        var propertyId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var property = new Property
        {
            Id = propertyId,
            LandlordId = landlordId,
            Title = "Original",
            Description = "Descricao original",
            IsPublic = false,
            ModerationStatus = "flagged",
            ModerationReason = "motivo anterior"
        };
        _propertyRepoMock
            .Setup(r => r.GetByIdAndLandlordWithImagesAsync(propertyId, landlordId))
            .ReturnsAsync(property);

        var dto = CreatePublishablePropertyDto();
        dto.Description = "Descricao limpa e neutra.";

        var warning = await service.UpdatePropertyAsync(
            propertyId,
            landlordId,
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(),
            new List<Guid>(),
            -1,
            null,
            acceptedPeriodicities: CreateValidAcceptedPeriodicities());

        Assert.Null(warning);
        Assert.Equal("pending", property.ModerationStatus);
        Assert.True(property.IsPublic);
        Assert.Null(property.ReviewRequestedAt);
        Assert.Null(property.ModerationReason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NameAloneOrClientFieldsCannotVerifyOwnership(bool nameOnly)
    {
        var id = Guid.NewGuid();
        _userServiceMock.Setup(u => u.GetProfileAsync(id)).ReturnsAsync(new User
            { Id = id, Name = "Maria Ferreira", Nif = "123456789", IsIdentityVerified = true });
        Property? saved = null;
        _propertyRepoMock.Setup(r => r.AddAsync(It.IsAny<Property>())).Callback<Property>(p => saved = p)
            .Returns(Task.CompletedTask);
        var dto = CreatePublishablePropertyDto();
        dto.CadernetaOwnerName = "Maria Ferreira";
        dto.CadernetaOwnerNif = "123456789";
        if (nameOnly) dto.ExtractedHolders = [new("Maria Ferreira", null)];
        await CreateService().CreatePropertyAsync(id, dto, [], [], 0, [], acceptedPeriodicities: CreateValidAcceptedPeriodicities());
        Assert.Equal(OwnershipVerificationStatus.Unverified, saved!.OwnershipVerificationStatus);
        Assert.Null(saved.CadernetaOwnerNif);
    }

    [Fact]
    public async Task CreatePropertyAsync_SecondHolderMatchesVerifiedLandlord_OnlyMatchesIdentity()
    {
        var service = CreateService();
        var landlordId = Guid.NewGuid();
        _userServiceMock.Setup(u => u.GetProfileAsync(landlordId)).ReturnsAsync(new User
        {
            Id = landlordId,
            Name = "Maria João Ferreira",
            Nif = "123456789",
            IsIdentityVerified = true
        });

        Property? captured = null;
        _propertyRepoMock.Setup(r => r.AddAsync(It.IsAny<Property>()))
            .Callback<Property>(p => captured = p)
            .Returns(Task.CompletedTask);

        var dto = CreatePublishablePropertyDto();
        dto.CadernetaOwnerName = "MARIA FERREIRA";
        dto.ExtractedHolders = [new("Outro titular", "987654322"), new("MARIA FERREIRA", "123456789")];

        var result = await service.CreatePropertyAsync(
            landlordId,
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(),
            0,
            Enumerable.Empty<FileDto>(),
            acceptedPeriodicities: CreateValidAcceptedPeriodicities());

        Assert.Contains("vários titulares", result.OwnershipWarning);
        Assert.NotNull(captured);
        Assert.Equal(OwnershipVerificationStatus.IdentityMatched, captured!.OwnershipVerificationStatus);
        Assert.Equal(2, captured.ExtractedHolderCount);
        Assert.Equal("123456789", captured.CadernetaOwnerNif);
        Assert.Null(captured.OwnershipVerifiedAt);
        Assert.False(captured.IsPublic);
        Assert.Equal(1, captured.AdditionalOwners);
        Assert.True(OwnerAuthority.MatchesHolder(captured, "987654322"));
        Assert.False(OwnerAuthority.MatchesHolder(captured, "123456789"));
        Assert.Contains("autorizações", result.ModerationWarning);
    }

    [Fact]
    public async Task CreatePropertyAsync_CadernetaNifMismatch_MarksMismatchWithWarningAndDoesNotBlockPublication()
    {
        var service = CreateService();
        var landlordId = Guid.NewGuid();
        _userServiceMock.Setup(u => u.GetProfileAsync(landlordId)).ReturnsAsync(new User
        {
            Id = landlordId,
            Name = "João Pedro Costa",
            Nif = "123456789",
            IsIdentityVerified = true
        });

        Property? captured = null;
        _propertyRepoMock.Setup(r => r.AddAsync(It.IsAny<Property>()))
            .Callback<Property>(p => captured = p)
            .Returns(Task.CompletedTask);

        var dto = CreatePublishablePropertyDto();
        dto.CadernetaOwnerName = "João Pedro Costa";
        dto.ExtractedHolders = [new("João Pedro Costa", "987654322")];

        var result = await service.CreatePropertyAsync(
            landlordId,
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(),
            0,
            Enumerable.Empty<FileDto>(),
            acceptedPeriodicities: CreateValidAcceptedPeriodicities());

        Assert.NotNull(result.OwnershipWarning);
        Assert.Contains("NIF", result.OwnershipWarning!);
        Assert.NotNull(captured);
        Assert.Equal(OwnershipVerificationStatus.Mismatch, captured!.OwnershipVerificationStatus);
        Assert.Null(captured.OwnershipVerifiedAt);
        Assert.NotNull(captured.OwnershipVerificationWarning);
        Assert.True(captured.IsPublic);
    }

    [Fact]
    public async Task CreatePropertyAsync_CadernetaNameMismatch_MarksMismatchWithWarning()
    {
        var service = CreateService();
        var landlordId = Guid.NewGuid();
        _userServiceMock.Setup(u => u.GetProfileAsync(landlordId)).ReturnsAsync(new User
        {
            Id = landlordId,
            Name = "Ana Sofia Almeida",
            Nif = "123456789",
            IsIdentityVerified = true
        });

        Property? captured = null;
        _propertyRepoMock.Setup(r => r.AddAsync(It.IsAny<Property>()))
            .Callback<Property>(p => captured = p)
            .Returns(Task.CompletedTask);

        var dto = CreatePublishablePropertyDto();
        dto.ExtractedHolders = [new("Carlos Manuel Pereira", "123456789")];
        dto.CadernetaOwnerNif = "123456789";

        var result = await service.CreatePropertyAsync(
            landlordId,
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(),
            0,
            Enumerable.Empty<FileDto>(),
            acceptedPeriodicities: CreateValidAcceptedPeriodicities());

        Assert.NotNull(result.OwnershipWarning);
        Assert.NotNull(captured);
        Assert.Equal(OwnershipVerificationStatus.Mismatch, captured!.OwnershipVerificationStatus);
    }

    [Fact]
    public async Task CreatePropertyAsync_UnverifiedLandlordWithMatchingNif_RemainsUnverifiedWithWarning()
    {
        var service = CreateService();
        var landlordId = Guid.NewGuid();
        _userServiceMock.Setup(u => u.GetProfileAsync(landlordId)).ReturnsAsync(new User
        {
            Id = landlordId,
            Name = "Maria Ferreira",
            Nif = "123456789",
            IsIdentityVerified = false
        });

        Property? captured = null;
        _propertyRepoMock.Setup(r => r.AddAsync(It.IsAny<Property>()))
            .Callback<Property>(p => captured = p)
            .Returns(Task.CompletedTask);

        var dto = CreatePublishablePropertyDto();
        dto.CadernetaOwnerName = "Maria Ferreira";
        dto.CadernetaOwnerNif = "123456789";

        var result = await service.CreatePropertyAsync(
            landlordId,
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(),
            0,
            Enumerable.Empty<FileDto>(),
            acceptedPeriodicities: CreateValidAcceptedPeriodicities());

        Assert.NotNull(result.OwnershipWarning);
        Assert.NotNull(captured);
        Assert.Equal(OwnershipVerificationStatus.Unverified, captured!.OwnershipVerificationStatus);
        Assert.Null(captured.OwnershipVerifiedAt);
        Assert.True(captured.IsPublic);
    }

    [Fact]
    public async Task UpdatePropertyAsync_PreservesManualAdminVerificationWhenCadernetaUnchanged()
    {
        var service = CreateService();
        var propertyId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var verifiedAt = DateTime.UtcNow.AddDays(-2);

        var property = new Property
        {
            Id = propertyId,
            LandlordId = landlordId,
            MatrixArticle = "1234",
            PropertyFraction = "A",
            CadernetaOwnerName = "Maria Ferreira",
            CadernetaOwnerNif = "999999999",
            OwnershipVerificationStatus = OwnershipVerificationStatus.Verified,
            Street = "Rua Teste", DoorNumber = "1", PostalCode = "1000-001",
            OwnershipVerifiedAt = verifiedAt,
            OwnershipVerifiedByAdminId = adminId
        };
        _propertyRepoMock
            .Setup(r => r.GetByIdAndLandlordWithImagesAsync(propertyId, landlordId))
            .ReturnsAsync(property);

        var dto = CreatePublishablePropertyDto();
        dto.MatrixArticle = "1234";
        dto.PropertyFraction = "A";
        dto.CadernetaOwnerName = "Maria Ferreira";
        dto.CadernetaOwnerNif = "999999999";

        await service.UpdatePropertyAsync(
            propertyId,
            landlordId,
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(),
            new List<Guid>(),
            -1,
            null,
            acceptedPeriodicities: CreateValidAcceptedPeriodicities());

        Assert.Equal(OwnershipVerificationStatus.Verified, property.OwnershipVerificationStatus);
        Assert.Equal(adminId, property.OwnershipVerifiedByAdminId);
        Assert.Equal(verifiedAt, property.OwnershipVerifiedAt);
    }

    [Fact]
    public async Task CreatePropertyAsync_PublicOfficialWithoutCadernetaOwnerData_SucceedsWithUtcExpiryAndUnverifiedStatus()
    {
        var service = CreateService();
        var landlordId = Guid.NewGuid();

        Property? captured = null;
        _propertyRepoMock.Setup(r => r.AddAsync(It.IsAny<Property>()))
            .Callback<Property>(p => captured = p)
            .Returns(Task.CompletedTask);

        var dto = CreatePublishablePropertyDto();
        dto.HasOfficialContract = true;
        dto.EnergyCertificateExpiryDate = "2035-12-31";
        dto.CadernetaOwnerName = null;
        dto.CadernetaOwnerNif = null;

        var result = await service.CreatePropertyAsync(
            landlordId,
            dto,
            Enumerable.Empty<FileDto>(),
            new List<string>(),
            0,
            Enumerable.Empty<FileDto>(),
            acceptedPeriodicities: new List<int> { 36, 48 });

        Assert.NotEqual(Guid.Empty, result.PropertyId);
        Assert.NotNull(captured);
        Assert.True(captured!.IsPublic);
        Assert.True(captured.HasOfficialContract);
        Assert.Null(captured.CadernetaOwnerName);
        Assert.Null(captured.CadernetaOwnerNif);
        Assert.Equal(OwnershipVerificationStatus.Unverified, captured.OwnershipVerificationStatus);
        Assert.NotNull(captured.OwnershipVerificationWarning);
        Assert.Equal(new DateTime(2035, 12, 31, 0, 0, 0, DateTimeKind.Utc), captured.EnergyCertificateExpiryDate);
        Assert.Equal(DateTimeKind.Utc, captured.EnergyCertificateExpiryDate!.Value.Kind);
        _uowMock.Verify(u => u.SaveChangesAsync(), Times.Once);
    }
}
