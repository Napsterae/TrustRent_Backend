namespace TrustRent.Shared.Models.DocumentExtraction;

public class CertidaoPermanenteResponse : GeminiDocumentResponse
{
    public List<RegisteredHolder>? Holders { get; set; }
    public string? PermanentCertNumber { get; set; }
    public string? PermanentCertOffice { get; set; }
}