using Hangfire;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Mappers;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Shared.Contracts.DTOs;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;
using TrustRent.Shared.Services;
using TrustRent.Shared.Validation;

namespace TrustRent.Modules.Catalog.Services;

public class PropertyService : IPropertyService
{
    private readonly ICatalogUnitOfWork _uow;
    private readonly IBackgroundJobClient _backgroundJobs;
    private readonly CatalogDbContext _context;
    private readonly IUserService _userService;
    private readonly ILeasingAccessService _leasingAccess;

    public PropertyService(ICatalogUnitOfWork uow, IBackgroundJobClient backgroundJobs, CatalogDbContext context, IUserService userService, ILeasingAccessService leasingAccess)
    {
        _uow = uow;
        _backgroundJobs = backgroundJobs;
        _context = context;
        _userService = userService;
        _leasingAccess = leasingAccess;
    }

    public async Task<PropertyCreationResult> CreatePropertyAsync(
        Guid landlordId,
        CreatePropertyDto dto,
        IEnumerable<FileDto> images,
        IList<string> imageCategories,
        int mainImageIndex,
        IEnumerable<FileDto> documents,
        IList<Guid>? amenityIds = null,
        IList<int>? acceptedPeriodicities = null)
    {
        await _userService.RequireMarketplaceAsync(landlordId);
        ValidateFinancialTerms(dto);
        ValidateLeaseTerms(dto, acceptedPeriodicities);
        if (dto.IsPublic)
            PropertyPublicationValidator.ValidatePublication(dto);

        var normalizedAmenityIds = AmenityCatalog.NormalizeForPropertyForm(amenityIds, dto);

        // 1. Mapear o DTO para o nosso Modelo da Base de Dados
        var property = dto.ToEntity(landlordId);
        RecordDeclaration(property, dto);

        // Adicionar comodidades selecionadas
        if (normalizedAmenityIds.Count > 0)
        {
            foreach (var amenityId in normalizedAmenityIds)
            {
                property.Amenities.Add(new PropertyAmenity { PropertyId = property.Id, AmenityId = amenityId });
            }
        }

        AmenityCatalog.ApplyPropertyFeatureFlags(property, normalizedAmenityIds);

        // Adicionar periodicidades selecionadas
        if (acceptedPeriodicities != null)
        {
            foreach (var months in acceptedPeriodicities)
            {
                property.AcceptedPeriodicities.Add(new PropertyPeriodicity
                {
                    Id = Guid.NewGuid(),
                    PropertyId = property.Id,
                    DurationMonths = months
                });
            }
        }

        var tempFolder = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "temp-uploads", property.Id.ToString());
        Directory.CreateDirectory(tempFolder);

        var savedFilePaths = new List<string>();

        foreach (var img in images)
        {
            if (img.Content.Length > 0)
            {
                var tempPath = Path.Combine(tempFolder, Guid.NewGuid() + Path.GetExtension(img.FileName));
                using (var stream = new FileStream(tempPath, FileMode.Create))
                {
                    await img.Content.CopyToAsync(stream);
                }
                savedFilePaths.Add(tempPath);
            }
        }

        var moderationWarning = ApplyListingModeration(property);
        await ApplyOwnershipVerificationAsync(property, landlordId, cadernetaChanged: true);

        property.IsUnderMaintenance = true;
        await _uow.Properties.AddAsync(property);
        await _uow.SaveChangesAsync();

        _backgroundJobs.Enqueue<Jobs.IPropertyUploadJob>(job =>
            job.ProcessCreationAsync(property.Id, landlordId, savedFilePaths, imageCategories.ToList(), mainImageIndex)
        );

