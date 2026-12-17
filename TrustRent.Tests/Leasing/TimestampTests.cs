using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using iText.Signatures;
using iText.Commons.Bouncycastle.Crypto;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Org.BouncyCastle.Tsp;
using TrustRent.Modules.Leasing.Services;

namespace TrustRent.Tests.Leasing;

public class TimestampTests
{
    private sealed class LocalTsa(bool wrong) : ITSAClient
    {
        private TimeStampTokenGenerator? _generator;
        public string Pin { get; private set; } = "";
        public int GetTokenSizeEstimate() => 4096;
        public IDigest GetMessageDigest() => new iText.Bouncycastle.Crypto.DigestBC(new Org.BouncyCastle.Crypto.Digests.Sha256Digest());
        private TimeStampTokenGenerator CreateGenerator()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=Test TSA", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.8") }, true));
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            Pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            var cert = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(certificate.RawData);
            var generator = new TimeStampTokenGenerator(Org.BouncyCastle.Security.PrivateKeyFactory.CreateKey(
                rsa.ExportPkcs8PrivateKey()), cert, TspAlgorithms.Sha256, "1.2.3.4");
            generator.SetCertificates(Org.BouncyCastle.Utilities.Collections.CollectionUtilities.CreateStore(new[] { cert }));
            return generator;
        }

        public byte[] GetTimeStampToken(byte[] imprint)
        {
            var generator = _generator ??= CreateGenerator();
            var query = new TimeStampRequestGenerator();
            query.SetCertReq(true);
            return generator.Generate(query.Generate(TspAlgorithms.Sha256, wrong ? new byte[32] : imprint),
                Org.BouncyCastle.Math.BigInteger.One, DateTime.UtcNow).GetEncoded();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ArchiveRequiresBothIndependentChecksAndKeepsTheServiceSeal(bool sameAuthority)
    {
        var tsa = new LocalTsa(false);
        var seal = SigningEvidenceTests.Seal(SigningEvidenceTests.Contract(), tsa: tsa);
        using var output = new MemoryStream();
        var signer = new PdfSigner(new iText.Kernel.Pdf.PdfReader(new MemoryStream(seal.Bytes)), output,
            new iText.Kernel.Pdf.StampingProperties().UseAppendMode());
        signer.Timestamp(sameAuthority ? tsa : new LocalTsa(false), "Archive");
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["ElectronicSignature:Documenso:TimestampSignerSha256"] = tsa.Pin;
        var verifier = new SignedPdfVerificationService(NullLogger<SignedPdfVerificationService>.Instance, config);
        var bytes = output.ToArray();
        var result = await verifier.VerifySealAsync(bytes, seal.Fingerprint);
        Assert.Equal(sameAuthority, result.IsValid);
        if (!sameAuthority) return;
        Assert.Equal(seal.Fingerprint, Assert.Single(result.Signatures).Fingerprint);
        Assert.NotNull(result.Signatures[0].VerifiedArchiveTimestampUtc);
        Assert.False((await verifier.VerifySealAsync(bytes, tsa.Pin)).IsValid);
        Assert.False((await verifier.VerifySealAsync(bytes.Concat("% change"u8.ToArray()).ToArray(), seal.Fingerprint)).IsValid);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RequiredTimestampChecksSignatureImprintAndIndependentSigner(bool wrong)
    {
        var tsa = new LocalTsa(wrong);
        var source = SigningEvidenceTests.Contract();
        var seal = SigningEvidenceTests.Seal(source, tsa: tsa);
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        const string key = "ElectronicSignature:Documenso:TimestampSignerSha256";
        config[key] = tsa.Pin;
        var verifier = new SignedPdfVerificationService(NullLogger<SignedPdfVerificationService>.Instance, config);
        var result = await verifier.VerifySealAsync(seal.Bytes, seal.Fingerprint);
        Assert.Equal(!wrong, result.IsValid);
        if (!wrong) Assert.NotNull(result.Signatures.Single().VerifiedTimestampUtc);
        var missing = SigningEvidenceTests.Seal(source);
        Assert.False((await verifier.VerifySealAsync(missing.Bytes, missing.Fingerprint)).IsValid);
        config[key] = new string('A', 64);
        Assert.False((await verifier.VerifySealAsync(seal.Bytes, seal.Fingerprint)).IsValid);
    }
}
