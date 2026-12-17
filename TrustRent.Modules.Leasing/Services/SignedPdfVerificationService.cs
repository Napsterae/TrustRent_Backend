using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using iText.Kernel.Pdf;
using iText.Signatures;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Interfaces;

namespace TrustRent.Modules.Leasing.Services;

public class SignedPdfVerificationService(ILogger<SignedPdfVerificationService> logger,
    Microsoft.Extensions.Configuration.IConfiguration? configuration = null) : ISignedPdfVerificationService
{
    public Task<PdfSignatureVerificationResult> VerifySignaturesAsync(byte[] pdfBytes, int expectedMinSignatureCount)
        => Task.Run(() => Verify(pdfBytes, expectedMinSignatureCount, null));

    public Task<PdfSignatureVerificationResult> VerifySealAsync(byte[] pdfBytes, string? trustedSealSha256)
        => Task.Run(() => Verify(pdfBytes, 1, trustedSealSha256));

    private PdfSignatureVerificationResult Verify(byte[] bytes, int minimum, string? seal)
    {
        var infos = new List<PdfSignatureInfo>();
        var revisions = new List<string>();
        PdfSignatureVerificationResult Reject(string message) => new(false, infos.Count, infos, revisions, message);
        try
        {
            // Documenso uses a direct AcroForm field. iText normalizes it in memory and needs a
            // writer. All signature and revision checks still read the unmodified reader bytes.
            using var doc = new PdfDocument(new PdfReader(new MemoryStream(bytes)), new PdfWriter(Stream.Null));
            var util = new SignatureUtil(doc);
            var names = util.GetSignatureNames();
            if (names.Count < Math.Max(1, minimum))
                return Reject("Faltam assinaturas digitais no documento.");
            if (!util.SignatureCoversWholeDocument(names[^1]))
                return Reject("O ficheiro contém alterações após a última assinatura.");

            foreach (var name in names)
            {
                // ExtractRevision includes this signature. It is not the previous unsigned PDF.
                using var revision = util.ExtractRevision(name);
                revisions.Add(Convert.ToBase64String(SHA256.HashData(revision)));
                var data = util.ReadSignatureData(name);
                var intact = data.VerifySignatureIntegrityAndAuthenticity();
                using var certificate = new X509Certificate2(data.GetSigningCertificate().GetEncoded());
                var fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
                var now = DateTime.UtcNow;
                var valid = now >= certificate.NotBefore.ToUniversalTime() && now <= certificate.NotAfter.ToUniversalTime();
                var usage = certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
                valid &= usage == null || (usage.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation)) != 0;
                using var chain = new X509Chain();
                chain.ChainPolicy.DisableCertificateDownloads = true;
                chain.ChainPolicy.RevocationMode = X509RevocationMode.Offline;
                try
                {
                    foreach (var item in data.GetSignCertificateChain().Skip(1))
                        chain.ChainPolicy.ExtraStore.Add(new X509Certificate2(item.GetEncoded()));
                    var trustedChain = valid && chain.Build(certificate);
                    // A configured provider seal pins only the final certificate, never a person's identity.
                    var trusted = name == names[^1] && !string.IsNullOrWhiteSpace(seal)
                        ? valid && StringComparer.OrdinalIgnoreCase.Equals(fingerprint, seal.Trim())
                        : trustedChain;
                    DateTime? timestamp = null;
                    string? tsa = null;
                    if (name == names[^1] && seal != null)
                    {
                        var pin = configuration?["ElectronicSignature:Documenso:TimestampSignerSha256"];
                        if (!string.IsNullOrWhiteSpace(pin))
                        {
                            timestamp = SignatureTimestamp.Validate(util.GetSignatureDictionary(name)
                                .GetAsString(PdfName.Contents).GetValueBytes(), pin.Trim());
                            tsa = pin.Trim().ToUpperInvariant();
                        }
                    }
                    infos.Add(new PdfSignatureInfo(certificate.GetNameInfo(X509NameType.SimpleName, false),
                        certificate.Subject, data.GetSignDate(), intact, trustedChain, fingerprint, timestamp, tsa));
                    if (!intact || !trusted)
                        return Reject("A integridade da assinatura ou a confiança no certificado não foi confirmada.");
                }
                finally
                {
                    foreach (var item in chain.ChainPolicy.ExtraStore) item.Dispose();
                }
            }
            return new(true, infos.Count, infos, revisions);
        }
        catch (Exception ex)
        {
            logger.LogWarning("PDF validation failed ({ErrorType}).", ex.GetType().Name);
            return Reject("Não foi possível verificar o PDF assinado.");
        }
    }
}