        return new PropertyCreationResult(property.Id, moderationWarning, property.OwnershipVerificationWarning); // Devolvemos o ID para o Frontend poder redirecionar o utilizador
    }

    public async Task<IEnumerable<PropertySummaryDto>> GetPropertiesByLandlordAsync(Guid landlordId)
    {
        var properties = await _uow.Properties.GetByLandlordIdWithImagesAsync(landlordId);

        return properties.ToSummaryDtoList();
    }

    // Vai buscar o imóvel e traz as imagens agarradas
    public async Task<Property?> GetPropertyByIdAsync(Guid propertyId)
    {
        return await _uow.Properties.GetByIdWithImagesAsync(propertyId);
    }

    public async Task<PropertyTenantManagementDto> GetTenantManagementAsync(Guid propertyId, Guid landlordId)
    {
        var property = await _context.Properties
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == propertyId && p.LandlordId == landlordId)
            ?? throw new KeyNotFoundException("Imóvel não encontrado ou sem permissão de gestão.");

        var leases = await _leasingAccess.GetLeasesByPropertyIdAsync(propertyId);

        var currentLease = leases
            .FirstOrDefault(l => l.Status == LeaseStatus.Active.ToString())
            ?? leases.FirstOrDefault(l => property.TenantId.HasValue && l.TenantId == property.TenantId.Value && l.Status != LeaseStatus.Cancelled.ToString());

        var tenantIds = leases.Select(l => l.TenantId).Distinct().ToList();
        var tenantProfiles = new Dictionary<Guid, PropertyManagedTenantDto>();

        foreach (var tenantId in tenantIds)
        {
            var profile = await _userService.GetProfileDtoAsync(tenantId);
            if (profile == null) continue;

            tenantProfiles[tenantId] = new PropertyManagedTenantDto
            {
                Id = profile.Id,
                Name = profile.Name,
                Email = profile.Email,
                PhoneCountryCode = profile.PhoneCountryCode,
                PhoneNumber = profile.PhoneNumber,
                Nif = profile.Nif,
                ProfilePictureUrl = profile.ProfilePictureUrl,
                TrustScore = profile.TrustScore,
                IsIdentityVerified = profile.IsIdentityVerified,
                IsNoDebtVerified = profile.IsNoDebtVerified
            };
        }

        var history = leases
            .Where(lease => currentLease == null || lease.Id != currentLease.Id)
            .Where(lease => tenantProfiles.ContainsKey(lease.TenantId))
            .Select(lease => new PropertyTenantHistoryEntryDto
            {
                LeaseId = lease.Id,
                Tenant = tenantProfiles[lease.TenantId],
                StartDate = lease.StartDate,
                EndDate = lease.EndDate,
                CreatedAt = lease.CreatedAt,
                ContractSignedAt = lease.ContractSignedAt,
                MonthlyRent = lease.MonthlyRent,
                Deposit = lease.Deposit,
                AdvanceRentMonths = lease.AdvanceRentMonths,
                DurationMonths = lease.DurationMonths,
                ContractType = lease.ContractType,
                Status = lease.Status,
                IsCurrent = false
            })
            .OrderByDescending(lease => lease.EndDate ?? lease.StartDate)
            .ToList();

        return new PropertyTenantManagementDto
        {
            CurrentTenant = currentLease != null && tenantProfiles.TryGetValue(currentLease.TenantId, out var currentTenant)
                ? currentTenant
                : null,
            CurrentLease = currentLease,
            TenantHistory = history
        };
    }

    // Atualiza os dados de texto e adiciona novas imagens se existirem
    public async Task<string?> UpdatePropertyAsync(
        Guid propertyId,
        Guid landlordId,
        CreatePropertyDto dto,
        IEnumerable<FileDto> newImages,
        IList<string> imageCategories,
        IList<Guid> retainedImageIds,
        int mainImageIndex,
        Guid? mainRetainedImageId,
        IList<Guid>? amenityIds = null,
        IList<int>? acceptedPeriodicities = null)
    {
        ValidateFinancialTerms(dto);
        ValidateLeaseTerms(dto, acceptedPeriodicities);
        if (dto.IsPublic)
            PropertyPublicationValidator.ValidatePublication(dto);

        var normalizedAmenityIds = AmenityCatalog.NormalizeForPropertyForm(amenityIds, dto);

        // 1. Carregar a entidade com todas as suas coleções
        var property = await _uow.Properties.GetByIdAndLandlordWithImagesAsync(propertyId, landlordId);

        if (property == null) throw new Exception("Imóvel não encontrado ou não te pertence.");

        if (dto.IsPublic) await _userService.RequireMarketplaceAsync(landlordId);
        if (dto.IsPublic && property.TenantId.HasValue)
            throw new InvalidOperationException("Confirme a entrega do imóvel antes de voltar a publicar.");

        // 2. Atualizar campos de texto (Usando o Mapper)
        var cadernetaChanged =
            !string.Equals(property.MatrixArticle, dto.MatrixArticle, StringComparison.Ordinal) ||
            !string.Equals(property.PropertyFraction, dto.PropertyFraction, StringComparison.Ordinal) ||
            !string.Equals(NifValidator.Normalize(property.CadernetaOwnerNif), NifValidator.Normalize(dto.CadernetaOwnerNif), StringComparison.Ordinal) ||
            !string.Equals(property.CadernetaOwnerName?.Trim(), dto.CadernetaOwnerName?.Trim(), StringComparison.Ordinal);

        var previousKey = DeclarationEvidence.PropertyKey(property);
        dto.UpdateEntity(property);
        if (previousKey != DeclarationEvidence.PropertyKey(property)) property.RentDeclarationId = null;
        RecordDeclaration(property, dto);
        property.UpdatedAt = DateTime.UtcNow;
        var moderationWarning = ApplyListingModeration(property);
        await ApplyOwnershipVerificationAsync(property, landlordId, cadernetaChanged);
        AmenityCatalog.ApplyPropertyFeatureFlags(property, normalizedAmenityIds);

        // 3. Atualizar Comodidades (Amenities) de forma rastreada
        // Em vez de Clear(), removemos o que não está no DTO e adicionamos o novo
        var currentAmenityIds = property.Amenities.Select(a => a.AmenityId).ToList();
        var newAmenityIds = normalizedAmenityIds;

        // Remover as que já não existem
        foreach (var existing in property.Amenities.Where(a => !newAmenityIds.Contains(a.AmenityId)).ToList())
        {
            property.Amenities.Remove(existing);
        }

        // Adicionar as novas
        foreach (var aid in newAmenityIds.Where(id => !currentAmenityIds.Contains(id)))
        {
            property.Amenities.Add(new PropertyAmenity { PropertyId = propertyId, AmenityId = aid });
        }

        // 4. Atualizar Periodicidades
        var currentPeriods = property.AcceptedPeriodicities.Select(p => p.DurationMonths).ToList();
        var newPeriods = acceptedPeriodicities ?? new List<int>();

        foreach (var existing in property.AcceptedPeriodicities.Where(p => !newPeriods.Contains(p.DurationMonths)).ToList())
        {
            property.AcceptedPeriodicities.Remove(existing);
        }

        foreach (var duration in newPeriods.Where(d => !currentPeriods.Contains(d)))
        {
            property.AcceptedPeriodicities.Add(new PropertyPeriodicity
            {
                PropertyId = propertyId,
                DurationMonths = duration
            });
        }

        // 5. Gestão de Imagens
        var imagesToRemove = property.Images.Where(img => !retainedImageIds.Contains(img.Id)).ToList();
        var urlsToDeleteFromCloud = new List<string>();

        foreach (var img in imagesToRemove)
        {
            urlsToDeleteFromCloud.Add(img.Url);
            property.Images.Remove(img);
        }

        // Resetar isMain das retidas
        foreach (var img in property.Images)
        {
            img.IsMain = false;
        }

        // Se a principal for uma das antigas
        if (mainRetainedImageId.HasValue && mainRetainedImageId.Value != Guid.Empty)
        {
            var mainImg = property.Images.FirstOrDefault(i => i.Id == mainRetainedImageId.Value);
            if (mainImg != null) mainImg.IsMain = true;
        }
        else if (mainImageIndex < 0 && property.Images.Any())
        {
            property.Images.First().IsMain = true;
        }

        // 6. Preparar novas imagens para processamento em background
        var tempFolder = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "temp-uploads", property.Id.ToString());
        if (!Directory.Exists(tempFolder)) Directory.CreateDirectory(tempFolder);
        
        var savedFilePaths = new List<string>();
        foreach (var img in newImages)
        {
            if (img.Content.Length > 0)
            {
                var tempPath = Path.Combine(tempFolder, Guid.NewGuid() + Path.GetExtension(img.FileName));
                using (var stream = new FileStream(tempPath, FileMode.Create))
                {
                    await img.Content.CopyToAsync(stream);
                }
                savedFilePaths.Add(tempPath);
            }
        }

        bool requiresBackgroundProcessing = urlsToDeleteFromCloud.Any() || savedFilePaths.Any();
        if (requiresBackgroundProcessing)
        {
            property.IsUnderMaintenance = true;
        }

        // 7. Guardar Alterações
        try 
        {
            await _uow.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // Se chegamos aqui, o objeto foi modificado ou o ID é inválido para o EF
            throw new Exception("Erro de concorrência: Os dados do imóvel foram alterados por outro utilizador ou o registo já não existe.");
        }

        // 8. Enviar para Background Job se necessário
        if (requiresBackgroundProcessing)
        {
            _backgroundJobs.Enqueue<Jobs.IPropertyUploadJob>(job =>
                job.ProcessEditAsync(propertyId, landlordId, savedFilePaths, imageCategories.ToList(), urlsToDeleteFromCloud, mainImageIndex)
            );
        }

        return moderationWarning;
    }

    public async Task<PagedResult<PropertySearchDto>> SearchPropertiesAsync(PropertySearchQuery query, Guid? currentUserId = null)
    {
        var applicationStatesByPropertyId = new Dictionary<Guid, PropertyApplicationState>();
        IReadOnlyCollection<Guid>? excludedPropertyIds = null;

        if (currentUserId.HasValue && currentUserId.Value != Guid.Empty)
        {
            applicationStatesByPropertyId = await GetPropertyApplicationStatesAsync(currentUserId.Value);
            if (query.HideAppliedProperties == true)
                excludedPropertyIds = applicationStatesByPropertyId.Keys.ToList();
        }

        var (items, totalCount) = await _uow.Properties.SearchAsync(query, excludedPropertyIds);

        return new PagedResult<PropertySearchDto>
        {
            Items = items.Select(p =>
            {
                applicationStatesByPropertyId.TryGetValue(p.Id, out var state);
                return p.ToSearchDto(
                    state is not null,
                    state?.HasActiveApplication ?? false,
                    state?.ApplicationId,
                    state?.Status);
            }),
            TotalCount = totalCount,
            Page = query.EffectivePage,
            PageSize = query.EffectivePageSize
        };
    }

    public async Task<IEnumerable<PropertySummaryDto>> GetPropertiesByTenantAsync(Guid tenantId)
    {
        var properties = await _uow.Properties.GetByTenantIdWithImagesAsync(tenantId);
        return properties.ToSummaryDtoList();
    }

    public async Task<IEnumerable<Amenity>> GetAllAmenitiesAsync()
    {
        return await _uow.Properties.GetAllAmenitiesAsync();
    }

    private void RecordDeclaration(Property property, CreatePropertyDto dto)
    {
        if (!dto.IsPublic) return;
        if (property.IsBlocked)
            throw new InvalidOperationException("Este imóvel está bloqueado. Contacta o apoio da WeKaza.");
        if (dto.AcceptedDeclarationVersion != RentalDeclaration.Version)
            throw new ArgumentException("Lê e confirma a declaração do senhorio antes de publicar.");

        var record = DeclarationEvidence.Capture(property, dto.DeclarationIp);
        _context.RentDeclarations.Add(record);
        property.RentDeclarationId = record.Id;
    }

    private static string? ApplyListingModeration(Property property)
    {
        if (ListingTextModerationFilter.TryFlag(property.Title, property.Description, property.FurnishedDescription, out var reason))
        {
            property.IsPublic = false;
            property.ModerationStatus = "flagged";
            property.ModerationReason = reason;
            return reason;
        }

        if (property.IsPublic && property.ModerationStatus == "flagged" && property.RentDeclarationId.HasValue)
        {
            // Text is clean again: release the flag so the landlord can publish.
            property.ModerationStatus = "pending";
            property.ModerationReason = null;
        }

        return null;
    }

    /// <summary>
    /// Cross-checks the Caderneta Predial titular (name + NIF) against the landlord's verified
    /// identity. Mismatch or unverified never blocks publication (P0 gate is separate); it
    /// records status + warning for the landlord and backoffice review.
    /// </summary>
    /// <remarks>
    /// Re-evaluating auto-verified (NIF/name-match) properties on every update is intentional:
    /// automatic verification reflects the landlord's current identity state, whereas an explicit
    /// admin verification (<see cref="Property.OwnershipVerifiedByAdminId"/>) is authoritative
    /// and preserved unless Caderneta fields change.
    /// </remarks>
    private async Task ApplyOwnershipVerificationAsync(Property property, Guid landlordId, bool cadernetaChanged)
    {
        if (!cadernetaChanged
            && property.OwnershipVerificationStatus == OwnershipVerificationStatus.Verified
            && property.OwnershipVerifiedByAdminId.HasValue)
        {
            return;
        }

        var extractedNif = NifValidator.Normalize(property.CadernetaOwnerNif);
        var extractedName = string.IsNullOrWhiteSpace(property.CadernetaOwnerName)
            ? null
            : property.CadernetaOwnerName.Trim();

        property.OwnershipVerifiedByAdminId = null;

        if (extractedNif == null && extractedName == null)
        {
            property.OwnershipVerificationStatus = OwnershipVerificationStatus.Unverified;
            property.OwnershipVerifiedAt = null;
            property.OwnershipVerificationWarning = "Titularidade não verificada: dados do titular da Caderneta Predial não foram fornecidos.";
            return;
        }

        var landlord = await _userService.GetProfileAsync(landlordId);
        if (landlord == null || !landlord.IsIdentityVerified)
        {
            var unverifiedLandlordNif = NifValidator.Normalize(landlord?.Nif);
            if (extractedNif != null && unverifiedLandlordNif != null && !string.Equals(extractedNif, unverifiedLandlordNif, StringComparison.Ordinal))
            {
                property.OwnershipVerificationStatus = OwnershipVerificationStatus.Mismatch;
                property.OwnershipVerifiedAt = null;
                property.OwnershipVerificationWarning = "O NIF do titular na Caderneta Predial não coincide com o NIF do senhorio.";
                return;
            }

            property.OwnershipVerificationStatus = OwnershipVerificationStatus.Unverified;
            property.OwnershipVerifiedAt = null;
            property.OwnershipVerificationWarning = "Titularidade não verificada: a identidade do senhorio ainda não está verificada.";
            return;
        }

        var verifiedNif = NifValidator.Normalize(landlord.Nif);
        var verifiedName = string.IsNullOrWhiteSpace(landlord.Name) ? null : landlord.Name.Trim();

        if (extractedNif != null)
        {
            if (verifiedNif == null)
            {
                property.OwnershipVerificationStatus = OwnershipVerificationStatus.Unverified;
                property.OwnershipVerifiedAt = null;
                property.OwnershipVerificationWarning = "Titularidade não verificada: o perfil verificado do senhorio não tem NIF associado.";
                return;
            }

            if (!string.Equals(extractedNif, verifiedNif, StringComparison.Ordinal))
            {
                property.OwnershipVerificationStatus = OwnershipVerificationStatus.Mismatch;
                property.OwnershipVerifiedAt = null;
                property.OwnershipVerificationWarning = "O NIF do titular na Caderneta Predial não coincide com o NIF verificado do senhorio.";
                return;
            }

            if (extractedName != null && verifiedName != null && !NameMatcher.IsLikelySame(extractedName, verifiedName))
            {
                property.OwnershipVerificationStatus = OwnershipVerificationStatus.Mismatch;
                property.OwnershipVerifiedAt = null;
                property.OwnershipVerificationWarning = "O nome do titular na Caderneta Predial não coincide com o nome verificado do senhorio.";
                return;
            }

            property.OwnershipVerificationStatus = OwnershipVerificationStatus.Verified;
            property.OwnershipVerifiedAt = DateTime.UtcNow;
            property.OwnershipVerificationWarning = null;
            return;
        }

        if (verifiedName != null && NameMatcher.IsLikelySame(extractedName, verifiedName))
        {
            property.OwnershipVerificationStatus = OwnershipVerificationStatus.Verified;
            property.OwnershipVerifiedAt = DateTime.UtcNow;
            property.OwnershipVerificationWarning = null;
            return;
        }

        property.OwnershipVerificationStatus = OwnershipVerificationStatus.Mismatch;
        property.OwnershipVerifiedAt = null;
        property.OwnershipVerificationWarning = "O nome do titular na Caderneta Predial não coincide com o nome verificado do senhorio.";
    }

    private static void ValidateFinancialTerms(CreatePropertyDto dto)
    {
        if (dto.IsPublic && (dto.Price <= 0 || decimal.Round(dto.Price, 2) != dto.Price))
            throw new InvalidOperationException("Indica uma renda positiva com até duas casas decimais.");
        if (dto.AdvanceRentMonths < 0 || dto.AdvanceRentMonths > 2)
            throw new InvalidOperationException("As rendas antecipadas só podem ir de 0 a 2 meses.");

        if (!dto.Deposit.HasValue)
            return;

        if (dto.Deposit.Value < 0)
            throw new InvalidOperationException("A caução não pode ser negativa.");

        if (dto.Price <= 0)
            throw new InvalidOperationException("Define primeiro uma renda mensal válida para calcular o limite legal da caução.");

        var maxDeposit = dto.Price * 2;
        if (dto.Deposit.Value > maxDeposit)
            throw new InvalidOperationException($"A caução não pode ultrapassar {maxDeposit:0.##}€, o equivalente a 2 meses de renda.");
    }

    private static void ValidateLeaseTerms(CreatePropertyDto dto, IList<int>? acceptedPeriodicities)
    {
        if (string.IsNullOrWhiteSpace(dto.LeaseRegime))
            throw new InvalidOperationException("Seleciona se o imovel e habitacao permanente ou habitacao nao permanente.");

        if (!Enum.TryParse<LeaseRegime>(dto.LeaseRegime, out var regime))
            throw new InvalidOperationException("O regime de arrendamento indicado e invalido.");

        if (acceptedPeriodicities == null || acceptedPeriodicities.Count == 0)
            throw new InvalidOperationException("Seleciona pelo menos uma periodicidade de arrendamento.");

        var nonPositivePeriods = acceptedPeriodicities.Where(p => p <= 0).Distinct().ToList();
        if (nonPositivePeriods.Count > 0)
            throw new InvalidOperationException("As periodicidades de arrendamento tem de ser superiores a 0 meses.");

        if (dto.IsPublic && acceptedPeriodicities.Any(months => months <= dto.AdvanceRentMonths))
            throw new InvalidOperationException("A primeira renda e as rendas antecipadas não podem ultrapassar a duração mais curta anunciada.");

        // Lei do Arrendamento (Art. 1095.º/2 CC): Habitacao Permanente requer duracao minima de 12 meses (1 ano).
        if (regime == LeaseRegime.PermanentHousing)
        {
            var invalidPeriods = acceptedPeriodicities.Where(p => p < 12).ToList();
            if (invalidPeriods.Count > 0)
                throw new InvalidOperationException(
                    "Nos termos da Lei do Arrendamento (Art. 1095.º do Código Civil), contratos de Habitação Permanente têm uma duração mínima obrigatória de 1 ano (12 meses). " +
                    $"As seguintes durações são inválidas: {string.Join(", ", invalidPeriods.Select(p => $"{p} meses"))}.");
        }
    }

    private async Task<Dictionary<Guid, PropertyApplicationState>> GetPropertyApplicationStatesAsync(Guid userId)
    {
        var applications = await _context.Applications
            .AsNoTracking()
            .Where(application => !application.History.Any(h => h.Action == "PropertyReturned"))
            .Where(application => application.TenantId == userId || application.CoTenantUserId == userId)
            .Select(application => new
            {
                application.Id,
                application.PropertyId,
                application.Status,
                application.CreatedAt
            })
            .OrderByDescending(application => application.CreatedAt)
            .ToListAsync();

        return applications
            .GroupBy(application => application.PropertyId)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var activeApplication = group.FirstOrDefault(application => IsActiveApplicationStatus(application.Status));
                    var selectedApplication = activeApplication ?? group.First();

                    return new PropertyApplicationState(
                        selectedApplication.Id,
                        selectedApplication.Status.ToString(),
                        group.Any(application => IsActiveApplicationStatus(application.Status)));
                });
    }

    private static bool IsActiveApplicationStatus(ApplicationStatus status)
        => status != ApplicationStatus.Rejected && status != ApplicationStatus.LeaseActive;

    private sealed record PropertyApplicationState(Guid ApplicationId, string Status, bool HasActiveApplication);
}