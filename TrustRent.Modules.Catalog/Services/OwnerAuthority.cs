using System.Text.Json;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Catalog.Services;

public static class OwnerAuthority
{
    public const string Pending = "Imóvel guardado em privado. Recolhe as autorizações dos restantes titulares antes de publicar.";

    public static string HolderIndex(Guid id, string nif) =>
        TrustRent.Shared.Security.EncryptionHelperV2.ComputeBlindIndex($"property-holder:{id:N}:{nif}")!;

    public static bool MatchesHolder(Property p, string nif) => p.ExpectedHolderIndexes == null ||
        p.ExpectedHolderIndexes.Split(',').Contains(HolderIndex(p.Id, nif));

    public static string Scope(Property p) => JsonSerializer.Serialize(new
    {
        p.LandlordId, p.District, p.Municipality, p.Parish, p.Street, p.DoorNumber, p.Floor, p.PostalCode,
        p.ParishConcelho, p.MatrixArticle, p.PropertyFraction, p.PermanentCertNumber, p.PermanentCertOffice,
        Price = p.Price.ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
        Deposit = (p.Deposit ?? 0).ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
        p.AdvanceRentMonths, p.HasOfficialContract, p.AllowsRenewal, p.LeaseRegime, p.NonPermanentReason,
        p.CondominiumFeesPaidBy, p.ElectricityPaidBy, p.WaterPaidBy, p.GasPaidBy,
        Durations = p.AcceptedPeriodicities.Select(x => x.DurationMonths).Distinct().Order()
    });

    public static bool Apply(Property p, int declared, string? previous = null, bool newEvidence = false)
    {
        if (declared is < 0 or > 100) throw new InvalidOperationException("Indica o número de outros titulares (0 a 100).");
        var count = Math.Max(Math.Max(declared, p.AdditionalOwners), (p.ExtractedHolderCount ?? 1) - 1);
        if (count == 0) return false;
        if (count != p.AdditionalOwners || newEvidence || p.AuthorityRevision == Guid.Empty || previous != Scope(p))
        {
            p.AdditionalOwners = count;
            p.AuthorityRevision = Guid.NewGuid();
            p.AuthorityComplete = false;
        }
        p.AuthorityConcurrency = Guid.NewGuid();
        var blocked = p.IsPublic && !p.AuthorityComplete;
        if (blocked) p.IsPublic = false;
        return blocked;
    }

    public static void Recount(Property p, IEnumerable<OwnerMandate> records, DateTime now)
    {
        var current = records.Where(x => x.PropertyId == p.Id && x.ManagerId == p.LandlordId &&
            x.Current(p.AuthorityRevision, now)).ToList();
        p.AuthorityConcurrency = Guid.NewGuid();
        p.AuthorityComplete = p.AdditionalOwners > 0 && current.Count == p.AdditionalOwners &&
            current.Select(x => x.Nif).Distinct().Count() == current.Count &&
            current.Select(x => x.Email).Distinct(StringComparer.OrdinalIgnoreCase).Count() == current.Count &&
            current.All(x => x.SignedAt != null && x.SignedHash != null && x.SignedLocator != null);
        if (!p.AuthorityComplete) p.IsPublic = false;
    }
}
