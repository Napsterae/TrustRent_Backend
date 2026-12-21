using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Repositories;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Shared.Security;

namespace TrustRent.Api.Services;

public sealed partial class ListingDiscovery(CatalogDbContext db, IdentityDbContext identity, AdminDbContext admin)
{
    public record Member(Guid Id, string Email, string? Nif, bool Restricted, bool EmailEnabled);
    public record Home(Guid Id, string Title, string Municipality, decimal Price, DateTime? Cycle, string? Image);
    public record Card(Guid Id, bool Saved, bool CanSave, string? Count);
    public record Bookmark(Guid Id, DateTime SavedAt, Home? Home, DateTime? ExpiresAt);

    public Task<Member?> MemberAsync(Guid id, CancellationToken ct) =>
        identity.Users.AsNoTracking().Where(u => u.Id == id && u.AnonymizedAt == null)
            .Select(u => new Member(u.Id, u.Email, u.Nif, u.IsSuspended, u.EmailNotificationsEnabled)).SingleOrDefaultAsync(ct);

    public Task<DiscoveryPolicy> PolicyAsync() => DiscoveryPolicy.LoadAsync(admin);

    public Task<IQueryable<Property>> PublicAsync(PropertySearchQuery? filter = null) =>
        new PropertyRepository(db, identity).FilteredAsync(filter ?? new());

    public async Task<HashSet<Guid>> RelatedAsync(Member member, Guid[] ids, CancellationToken ct)
    {
        var related = (await db.Properties.AsNoTracking().Where(p => ids.Contains(p.Id) && p.LandlordId == member.Id)
            .Select(p => p.Id).ToListAsync(ct)).ToHashSet();
        foreach (var m in await ContactsAsync(ids, ct))
            if (string.Equals(m.Email.Trim(), member.Email.Trim(), StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(member.Nif) && member.Nif.Trim() == m.Nif.Trim()))
                related.Add(m.PropertyId);
        return related;
    }

    private sealed record Contact(Guid PropertyId, string Email, string Nif);

    private Task<List<Contact>> ContactsAsync(Guid[] ids, CancellationToken ct) =>
        (from m in db.OwnerMandates.AsNoTracking()
         join p in db.Properties on m.PropertyId equals p.Id
         where ids.Contains(p.Id) && m.Revision == p.AuthorityRevision && m.ClosedAt == null
         select new Contact(m.PropertyId, m.Email, m.Nif)).ToListAsync(ct);

    // A user may already have saved or visited the property before joining the mandate.
    // Exclude their activity only for the corresponding property, without altering private bookmarks.
    private async Task<ILookup<Guid, Guid>> CoOwnersAsync(Guid[] ids, CancellationToken ct)
    {
        var contacts = (await ContactsAsync(ids, ct)).Select(m => new
        {
            m.PropertyId,
            Email = EncryptionHelperV2.ComputeBlindIndex(EncryptionHelperV2.NormalizeEmail(m.Email)),
            Nif = EncryptionHelperV2.ComputeBlindIndex(EncryptionHelperV2.NormalizeNif(m.Nif))
        }).ToArray();
        if (contacts.Length == 0) return Array.Empty<Guid>().ToLookup(id => id);
        var emails = contacts.Select(m => m.Email).OfType<string>().ToArray();
        var nifs = contacts.Select(m => m.Nif).OfType<string>().ToArray();
        var users = await identity.Users.AsNoTracking().Where(u =>
                (u.EmailBlindIndex != null && emails.Contains(u.EmailBlindIndex)) ||
                (u.NifBlindIndex != null && nifs.Contains(u.NifBlindIndex)))
            .Select(u => new { u.Id, u.EmailBlindIndex, u.NifBlindIndex }).ToListAsync(ct);
        var byEmail = users.ToLookup(u => u.EmailBlindIndex, u => u.Id);
        var byNif = users.ToLookup(u => u.NifBlindIndex, u => u.Id);
        return contacts.SelectMany(m => (m.Email == null ? [] : byEmail[m.Email])
                .Union(m.Nif == null ? [] : byNif[m.Nif]), (m, id) => (m.PropertyId, id))
            .ToLookup(x => x.PropertyId, x => x.id);
    }

    private static DateTime? Expiry(SavedHome row, DiscoveryPolicy policy)
    {
        var active = policy.ActiveDays == 0 ? (DateTime?)null : row.SavedAt.AddDays(policy.ActiveDays);
        var hidden = row.UnavailableSince?.AddDays(policy.UnavailableDays);
        return hidden.HasValue && (!active.HasValue || hidden < active) ? hidden : active;
    }

    private IQueryable<SavedHome> Current(DiscoveryPolicy policy, DateTime now) =>
        from s in db.SavedHomes
        join p in db.Properties on s.PropertyId equals p.Id
        where s.UserId != p.LandlordId && (!p.ListingCycleStartedAt.HasValue || s.SavedAt >= p.ListingCycleStartedAt) &&
              (policy.ActiveDays == 0 || s.SavedAt > now.AddDays(-policy.ActiveDays)) &&
              (!s.UnavailableSince.HasValue || s.UnavailableSince > now.AddDays(-policy.UnavailableDays))
        select s;

