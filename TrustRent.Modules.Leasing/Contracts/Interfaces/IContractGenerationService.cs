using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Contracts.Interfaces;

public interface IContractGenerationService
{
    Task<string> GenerateContractPdfAsync(Lease lease, string landlordName, string landlordNif,
        string landlordAddress, string tenantName, string tenantNif, string tenantAddress,
        ContractPropertyInfo propertyInfo);

    Task<byte[]> GetContractBytesAsync(Guid leaseId, string contractFilePath);
}

/// <summary>
/// Property info needed for contract generation, passed from Catalog via cross-module access.
/// </summary>
public class ContractPropertyInfo
{
    public IReadOnlyList<OwnerParticipant> Owners { get; init; } = [];
    public AdditionalParty? CoTenant { get; init; }
    public AdditionalParty? Guarantor { get; init; }
    public string? Street { get; set; }
    public string? DoorNumber { get; set; }
    public string? PostalCode { get; set; }
    public string? Parish { get; set; }
    public string? Municipality { get; set; }
    public string? District { get; set; }
    public string? Typology { get; set; }
    public string? MatrixArticle { get; set; }
    public string? PropertyFraction { get; set; }
    public string? UsageLicenseNumber { get; set; }
    public string? UsageLicenseDate { get; set; }
    public string? UsageLicenseIssuer { get; set; }
    public string? NonPermanentReason { get; set; }
    public bool UsageLicensePre1951Exempt { get; set; }
    public string? EnergyCertificateNumber { get; set; }
    public string? EnergyClass { get; set; }
}

public record AdditionalParty(string Name, string? Nif, string Address);

// Only explicit participants in this agreement belong here. Never infer a signer from a tax record.
public sealed record OwnerParticipant(Guid ParticipantId, string Name, string Nif, string? Address, bool ConsentOnly);
