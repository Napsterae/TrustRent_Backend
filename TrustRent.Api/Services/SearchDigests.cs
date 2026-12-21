using System.Net;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Api.Services;

public sealed class SearchDigests(CatalogDbContext db, ListingDiscovery discovery, SavedSearches searches,
    IEmailService mail, IConfiguration configuration, ILogger<SearchDigests> logger)
{
    private static readonly TimeZoneInfo Lisbon = TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon");
    private static DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, Lisbon);
    private sealed record Match(Guid Id, DateTime Published, string Title, string Municipality, decimal Price);

    public static bool Due(SavedSearch search, DateTime now)
    {
        if (search.Frequency is not ("daily" or "weekly") || search.OptedInAt == null ||
            search.ExpiresAt <= now || search.PausedAt != null) return false;
        var last = search.LastCheckedAt ?? search.OptedInAt.Value;
        return Local(now).Date >= Local(last).Date.AddDays(search.Frequency == "daily" ? 1 : 7);
    }

    [DisableConcurrentExecution(90)]
    public async Task RunAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var policy = await discovery.PolicyAsync();
        if (!policy.Searches || !policy.Digests || Local(now).Hour != policy.DigestHour) return;
        var users = await db.SavedSearches.AsNoTracking().Where(s => s.Frequency != "off" &&
            s.PausedAt == null && s.ExpiresAt > now).Select(s => s.UserId).Distinct().ToListAsync(ct);
        foreach (var id in users)
        {
            ct.ThrowIfCancellationRequested();
            try { await SendAsync(id, now, await discovery.PolicyAsync(), ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                db.ChangeTracker.Clear();
                var preference = await PreferenceAsync(id, ct);
                preference.LastFailureAt = now;
                await db.SaveChangesAsync(ct);
                logger.LogWarning("Saved search digest failed ({Failure})", ex.GetType().Name);
            }
            finally { db.ChangeTracker.Clear(); }
        }
    }

    private async Task<DiscoveryPreference> PreferenceAsync(Guid id, CancellationToken ct)
    {
        var pref = await db.DiscoveryPreferences.FindAsync([id], ct);
        if (pref != null) return pref;
        pref = new DiscoveryPreference { Id = id };
        db.DiscoveryPreferences.Add(pref);
        return pref;
    }

    public async Task SendAsync(Guid user, DateTime now, DiscoveryPolicy policy, CancellationToken ct)
    {
        if (!policy.Searches || !policy.Digests) return;
        var subscriptions = (await db.SavedSearches.Where(s => s.UserId == user && s.ExpiresAt > now)
            .ToListAsync(ct)).Where(s => Due(s, now)).ToArray();
        if (subscriptions.Length == 0) return;
        var recipient = await discovery.MemberAsync(user, ct);
        if (recipient is not { Restricted: false, EmailEnabled: true }) return;
        var pref = await PreferenceAsync(user, ct);
        if (pref.LastDigestAt is DateTime last && Local(last).Date == Local(now).Date) return;
        var matches = new Dictionary<Guid, Match>();
        foreach (var search in subscriptions)
        {
            var since = search.LastCheckedAt ?? search.OptedInAt!.Value;
            // Keep the full preceding Lisbon day/week even if the run is late or the clocks change.
            var start = Local(now).Date.AddDays(search.Frequency == "daily" ? -1 : -7);
            var horizon = TimeZoneInfo.ConvertTimeToUtc(start, Lisbon);
            if (since < horizon) since = horizon;
            var query = await discovery.PublicAsync(searches.Read(search).Query());
            var found = await query.Where(p => p.PublishedInCycleAt > since && p.PublishedInCycleAt <= now &&
                    p.LandlordId != user &&
                    !db.DigestMatches.Any(m => m.UserId == user && m.PropertyId == p.Id && m.PublishedAt == p.PublishedInCycleAt) &&
                    !db.SavedHomes.Any(h => h.UserId == user && h.PropertyId == p.Id &&
                        (p.ListingCycleStartedAt == null || h.SavedAt >= p.ListingCycleStartedAt)) &&
                    !db.Applications.Any(a => a.PropertyId == p.Id && (a.TenantId == user || a.CoTenantUserId == user) &&
                        (p.ListingCycleStartedAt == null || a.CreatedAt >= p.ListingCycleStartedAt)))
                .OrderByDescending(p => p.PublishedInCycleAt).ThenBy(p => p.Id).Take(policy.DigestLimit + 10)
                .Select(p => new Match(p.Id, p.PublishedInCycleAt!.Value, p.Title, p.Municipality, p.Price)).ToListAsync(ct);
            foreach (var item in found) matches.TryAdd(item.Id, item);
            search.LastCheckedAt = now;
        }
        var excluded = await discovery.RelatedAsync(recipient, matches.Keys.ToArray(), ct);
        var selected = matches.Values.Where(m => !excluded.Contains(m.Id)).OrderByDescending(m => m.Published)
            .Take(policy.DigestLimit).ToArray();
        if (selected.Length == 0) { await db.SaveChangesAsync(ct); return; }

        var origin = configuration["Frontend:BaseUrl"] ?? configuration["App:FrontendBaseUrl"];
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var web) || web.Scheme != "https" || web.UserInfo != "")
            throw new InvalidOperationException("Configure the HTTPS web origin for saved searches.");
        var host = web.GetLeftPart(UriPartial.Authority);
        static string Encode(string value) => WebUtility.HtmlEncode(value);
        var links = selected.Select(m => $"<li><a href=\"{host}/property/{m.Id}\">{Encode(m.Title)}</a> · {Encode(m.Municipality)} · {m.Price:0.##} €/mês</li>");
        var body = "<p>Há novos imóveis que correspondem às tuas pesquisas guardadas.</p><ul>" +
            string.Join("", links) + $"</ul><p><a href=\"{host}/guardados\">Gerir, pausar ou desativar os alertas</a></p>";

        // Claim once before contacting the provider. An ambiguous timeout must not trigger a duplicate email.
        var claims = selected.Select(m => new DigestMatch { UserId = user, PropertyId = m.Id,
            PublishedAt = m.Published, ClaimedAt = now }).ToArray();
        db.DigestMatches.AddRange(claims);
        await db.SaveChangesAsync(ct);
        var versions = subscriptions.Select(s => s.Revision).ToArray();
        var current = await discovery.PolicyAsync();
        if (!current.Searches || !current.Digests ||
            await db.SavedSearches.CountAsync(s => s.UserId == user && versions.Contains(s.Revision) &&
                s.PausedAt == null && s.ExpiresAt > now && s.Frequency != "off", ct) != versions.Length ||
            await discovery.MemberAsync(user, ct) is not { Restricted: false, EmailEnabled: true } verified ||
            verified.Email != recipient.Email) return;
        var keys = selected.Select(m => m.Id).ToArray();
        var visible = await (await discovery.PublicAsync()).Where(p => keys.Contains(p.Id) && p.PublishedInCycleAt != null && p.LandlordId != user)
            .Select(p => new Match(p.Id, p.PublishedInCycleAt!.Value, p.Title, p.Municipality, p.Price)).ToListAsync(ct);
        if (selected.Except(visible).Any() || (await discovery.RelatedAsync(verified, keys, ct)).Count != 0) return;
        await mail.SendEmailAsync(verified.Email, "Novos imóveis nas tuas pesquisas | WeKaza", body);
        foreach (var claim in claims) claim.SentAt = now;
        pref.LastDigestAt = now;
        await db.SaveChangesAsync(ct);
    }
}
