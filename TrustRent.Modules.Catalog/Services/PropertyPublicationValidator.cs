using TrustRent.Shared.Models;
using System.Globalization;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Models;

namespace TrustRent.Modules.Catalog.Services;

/// <summary>
/// Legal publication gate for residential listings (Portuguese law, in force Nov 2026):
/// - Energy certificate is mandatory to advertise a residential property (DL 101-D/2020, arts. 18.º/20.º)
///   and must be valid (non-expired).
/// - Usage license is a precondition for habitation leases (CC art. 1070.º; DL 160/2006, art. 5.º).
///   Exemption only for buildings constructed before 07/08/1951 (must be declared explicitly).
/// </summary>
public static class PropertyPublicationValidator
{
    public static void ValidatePublication(CreatePropertyDto dto)
    {
        if (Enum.TryParse<LeaseRegime>(dto.LeaseRegime, out var regime) && !TemporaryHousing.Supports(regime, dto.NonPermanentReason))
            throw new InvalidOperationException("Indique uma finalidade habitacional temporária admitida. O turismo está excluído.");
        ValidateEnergyCertificate(dto.EnergyClass, dto.EnergyCertificateNumber, ParseExpiry(dto.EnergyCertificateExpiryDate));
        ValidateUsageLicense(dto.UsageLicenseNumber, dto.UsageLicenseDate, dto.UsageLicenseIssuer, dto.UsageLicensePre1951Exempt);
    }

    public static void ValidatePublication(Property property)
    {
        if (property.TenantId.HasValue || !TemporaryHousing.Supports(property.LeaseRegime, property.NonPermanentReason))
            throw new InvalidOperationException("Verifique a disponibilidade e a finalidade habitacional antes de publicar.");
        ValidateEnergyCertificate(property.EnergyClass, property.EnergyCertificateNumber, property.EnergyCertificateExpiryDate);
        ValidateUsageLicense(property.UsageLicenseNumber, property.UsageLicenseDate, property.UsageLicenseIssuer, property.UsageLicensePre1951Exempt);
    }

    private static readonly string[] ExpiryDateFormats = ["yyyy-MM-dd", "dd/MM/yyyy"];

    public static DateTime? ParseExpiry(string? expiryDate)
    {
        if (string.IsNullOrWhiteSpace(expiryDate))
            return null;

        return DateTime.TryParseExact(
            expiryDate.Trim(),
            ExpiryDateFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed)
            ? parsed
            : null;
    }

    private static void ValidateEnergyCertificate(string? energyClass, string? certificateNumber, DateTime? expiryDate)
    {
        if (string.IsNullOrWhiteSpace(certificateNumber))
            throw new InvalidOperationException(
                "É obrigatório indicar o número do Certificado Energético para publicar o anúncio " +
                "(DL 101-D/2020, arts. 18.º e 20.º).");

        if (string.IsNullOrWhiteSpace(energyClass))
            throw new InvalidOperationException("Indique a classe energética do certificado para publicar o anúncio.");

        if (!expiryDate.HasValue)
            throw new InvalidOperationException(
                "É obrigatório indicar a data de validade do Certificado Energético para publicar o anúncio " +
                "(DL 101-D/2020, arts. 18.º e 20.º).");

        if (expiryDate.Value.Date < DateTime.UtcNow.Date)
            throw new InvalidOperationException(
                "O Certificado Energético indicado está caducado. Para publicar o anúncio é necessário um " +
                "certificado energético válido, em vigor (DL 101-D/2020, arts. 18.º e 20.º).");
    }

    private static void ValidateUsageLicense(string? licenseNumber, string? licenseDate, string? licenseIssuer, bool pre1951Exempt)
    {
        if (pre1951Exempt)
            return;

        if (string.IsNullOrWhiteSpace(licenseNumber) || string.IsNullOrWhiteSpace(licenseDate) || string.IsNullOrWhiteSpace(licenseIssuer))
            throw new InvalidOperationException(
                "É obrigatório indicar a Licença de Utilização (número, data de emissão e entidade emitente) " +
                "para publicar o anúncio (art. 1070.º do Código Civil; DL 160/2006, art. 5.º). " +
                "Apenas edifícios construídos antes de 07/08/1951 estão isentos — nesse caso, assinala a isenção no formulário.");
    }
}
