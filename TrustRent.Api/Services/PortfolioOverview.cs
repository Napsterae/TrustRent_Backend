using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Services;

public static class PortfolioOverview
{
    public sealed record Rental(LeaseStatus Status, DateTime? EndDate, DateOnly? Through, bool OpenEnded);

    public static async Task<Dictionary<Guid, Rental>> CurrentAsync(LeasingDbContext db, Guid actor, Guid[] ids,
        bool owner, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var rows = await db.Leases.AsNoTracking().Where(l => ids.Contains(l.PropertyId)
            && (owner ? l.LandlordId == actor : l.TenantId == actor || l.CoTenantId == actor)
            && l.ManagementEndedAt == null && l.Status != LeaseStatus.ManagementEnded
            && l.Status != LeaseStatus.Cancelled && l.Status != LeaseStatus.Expired && l.Status != LeaseStatus.TerminatedEarly)
            .OrderByDescending(l => l.Status == LeaseStatus.Active).ThenByDescending(l => l.CreatedAt)
            .Select(l => new { l.PropertyId, l.Status, l.LeaseRegime, l.EndDate, l.MutualThrough })
            .ToListAsync(ct);
        return rows.DistinctBy(l => l.PropertyId).ToDictionary(l => l.PropertyId, l =>
            new Rental(l.Status, l.LeaseRegime == LeaseRegime.OpenEnded ? null : l.EndDate,
                l.MutualThrough, l.LeaseRegime == LeaseRegime.OpenEnded && !l.MutualThrough.HasValue));
    }

    // Only the managing landlord receives totals for applications awaiting their review.
    public static Task<Dictionary<Guid, int>> ReviewCountsAsync(CatalogDbContext db, Guid actor, Guid[] ids,
        CancellationToken ct) =>
        (from a in ApplicationReview.ForOwner(db, actor)
         where ids.Contains(a.PropertyId)
         group a by a.PropertyId into grouped
         select new { Id = grouped.Key, Count = grouped.Count() })
        .ToDictionaryAsync(row => row.Id, row => row.Count, ct);
}
