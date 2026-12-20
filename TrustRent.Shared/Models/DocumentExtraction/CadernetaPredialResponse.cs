namespace TrustRent.Shared.Models.DocumentExtraction;

public class CadernetaPredialResponse : GeminiDocumentResponse
{
    public List<RegisteredHolder>? Holders { get; set; }
    public string? MatrixArticle { get; set; }
    public string? PropertyFraction { get; set; }
    public string? ParishConcelho { get; set; }
    public string? OwnerName { get; set; }
    public string? OwnerNif { get; set; }
}

public sealed record RegisteredHolder(string? OwnerName, string? OwnerNif, string? Share = null, string? Right = null);
