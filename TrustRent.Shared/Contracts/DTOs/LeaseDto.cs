using TrustRent.Shared.Models;

namespace TrustRent.Shared.Contracts.DTOs;

public record ManagementConfirmationDto(string Role, DateTime AcceptedAt, string? AcceptedDocumentHash);

public class LeaseDto
{
    public List<ManagementConfirmationDto> ManagementConfirmations { get; set; } = new();
    public string? AgreementText { get; set; }
    public string? AgreementHash { get; set; }
    public Guid Id { get; set; }
    public Guid PropertyId { get; set; }
    public Guid TenantId { get; set; }
    public Guid LandlordId { get; set; }
    public Guid ApplicationId { get; set; }
    public Guid? CoTenantId { get; set; }
    public Guid? GuarantorUserId { get; set; }
    public decimal? GuaranteeLimit { get; set; }
    public DateOnly? GuaranteeThrough { get; set; }
    public Guid? GuarantorRecordId { get; set; }
    public int RequiredSignaturesCount { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public int DurationMonths { get; set; }
    public bool IsOpenEnded { get; set; }
    public string DurationType { get; set; } = "FixedTerm"; // "FixedTerm" | "OpenEnded"
    public string? TemporaryPurpose { get; set; }
    public bool AllowsRenewal { get; set; }
    public DateTime? RenewalDate { get; set; }
    public decimal MonthlyRent { get; set; }
    public decimal? Deposit { get; set; }
    public string? AdvanceAllocation { get; set; }
    public int AdvanceRentMonths { get; set; }
    public LeaseRegime? LeaseRegime { get; set; }
    public string ContractType { get; set; } = string.Empty;
    public string CondominiumFeesPaidBy { get; set; } = string.Empty;
    public string WaterPaidBy { get; set; } = string.Empty;
    public string ElectricityPaidBy { get; set; } = string.Empty;
    public string GasPaidBy { get; set; } = string.Empty;
    public string? ContractFilePath { get; set; }
    public DateTime? ContractGeneratedAt { get; set; }
    public DateTime? ContractSignedAt { get; set; }
    public bool LandlordSigned { get; set; }
    public DateTime? LandlordSignedAt { get; set; }
    public string? LandlordSignatureCertSubject { get; set; }
    public bool LandlordSignatureVerified { get; set; }
    public bool TenantSigned { get; set; }
    public DateTime? TenantSignedAt { get; set; }
    public string? TenantSignatureCertSubject { get; set; }
    public bool TenantSignatureVerified { get; set; }
    public DateTime? TaxDeclaredAt { get; set; }
    public bool TaxDocumentSimulated { get; set; }
    public bool TaxDocumentSubmitted { get; set; }
    public DateTime? TaxRegistrationDate { get; set; }
    public DateTime TaxRegistrationDeadline { get; set; }
    public decimal ImpostoDoSeloAmount { get; set; }
    public string? FiscalWarning { get; set; }
    public bool EmbeddedStarted { get; set; }
    public string? SignatureProvider { get; set; }  // "Documenso" or a historical value
    public string Status { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public List<LeaseHistoryDto> History { get; set; } = new();
}

public class LeaseHistoryDto
{
    public Guid Id { get; set; }
    public Guid ActorId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string? Message { get; set; }
    public string? EventData { get; set; }
    public DateTime CreatedAt { get; set; }
}
