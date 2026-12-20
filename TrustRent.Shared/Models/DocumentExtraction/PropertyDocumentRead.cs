namespace TrustRent.Shared.Models.DocumentExtraction;

public sealed class PropertyDocumentRead : GeminiDocumentResponse
{
    public string? DocumentType { get; set; }
    public string? MatrixArticle { get; set; }
    public string? PropertyFraction { get; set; }
    public string? ParishConcelho { get; set; }
    public List<RegisteredHolder>? Holders { get; set; }
    public string? EnergyClass { get; set; }
    public string? EnergyCertNumber { get; set; }
    public string? EnergyExpiry { get; set; }
    public string? PermanentCertNumber { get; set; }
    public string? PermanentCertOffice { get; set; }
    public string? LicenseNumber { get; set; }
    public string? LicenseDate { get; set; }
    public string? LicenseIssuer { get; set; }
    public string? Street { get; set; }
    public string? PostalCode { get; set; }
    public string? DoorNumber { get; set; }
    public decimal? Area { get; set; }
    public string? Typology { get; set; }
    public bool? AuthorityToLease { get; set; }
    public bool? AuthorityToCollect { get; set; }
}
