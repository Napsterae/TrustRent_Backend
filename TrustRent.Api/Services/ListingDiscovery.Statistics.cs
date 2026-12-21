using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Models;

namespace TrustRent.Api.Services;

public sealed partial class ListingDiscovery
{
    public record Period(int Visitors, int Saves, int Applications, decimal? Interest, decimal? Conversion);
    public record Trend(int Days, Period Recent, Period Previous);
    public record Performance(int Saves, List<Trend> Trends, string? Suggestion = null);

    public async Task ConsentAsync(Guid user, bool consent, CancellationToken ct)
    {
        var preference = await db.DiscoveryPreferences.FindAsync([user], ct);
        if (preference == null && consent)
        {
            preference = new() { Id = user };
            db.DiscoveryPreferences.Add(preference);
        }
        if (preference != null) preference.StatisticsConsentAt = consent ? DateTime.UtcNow : null;
        if (!consent) db.ListingVisits.RemoveRange(await db.ListingVisits.Where(v => v.UserId == user).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
    }

    public Task<bool> ConsentedAsync(Guid user, CancellationToken ct) =>
        db.DiscoveryPreferences.AnyAsync(x => x.Id == user && x.StatisticsConsentAt != null, ct);

    public async Task VisitAsync(Member user, Guid id, DiscoveryPolicy policy, CancellationToken ct)
    {
        if (!policy.Statistics || user.Restricted || !await ConsentedAsync(user.Id, ct) ||
            !await (await PublicAsync()).AnyAsync(p => p.Id == id, ct) || (await RelatedAsync(user, [id], ct)).Contains(id)) return;
        var now = DateTime.UtcNow;
        var day = DateOnly.FromDateTime(now);
        var visit = await db.ListingVisits.FindAsync([id, user.Id, day], ct);
        if (visit == null)
            db.ListingVisits.Add(new ListingVisit { UserId = user.Id, PropertyId = id, Day = day, ViewedAt = now });
        else visit.ViewedAt = now;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" }) { }
    }

    public async Task<Performance?> PerformanceAsync(Guid user, Guid id, DiscoveryPolicy policy, CancellationToken ct)
    {
        if (!policy.Statistics) return null;
        var home = await db.Properties.AsNoTracking().Where(p => p.LandlordId == user && p.Id == id)
            .Select(p => new { p.ListingCycleStartedAt, p.CreatedAt, p.PublishedInCycleAt, p.IsPublic, p.TenantId }).SingleOrDefaultAsync(ct);
        if (home == null) return null;
        var now = DateTime.UtcNow;
        var cycle = home.ListingCycleStartedAt ?? home.CreatedAt;
        var since = cycle > now.AddDays(-60) ? cycle : now.AddDays(-60);
        var owners = (await CoOwnersAsync([id], ct))[id].Append(user).ToArray();
        var saves = Current(policy, now).Where(s => s.PropertyId == id && !owners.Contains(s.UserId));
        var total = await saves.CountAsync(ct);
        var saved = await saves.Where(s => s.SavedAt >= since).Select(s => new { s.UserId, s.SavedAt }).ToListAsync(ct);
        var visits = await db.ListingVisits.AsNoTracking().Where(v => v.PropertyId == id && !owners.Contains(v.UserId) && v.ViewedAt >= since &&
            db.DiscoveryPreferences.Any(p => p.Id == v.UserId && p.StatisticsConsentAt != null))
            .Select(v => new { v.UserId, v.ViewedAt }).ToListAsync(ct);
        var applications = await db.Applications.AsNoTracking().Where(a => a.PropertyId == id && a.CreatedAt >= since)
            .Select(a => new { a.TenantId, a.CreatedAt }).ToListAsync(ct);
        Period Measure(DateTime start, DateTime end)
        {
            var visitors = visits.Where(v => v.ViewedAt >= start && v.ViewedAt < end).Select(v => v.UserId).ToHashSet();
            var favourites = saved.Where(s => s.SavedAt >= start && s.SavedAt < end).Select(s => s.UserId).ToArray();
            var applicants = applications.Where(a => a.CreatedAt >= start && a.CreatedAt < end).Select(a => a.TenantId).ToArray();
            decimal? Rate(IEnumerable<Guid> ids) => visitors.Count < policy.MinimumViews ? null :
                Math.Round(100m * ids.Intersect(visitors).Count() / visitors.Count, 1);
            return new(visitors.Count, favourites.Length, applicants.Length, policy.Favourites ? Rate(favourites) : null, Rate(applicants));
        }
        var trends = new[] { 7, 30 }.Select(days => new Trend(days, Measure(now.AddDays(-days), now),
            Measure(now.AddDays(-days * 2), now.AddDays(-days)))).ToList();
        var advice = home.IsPublic && home.TenantId == null && home.PublishedInCycleAt.HasValue
            ? Suggest(trends[1].Recent, policy, now - home.PublishedInCycleAt.Value) : null;
        return new(total, trends, advice);
    }

    public static string? Suggest(Period month, DiscoveryPolicy policy, TimeSpan exposure)
    {
        if (!policy.Statistics || !policy.Suggestions || exposure.TotalDays < 7) return null;
        if (month.Visitors < policy.MinimumViews)
            return exposure.TotalDays >= 30 && month.Visitors >= 10 ? "visibility" : null;
        if (policy.Favourites && month.Saves >= policy.MinimumSaves &&
            month.Conversion < policy.LowConversionPercent) return "conditions";
        if (policy.Favourites && month.Interest < policy.LowInterestPercent) return "presentation";
        return null;
    }
}
