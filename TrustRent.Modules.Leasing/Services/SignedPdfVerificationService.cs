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

    // libpdf appends one unsigned document security store (DSS) update after the RFC 3161
    // revision. Never trust that store for keys. Only the catalog's DSS reference may change.
    private static bool IsValidationOnlyRevision(byte[] file, long signedLength, PdfDocument stamped, PdfDocument final)
    {
        if (!file.AsSpan().EndsWith("%%EOF\n"u8)) return false;
        var revisions = new PdfRevisionsReader(final.GetReader()).GetAllRevisions();
        if (revisions.Count < 2 || revisions[^2].GetEofOffset() != signedLength ||
            revisions[^1].GetEofOffset() != file.Length) return false;
        var root = final.GetCatalog().GetPdfObject();
        var original = stamped.GetCatalog().GetPdfObject();
        var dss = new PdfName("DSS");
        var store = root.GetAsDictionary(dss);
        if (store == null || !dss.Equals(store.GetAsName(PdfName.Type)) ||
            store.KeySet().Any(k => k.GetValue() is not ("Type" or "Certs" or "VRI" or "OCSPs" or "CRLs")) ||
            root.Size() != original.Size() || !original.ContainsKey(dss) ||
            original.GetIndirectReference().GetObjNumber() != root.GetIndirectReference().GetObjNumber()) return false;
        foreach (var key in original.KeySet())
        {
            if (key.Equals(dss)) continue;
            if (root.Get(key, false)?.ToString() != original.Get(key, false)?.ToString()) return false;
        }

        // Permit only a new DSS, a new cross-reference stream and a replacement catalog.
        // Some readers also list inherited trailer references. Their offsets must be unchanged.
        var catalogNumber = root.GetIndirectReference().GetObjNumber();
        var storeNumber = store.GetIndirectReference().GetObjNumber();
        using var baseline = new PdfDocument(new PdfReader(new MemoryStream(file, 0, (int)signedLength, false)));
        var oldSize = baseline.GetNumberOfPdfObjects();
        if (storeNumber < oldSize) return false;
        foreach (var reference in revisions[^1].GetModifiedObjects())
        {
            int number = reference.GetObjNumber();
            if (number == 0 || number == storeNumber || number == catalogNumber) continue;
            var obj = final.GetPdfObject(number);
            if (obj == null) return false;
            if (number < oldSize)
            {
                var old = baseline.GetPdfObject(number)?.GetIndirectReference();
                if (old == null || old.GetOffset() != obj.GetIndirectReference().GetOffset() ||
                    old.GetObjStreamNumber() != obj.GetIndirectReference().GetObjStreamNumber()) return false;
            }
            else if (obj is not PdfStream stream || !PdfName.XRef.Equals(stream.GetAsName(PdfName.Type))) return false;
        }
        return true;
    }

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
            var finalDictionary = util.GetSignatureDictionary(names[^1]);
            var archive = finalDictionary.GetAsName(PdfName.SubFilter)?.GetValue() == "ETSI.RFC3161";
            if (!archive && !util.SignatureCoversWholeDocument(names[^1]))
                return Reject("O ficheiro contém alterações após a última assinatura.");
            var pin = configuration?["ElectronicSignature:Documenso:TimestampSignerSha256"]?.Trim();
            DateTime? archiveTime = null;
            if (archive)
            {
                if (seal == null || names.Count != 2 || string.IsNullOrWhiteSpace(pin))
                    return Reject("Selo temporal de arquivo não configurado.");
                // Documenso can append validation material (DSS) after the archive timestamp.
                // Require whole-revision coverage and validate every later change independently.
                using var archived = util.ExtractRevision(names[^1]);
                using var archiveBytes = new MemoryStream();
                archived.CopyTo(archiveBytes);
                using var stamped = new PdfDocument(new PdfReader(new MemoryStream(archiveBytes.ToArray())), new PdfWriter(Stream.Null));
                if (!new SignatureUtil(stamped).SignatureCoversWholeDocument(names[^1]))
                    return Reject("O selo temporal não abrange a revisão de arquivo.");
                if (archiveBytes.Length != bytes.Length &&
                    !IsValidationOnlyRevision(bytes, archiveBytes.Length, stamped, doc))
                    return Reject("Dados adicionais após o selo temporal.");
                archiveTime = SignatureTimestamp.ValidateArchive(archiveBytes.ToArray(), finalDictionary, pin);
                using var prefix = util.ExtractRevision(names[0]);
                using var prior = new PdfDocument(new PdfReader(prefix), new PdfWriter(Stream.Null));
                if (!new SignatureUtil(prior).SignatureCoversWholeDocument(names[0]) ||
                    prior.GetNumberOfPages() != doc.GetNumberOfPages())
                    return Reject("Revisão do documento inválida.");
                for (int i = 1; i <= doc.GetNumberOfPages(); i++)
                {
                    var before = prior.GetPage(i);
                    var after = doc.GetPage(i);
                    if (!before.GetContentBytes().AsSpan().SequenceEqual(after.GetContentBytes()) ||
                        before.GetRotation() != after.GetRotation() || !before.GetCropBox().EqualsWithEpsilon(after.GetCropBox()) ||
                        !before.GetMediaBox().EqualsWithEpsilon(after.GetMediaBox()) ||
                        iText.Kernel.Pdf.Canvas.Parser.PdfTextExtractor.GetTextFromPage(before) !=
                        iText.Kernel.Pdf.Canvas.Parser.PdfTextExtractor.GetTextFromPage(after))
                        return Reject("Conteúdo alterado após a assinatura.");
                }
            }
            var sealName = archive ? names[^2] : names[^1];
            foreach (var name in names)
            {
                // ExtractRevision includes this signature. It is not the previous unsigned PDF.
                using var revision = util.ExtractRevision(name);
                revisions.Add(Convert.ToBase64String(SHA256.HashData(revision)));
                // An archival timestamp is a second revision, never the organisation's signing certificate.
                if (archive && name == names[^1]) continue;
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
                    var trusted = name == sealName && !string.IsNullOrWhiteSpace(seal)
                        ? valid && StringComparer.OrdinalIgnoreCase.Equals(fingerprint, seal.Trim())
                        : trustedChain;
                    DateTime? timestamp = null;
                    string? tsa = null;
                    if (name == sealName && seal != null)
                    {
                        if (!string.IsNullOrWhiteSpace(pin))
                        {
                            timestamp = SignatureTimestamp.Validate(util.GetSignatureDictionary(name)
                                .GetAsString(PdfName.Contents).GetValueBytes(), pin.Trim());
                            if (archiveTime < timestamp)
                                return Reject("Ordem inválida dos selos temporais.");
                            tsa = pin.Trim().ToUpperInvariant();
                        }
                    }
                    infos.Add(new PdfSignatureInfo(certificate.GetNameInfo(X509NameType.SimpleName, false),
                        certificate.Subject, data.GetSignDate(), intact, trustedChain, fingerprint, timestamp, tsa, archiveTime));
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
