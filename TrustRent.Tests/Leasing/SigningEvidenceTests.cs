using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using iText.Bouncycastle.Crypto;
using iText.Bouncycastle.X509;
using iText.Kernel.Pdf;
using iText.Signatures;
using Microsoft.Extensions.Logging.Abstractions;
using TrustRent.Modules.Leasing.Services;

namespace TrustRent.Tests.Leasing;

public class SigningEvidenceTests
{
    internal static byte[] Contract(string terms = "Monthly rent EUR 900")
    {
        using var buffer = new MemoryStream();
        using (var doc = new iText.Layout.Document(new PdfDocument(new PdfWriter(buffer))))
            doc.Add(new iText.Layout.Element.Paragraph(terms));
        return buffer.ToArray();
    }

    internal static (byte[] Bytes, string Fingerprint) Seal(byte[] source, bool expired = false, ITSAClient? tsa = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test Seal", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(expired ? -1 : 1));
        var bcKey = Org.BouncyCastle.Security.PrivateKeyFactory.CreateKey(key.ExportPkcs8PrivateKey());
        var bcCert = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(cert.RawData);
        using var output = new MemoryStream();
        var signer = new PdfSigner(new PdfReader(new MemoryStream(source)), output, new StampingProperties().UseAppendMode());
        signer.SignDetached(new PrivateKeySignature(new PrivateKeyBC(bcKey), "SHA256"),
            new[] { new X509CertificateBC(bcCert) }, null, null, tsa, 0, PdfSigner.CryptoStandard.CADES);
        return (output.ToArray(), cert.GetCertHashString(HashAlgorithmName.SHA256));
    }

    [Fact]
    public async Task OnlyConfiguredIntactCurrentSealCoversFinalRevision()
    {
        var verifier = new SignedPdfVerificationService(NullLogger<SignedPdfVerificationService>.Instance);
        var source = Contract();
        var (bytes, fingerprint) = Seal(source);
        var result = await verifier.VerifySealAsync(bytes, fingerprint);
        Assert.True(result.IsValid, result.ErrorMessage);
        Assert.False(result.Signatures.Single().IsCertChainValid);
        Assert.Equal(Convert.ToBase64String(SHA256.HashData(bytes)), result.SignedRevisionHashes.Single());
        Assert.False((await verifier.VerifySignaturesAsync(bytes, 1)).IsValid);
        Assert.False((await verifier.VerifySealAsync(bytes, "another-seal")).IsValid);
        var expired = Seal(source, expired: true);
        Assert.False((await verifier.VerifySealAsync(expired.Bytes, expired.Fingerprint)).IsValid);
        Assert.False((await verifier.VerifySealAsync(bytes.Concat("% change"u8.ToArray()).ToArray(), fingerprint)).IsValid);
        bytes[7] ^= 1;
        Assert.False((await verifier.VerifySealAsync(bytes, fingerprint)).IsValid);
    }
}
