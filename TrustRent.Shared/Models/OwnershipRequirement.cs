namespace TrustRent.Shared.Models;

// Optional marketplace checks are additional to the statutory publication and delivery gates.
public sealed record OwnershipRequirement(string Evidence, int Days, int MinimumConfidence)
{
    public string? Issue(OwnershipVerificationStatus status, DateTime? reviewedAt, DateTime? readAt,
        string? source, int? confidence, DateTime now)
    {
        bool Current(DateTime? at) => at <= now && at > now.AddDays(-Days);
        if (status == OwnershipVerificationStatus.Verified && Current(reviewedAt)) return null;
        if (Evidence == "Manual" || status == OwnershipVerificationStatus.Mismatch)
            return "Pede ao apoio a revisão da titularidade e dos poderes de representação.";
        if (!Current(readAt) || status != OwnershipVerificationStatus.IdentityMatched ||
            source is not ("Tax" or "Registry") || Evidence != "Either" && source != Evidence)
            return "Atualiza os dados do imóvel e confirma a titularidade com " + (Evidence switch
            {
                "Registry" => "a certidão permanente.",
                "Tax" => "a caderneta predial.",
                _ => "a caderneta predial ou a certidão permanente."
            });
        return (confidence ?? 0) < MinimumConfidence
            ? "A leitura requer revisão da titularidade pelo apoio." : null;
    }
}
