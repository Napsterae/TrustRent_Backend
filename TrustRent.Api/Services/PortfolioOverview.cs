using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Services;

public static class PortfolioOverview
{
    public sealed record Rental(Guid LeaseId, Guid TenantId, Guid LandlordId, LeaseStatus Status, DateTime? EndDate, DateOnly? Through, bool OpenEnded);

    public static async Task<Dictionary<Guid, Rental>> CurrentAsync(LeasingDbContext db, Guid actor,
        Guid[]? ownedProperties, CancellationToken ct)
    {
        var query = db.Leases.AsNoTracking().Where(l => l.ManagementEndedAt == null);
        if (ownedProperties is not null)
        {
            if (ownedProperties.Length == 0) return [];
            query = query.Where(l => l.LandlordId == actor && ownedProperties.Contains(l.PropertyId)
                && l.Status != LeaseStatus.ManagementEnded && l.Status != LeaseStatus.Cancelled
                && l.Status != LeaseStatus.Expired && l.Status != LeaseStatus.TerminatedEarly);
        }
        else
        {
            query = query.Where(l => (l.TenantId == actor || l.CoTenantId == actor) && l.Status == LeaseStatus.Active);
        }
        var rows = await query
            .OrderByDescending(l => l.Status == LeaseStatus.Active).ThenByDescending(l => l.CreatedAt)
            .Select(l => new { l.Id, l.PropertyId, l.TenantId, l.LandlordId, l.Status, l.LeaseRegime, l.EndDate, l.MutualThrough })
            .ToListAsync(ct);
        return rows.DistinctBy(l => l.PropertyId).ToDictionary(l => l.PropertyId, l =>
            new Rental(l.Id, l.TenantId, l.LandlordId, l.Status, l.LeaseRegime == LeaseRegime.OpenEnded ? null : l.EndDate,
                l.MutualThrough, l.LeaseRegime == LeaseRegime.OpenEnded && !l.MutualThrough.HasValue));
    }

    // The catalog stores just the primary tenant. Only include a shared home while
    // both records agree on the current tenancy and owner.
    public static async Task<IEnumerable<PropertySummaryDto>> RentedHomesAsync(CatalogDbContext catalog,
        IReadOnlyDictionary<Guid, Rental> active, CancellationToken ct)
    {
        if (active.Count == 0) return [];
        var ids = active.Keys.ToArray();
        var rows = await catalog.Properties.AsNoTracking().Where(p => ids.Contains(p.Id) && p.TenantId.HasValue)
            .OrderByDescending(p => p.CreatedAt)
            .Select(p => new { p.Id, p.LandlordId, p.TenantId, p.Title, p.District, p.Municipality, p.Parish,
                p.IsPublic, p.IsUnderMaintenance, Image = p.Images.Where(i => i.IsMain).Select(i => i.Url).FirstOrDefault() })
            .ToListAsync(ct);
        return rows.Where(p => active[p.Id].TenantId == p.TenantId && active[p.Id].LandlordId == p.LandlordId)
            .Select(p => new PropertySummaryDto(p.Id, p.Title, p.District, p.Municipality, p.Parish,
                p.IsPublic, p.IsUnderMaintenance, p.Image ?? ""));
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
