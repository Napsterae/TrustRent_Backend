using TrustRent.Modules.Identity.Models;

namespace TrustRent.Modules.Identity.Services;

public record ScoreBreakdown(int Baseline, int Identity, int TaxClearance, int Address, int Reviews, int RatingCount, int Total);

public static class TrustScorePolicy
{
    public const int Baseline = 50;

    // Expiry is a calendar date, inclusive. Missing validity evidence earns no dated bonus.
    public static int Calculate(User user, DateOnly today, IEnumerable<int> publishedRatings) =>
        Explain(user, today, publishedRatings).Total;

    public static ScoreBreakdown Explain(User user, DateOnly today, IEnumerable<int> publishedRatings)
    {
        bool Current(DateTime? through) => through.HasValue && DateOnly.FromDateTime(through.Value) >= today;
        var identity = user.IsIdentityVerified && Current(user.IdentityExpiryDate) ? 20 : 0;
        var tax = user.IsNoDebtVerified && Current(user.NoDebtExpiryDate) ? 15 : 0;
        var address = user.IsAddressVerified ? 10 : 0;

        long total = 0, count = 0;
        foreach (var rating in publishedRatings)
        {
            if (rating is < 1 or > 5) continue;
            total += rating;
            count++;
        }
        // Keep the existing neutral 3 and midpoint-to-even rule without floating point drift.
        var reviews = count == 0 ? 0 : (int)Math.Round((total - 3 * count) * 7.5m / count, MidpointRounding.ToEven);
        return new(Baseline, identity, tax, address, reviews, (int)count,
            Math.Clamp(Baseline + identity + tax + address + reviews, 0, 100));
    }
}
