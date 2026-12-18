using TrustRent.Modules.Identity.Models;

namespace TrustRent.Modules.Identity.Services;

public static class TrustScorePolicy
{
    public const int Baseline = 50;

    // Expiry is a calendar date, inclusive. Missing validity evidence earns no dated bonus.
    public static int Calculate(User user, DateOnly today, IEnumerable<int> publishedRatings)
    {
        bool Current(DateTime? through) => through.HasValue && DateOnly.FromDateTime(through.Value) >= today;
        var score = Baseline;
        if (user.IsIdentityVerified && Current(user.IdentityExpiryDate)) score += 20;
        if (user.IsNoDebtVerified && Current(user.NoDebtExpiryDate)) score += 15;
        if (user.IsAddressVerified) score += 10;

        long total = 0, count = 0;
        foreach (var rating in publishedRatings)
        {
            if (rating is < 1 or > 5) continue;
            total += rating;
            count++;
        }
        // Keep the existing neutral 3 and midpoint-to-even rule without floating point drift.
        if (count > 0)
            score += (int)Math.Round((total - 3 * count) * 7.5m / count, MidpointRounding.ToEven);
        return Math.Clamp(score, 0, 100);
    }
}
