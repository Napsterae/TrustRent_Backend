namespace TrustRent.Modules.Catalog.Contracts.DTOs;

public record DocumentExtractionResultDto(
    string? MatrixArticle = null,
    string? PropertyFraction = null,
    string? ParishConcelho = null,
    string? EnergyClass = null,
    string? EnergyCertNumber = null,
    string? AtRegistrationNumber = null,
    string? PermanentCertNumber = null,
    string? PermanentCertOffice = null,
    string? LicenseNumber = null,
    string? LicenseDate = null,
    string? LicenseIssuer = null,
    [property: System.Text.Json.Serialization.JsonIgnore] string? OwnerName = null,
    [property: System.Text.Json.Serialization.JsonIgnore] string? OwnerNif = null,
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<TrustRent.Shared.Models.DocumentExtraction.RegisteredHolder>? Holders = null,
    string? OwnershipReceipt = null,
    int? HolderCount = null,
    string? DocumentType = null
);