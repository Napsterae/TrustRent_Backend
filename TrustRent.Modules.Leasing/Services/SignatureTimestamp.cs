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
        var info = token.TimeStampInfo;
        var signature = signer.GetSignature();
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
