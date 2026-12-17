namespace TrustRent.Shared.Models;

public static class TemporaryHousing
{
    // Use categories only. No diagnoses or medical evidence in the listing.
    public static readonly string[] Reasons =
    [
        "Deslocação profissional temporária",
        "Formação académica",
        "Formação profissional",
        "Tratamento médico",
        "Obras na residência habitual"
    ];

    public static bool Supports(LeaseRegime? regime, string? reason) =>
        regime != LeaseRegime.NonPermanentHousing || Reasons.Contains(reason);
}