    public static string? CountLabel(DiscoveryPolicy policy, int count) =>
        !policy.Favourites || !policy.PublicCounts || count < policy.PublicMinimum ? null :
        count < 10 ? policy.PublicMinimum + "+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public async Task<List<Card>> CardsAsync(Member? user, Guid[] ids, DiscoveryPolicy policy, CancellationToken ct)
    {
        if (!policy.Favourites) return [];
        var available = await (await PublicAsync()).Where(p => ids.Contains(p.Id)).Select(p => p.Id).ToListAsync(ct);
        var related = user == null ? [] : await RelatedAsync(user, available.ToArray(), ct);
        var current = Current(policy, DateTime.UtcNow).Where(s => available.Contains(s.PropertyId));
        var counts = new Dictionary<Guid, int>();
        if (policy.PublicCounts)
        {
            var counted = current;
            foreach (var group in await CoOwnersAsync(available.ToArray(), ct))
            {
                var propertyId = group.Key;
                var owners = group.ToArray();
                counted = counted.Where(s => s.PropertyId != propertyId || !owners.Contains(s.UserId));
            }
            counts = await counted.GroupBy(x => x.PropertyId)
                .Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Id, x => x.Count, ct);
        }
        var mine = user == null ? [] : await current.Where(x => x.UserId == user.Id).Select(x => x.PropertyId).ToListAsync(ct);
        return available.Select(id => new Card(id, mine.Contains(id), user?.Restricted != true && !related.Contains(id),
            CountLabel(policy, counts.GetValueOrDefault(id)))).ToList();
    }

    public async Task<bool> SaveAsync(Member user, Guid id, DiscoveryPolicy policy, CancellationToken ct)
    {
        if (!policy.Favourites || user.Restricted) return false;
        var home = await (await PublicAsync()).Where(p => p.Id == id).Select(p => new { p.ListingCycleStartedAt }).SingleOrDefaultAsync(ct);
        if (home == null || (await RelatedAsync(user, [id], ct)).Contains(id)) return false;
        var now = DateTime.UtcNow;
        var row = await db.SavedHomes.FindAsync([user.Id, id], ct);
        if (row == null) db.SavedHomes.Add(new() { UserId = user.Id, PropertyId = id, SavedAt = now });
        else
        {
            if (row.SavedAt < home.ListingCycleStartedAt || Expiry(row, policy) <= now) row.SavedAt = now;
            row.UnavailableSince = null;
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" }) { }
        return true;
    }

    public async Task RemoveAsync(Guid user, Guid id, CancellationToken ct)
    {
        if (await db.SavedHomes.FindAsync([user, id], ct) is not { } row) return;
        db.SavedHomes.Remove(row);
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<Bookmark>> BookmarksAsync(Guid user, DiscoveryPolicy policy, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var rows = await db.SavedHomes.AsNoTracking().Where(x => x.UserId == user).OrderByDescending(x => x.SavedAt).ToListAsync(ct);
        var ids = rows.Select(x => x.PropertyId).ToArray();
        var homes = await (await PublicAsync()).Where(p => ids.Contains(p.Id))
            .Select(p => new Home(p.Id, p.Title, p.Municipality, p.Price, p.ListingCycleStartedAt,
                p.Images.Where(i => i.IsMain).Select(i => i.Url).FirstOrDefault())).ToDictionaryAsync(p => p.Id, ct);
        var items = new List<Bookmark>();
        foreach (var row in rows)
        {
            var expiry = Expiry(row, policy);
            if (expiry <= now) continue;
            var home = homes.GetValueOrDefault(row.PropertyId);
            if (row.SavedAt < home?.Cycle) home = null;
            if (home != null) row.UnavailableSince = null;
            items.Add(new(row.PropertyId, row.SavedAt, home, Expiry(row, policy)));
        }
        return items;
    }

    [Hangfire.DisableConcurrentExecution(90)]
    public async Task SweepAsync(CancellationToken ct)
    {
        var policy = await PolicyAsync();
        var now = DateTime.UtcNow;
        db.SavedSearches.RemoveRange(await db.SavedSearches.Where(s => s.ExpiresAt <= now).ToListAsync(ct));
        db.DigestMatches.RemoveRange(await db.DigestMatches.Where(m => m.ClaimedAt <= now.AddDays(-8) ||
            !db.SavedSearches.Any(s => s.UserId == m.UserId && s.ExpiresAt > now)).ToListAsync(ct));
        db.ListingVisits.RemoveRange(await db.ListingVisits.Where(v => v.ViewedAt < now.AddDays(-60) ||
            !db.DiscoveryPreferences.Any(p => p.Id == v.UserId && p.StatisticsConsentAt != null)).ToListAsync(ct));
        var available = await PublicAsync();
        var candidates = db.SavedHomes.Where(s => s.UnavailableSince != null ||
            (policy.ActiveDays > 0 && s.SavedAt <= now.AddDays(-policy.ActiveDays)) ||
            !available.Any(p => p.Id == s.PropertyId && (p.ListingCycleStartedAt == null || s.SavedAt >= p.ListingCycleStartedAt)));
        var rows = await candidates.Select(s => new { Row = s, Visible = available.Any(p => p.Id == s.PropertyId &&
            (p.ListingCycleStartedAt == null || s.SavedAt >= p.ListingCycleStartedAt)) }).ToListAsync(ct);
        foreach (var item in rows)
        {
            if (Expiry(item.Row, policy) <= now) db.SavedHomes.Remove(item.Row);
            else item.Row.UnavailableSince = item.Visible ? null : item.Row.UnavailableSince ?? now;
        }
        await db.SaveChangesAsync(ct);
    }
}
