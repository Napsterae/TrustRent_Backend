using System.Security.Cryptography;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Asn1.Pkcs;
using Org.BouncyCastle.Cms;
using Org.BouncyCastle.Tsp;

namespace TrustRent.Modules.Leasing.Services;

internal static class SignatureTimestamp
{
    // A signature timestamp hashes the CMS signature value, not the whole PDF.
    internal static DateTime Validate(byte[] contents, string pin)
    {
        using var stream = new Asn1InputStream(contents);
        var cms = new CmsSignedData(Org.BouncyCastle.Asn1.Cms.ContentInfo.GetInstance(stream.ReadObject()));
        var signer = cms.GetSignerInfos().GetSigners().Single();
        var attributes = signer.UnsignedAttributes?.GetAll(PkcsObjectIdentifiers.IdAASignatureTimeStampToken);
        if (attributes?.Count != 1) throw new CryptographicException("Missing or duplicate timestamp");
        var values = Org.BouncyCastle.Asn1.Cms.Attribute.GetInstance(attributes[0]).AttrValues;
        if (values.Count != 1) throw new CryptographicException("Ambiguous timestamp");
        var token = new TimeStampToken(Org.BouncyCastle.Asn1.Cms.ContentInfo.GetInstance(values[0]));
        return ValidateToken(token, pin, signer.GetSignature());
    }

    internal static DateTime ValidateArchive(byte[] bytes, iText.Kernel.Pdf.PdfDictionary archive, string pin)
    {
        var ranges = archive.GetAsArray(iText.Kernel.Pdf.PdfName.ByteRange).ToLongArray();
        if (ranges.Length != 4 || ranges[0] != 0 || ranges[1] <= 0 || ranges[1] >= ranges[2] ||
            ranges[2] >= bytes.Length || ranges[3] != bytes.Length - ranges[2])
            throw new CryptographicException("Invalid archive coverage");
        var contents = archive.GetAsString(iText.Kernel.Pdf.PdfName.Contents).GetValueBytes();
        var gap = bytes.AsSpan((int)ranges[1], (int)(ranges[2] - ranges[1]));
        if (gap.Length != 2 * contents.Length + 2 || gap[0] != '<' || gap[^1] != '>' ||
            !bytes.AsSpan(0, (int)ranges[1]).TrimEnd((byte)' ').EndsWith("/Contents"u8) ||
            !Convert.FromHexString(System.Text.Encoding.ASCII.GetString(gap[1..^1])).AsSpan().SequenceEqual(contents))
            throw new CryptographicException("Unexpected unsigned archive bytes");
        using var stream = new Asn1InputStream(contents);
        var token = new TimeStampToken(Org.BouncyCastle.Asn1.Cms.ContentInfo.GetInstance(stream.ReadObject()));
        var covered = new byte[ranges[1] + ranges[3]];
        Array.Copy(bytes, covered, ranges[1]);
        Array.Copy(bytes, ranges[2], covered, ranges[1], ranges[3]);
        return ValidateToken(token, pin, covered);
    }

    private static DateTime ValidateToken(TimeStampToken token, string pin, byte[] signature)
    {
        var info = token.TimeStampInfo;
        var imprint = info.MessageImprintAlgOid switch
        {
            "2.16.840.1.101.3.4.2.1" => SHA256.HashData(signature),
            "2.16.840.1.101.3.4.2.2" => SHA384.HashData(signature),
            "2.16.840.1.101.3.4.2.3" => SHA512.HashData(signature),
            _ => throw new CryptographicException("Unsupported timestamp digest")
        };
        var utc = info.GenTime.ToUniversalTime();
        if (!CryptographicOperations.FixedTimeEquals(imprint, info.GetMessageImprintDigest()) ||
            utc > DateTime.UtcNow.AddMinutes(5))
            throw new CryptographicException("Invalid timestamp imprint or date");
        var authority = token.GetCertificates().EnumerateMatches(token.SignerID).Single();
        if (!string.Equals(pin, Convert.ToHexString(SHA256.HashData(authority.GetEncoded())), StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("Unexpected timestamp signer");
        token.Validate(authority);
        return utc;
    }
}
