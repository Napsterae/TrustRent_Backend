using NpgsqlTypes;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Catalog.Models;

public record PublicPrice(DateTime ChangedAt, decimal Price);

public class Property
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PriceHistoryJson { get; set; }

    public IReadOnlyList<PublicPrice> PublicPrices() =>
        CanShowPublicDetail() && PublishedInCycleAt.HasValue && PriceHistoryJson != null
            ? System.Text.Json.JsonSerializer.Deserialize<PublicPrice[]>(PriceHistoryJson)!
                .Where(x => x.ChangedAt >= PublishedInCycleAt && (!ListingCycleStartedAt.HasValue || x.ChangedAt >= ListingCycleStartedAt)).ToList()
            : [];
    public DateTime? ListingCycleStartedAt { get; set; }
    public DateTime? PublishedInCycleAt { get; set; }

    public bool CanShowPublicDetail() =>
        IsPublic && ModerationStatus is not ("flagged" or "rejected") && (AdditionalOwners <= 0 || AuthorityComplete)
        && RentDeclarationId.HasValue && !IsBlocked && !IsUnderMaintenance && TenantId == null
        && TemporaryHousing.Supports(LeaseRegime, NonPermanentReason)
        && !string.IsNullOrWhiteSpace(EnergyClass) && !string.IsNullOrWhiteSpace(EnergyCertificateNumber)
        && EnergyCertificateExpiryDate >= DateTime.UtcNow.Date;

    public Guid Id { get; set; }
    public Guid LandlordId { get; set; } // Relacionamento (simulado) com o dono do imóvel
    public Guid? TenantId { get; set; }   // Relacionamento (simulado) com o inquilino atual

    // Informações Básicas
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    // Full-text search vector (computed by PostgreSQL, null on InMemory/test providers)
    public NpgsqlTsVector? SearchVector { get; set; }
    public decimal Price { get; set; }
    public string PropertyType { get; set; } = string.Empty;
    public string Typology { get; set; } = string.Empty;

    // Características
    public decimal Area { get; set; }
    public int Rooms { get; set; }
    public int Bathrooms { get; set; }
    public string Floor { get; set; } = string.Empty;

    // Comodidades (Toggles)
    public bool HasElevator { get; set; }
    public bool HasAirConditioning { get; set; }
    public bool HasGarage { get; set; }
    public bool AllowsPets { get; set; }
    public bool IsFurnished { get; set; }
    public string? FurnishedDescription { get; set; }

    // Localização
    public string District { get; set; } = string.Empty;
    public string Municipality { get; set; } = string.Empty;
    public string Parish { get; set; } = string.Empty;
    public string DoorNumber { get; set; } = string.Empty;
    public string Street { get; set; } = string.Empty;
    public string PostalCode { get; set; } = string.Empty;
    public double Latitude { get; set; }
    public double Longitude { get; set; }

    // Status da Plataforma
    public Guid? RentDeclarationId { get; set; }
    public bool IsPublic { get; set; } = false;
    public bool IsUnderMaintenance { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }

    // Backoffice / moderação
    public string ModerationStatus { get; set; } = "pending"; // pending|approved|rejected
    public string? ModerationReason { get; set; }
    public Guid? ModerationVersion { get; set; }
    public DateTime? ReviewRequestedAt { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ReviewNote { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RejectionNotice { get; set; }
    public DateTime? ModeratedAt { get; set; }
    public Guid? ModeratedByAdminId { get; set; }
    public bool IsBlocked { get; set; } = false;
    public DateTime? BlockedAt { get; set; }
    public Guid? BlockedByAdminId { get; set; }
    public string? BlockReason { get; set; }
    public bool IsFeatured { get; set; } = false;

    // Relacionamentos (As listas de imagens)
    public List<PropertyImage> Images { get; set; } = new();

    // Relacionamentos (Comodidades / Benefícios)
    public ICollection<PropertyAmenity> Amenities { get; set; } = new List<PropertyAmenity>();


    // Caderneta
    public string? MatrixArticle { get; set; }
    public string? PropertyFraction { get; set; }
    public string? OwnershipReadSource { get; set; }
    public int? OwnershipReadConfidence { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ExpectedHolderIndexes { get; set; }
    public int AdditionalOwners { get; set; }
    public Guid AuthorityRevision { get; set; }
    public Guid AuthorityConcurrency { get; set; }
    public bool AuthorityComplete { get; set; }
    public int? ExtractedHolderCount { get; set; }
    public DateTime? OwnershipReadAt { get; set; }
    public string? CadernetaOwnerName { get; set; }
    public string? CadernetaOwnerNif { get; set; }

    // Verificação de titularidade (Caderneta Predial vs identidade verificada do senhorio ou revisão admin)
    public OwnershipVerificationStatus OwnershipVerificationStatus { get; set; } = OwnershipVerificationStatus.Unverified;
    public DateTime? OwnershipVerifiedAt { get; set; }
    public Guid? OwnershipVerifiedByAdminId { get; set; }
    public string? OwnershipVerificationWarning { get; set; }

    // Certificado Energético
    public string? EnergyClass { get; set; }
    public string? EnergyCertificateNumber { get; set; }
    public DateTime? EnergyCertificateExpiryDate { get; set; }

    // Registo AT
    public string? AtRegistrationNumber { get; set; }

    // Caderneta - Freguesia/Concelho
    public string? ParishConcelho { get; set; }

    // Certidão Permanente
    public string? PermanentCertNumber { get; set; }
    public string? PermanentCertOffice { get; set; }

    // Licença de Utilização
    public string? UsageLicenseNumber { get; set; }
    public string? UsageLicenseDate { get; set; }
    public string? UsageLicenseIssuer { get; set; }

    // Isenção de Licença de Utilização: edifícios construídos antes de 07/08/1951 (DL 160/2006 art. 5.º)
    public bool UsageLicensePre1951Exempt { get; set; } = false;
    public string? UsageLicensePre1951Proof { get; set; }

    // Caução e Despesas
    public decimal? Deposit { get; set; }
    public int AdvanceRentMonths { get; set; }
    public string CondominiumFeesPaidBy { get; set; } = "Inquilino";
    public string WaterPaidBy { get; set; } = "Inquilino";
    public string ElectricityPaidBy { get; set; } = "Inquilino";
    public string GasPaidBy { get; set; } = "Inquilino";

    // Contrato Oficial
    public bool HasOfficialContract { get; set; } = false;

    // Fiador (apenas em imóveis com contrato oficial)
    public bool AcceptsGuarantor { get; set; } = false;
    public string? GuarantorPolicyNote { get; set; }

    // Periodicidade e Regime Jurídico
    public LeaseRegime? LeaseRegime { get; set; }
    public bool AllowsRenewal { get; set; } = true;
    public string? NonPermanentReason { get; set; }
    public ICollection<PropertyPeriodicity> AcceptedPeriodicities { get; set; } = new List<PropertyPeriodicity>();
}

// Classe para guardar a Galeria de Imagens
public class PropertyImage
{
    public Guid Id { get; set; }
    public Guid PropertyId { get; set; }
    public string Url { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public bool IsMain { get; set; } // Diz se é a foto de Capa
}

