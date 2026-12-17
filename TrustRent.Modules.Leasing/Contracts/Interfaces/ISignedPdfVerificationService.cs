namespace TrustRent.Modules.Leasing.Contracts.Interfaces;

public interface ISignedPdfVerificationService
{
    Task<PdfSignatureVerificationResult> VerifySealAsync(byte[] pdfBytes, string? trustedSealSha256);
    Task<PdfSignatureVerificationResult> VerifySignaturesAsync(byte[] pdfBytes, int expectedMinSignatureCount);
}

public record PdfSignatureVerificationResult(
    bool IsValid,
    int SignatureCount,
    List<PdfSignatureInfo> Signatures,
    List<string> SignedRevisionHashes,
    string? ErrorMessage = null);

public record PdfSignatureInfo(
    string SignerName,
    string CertificateSubject,
    DateTime SigningTime,
    bool IsIntact,
    bool IsCertChainValid,
    string? Fingerprint = null,
    DateTime? VerifiedTimestampUtc = null,
    string? TimestampSignerSha256 = null,
    DateTime? VerifiedArchiveTimestampUtc = null);
