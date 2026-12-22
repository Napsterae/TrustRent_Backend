using TrustRent.Shared.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Models;

namespace TrustRent.Api.Services;

public sealed record SearchFilters(string? Type, string[]? Locations, string[]? Typologies, decimal? Min,
    decimal? Max, string[]? Extras, bool HideApplied, string? Sort)
{
    private static readonly string[] Amenities = ["elevator", "ac", "garage", "pets", "furnished", "contract"];
    public SearchFilters Normalize()
    {
        static string[] Clean(string[]? values, Func<string, bool> valid)
        {
            if (values == null) return [];
            if (values.Length > 60 || values.Any(x => string.IsNullOrWhiteSpace(x) || !valid(x)))
                throw new InvalidDataException("Revê os filtros da pesquisa.");
            return values.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        static bool Price(decimal? amount) => amount == null || amount is >= 0 and < 100000000 && decimal.Round(amount.Value, 2) == amount;
        if (!Price(Min) || !Price(Max) || Min > Max || Type is not (null or "Apartamento" or "Moradia" or "Quarto")
            || Sort is not (null or "recent" or "price_asc" or "price_desc"))
            throw new InvalidDataException("Revê o tipo de imóvel e os limites da renda.");
        var zones = Clean(Locations, x => Regex.IsMatch(x, @"\A[\p{L}\p{M}\d .()'’/-]{1,120}\z"));
        var types = Clean(Typologies, x => Regex.IsMatch(x, @"\AT[0-4]\z"));
        var extras = Clean(Extras, x => Amenities.Contains(x));
        if (Type == "Quarto" && types.Length > 0) throw new InvalidDataException("Retira a tipologia para pesquisar quartos.");
        if (Type == null && Min == null && Max == null && zones.Length + types.Length + extras.Length == 0)
            throw new InvalidDataException("Escolhe pelo menos um filtro, como a zona ou a renda máxima.");
        return this with { Locations = zones, Typologies = types, Extras = extras, Sort = Sort ?? "recent" };
    }

    public PropertySearchQuery Query() => new()
    {
        Type = Type, MinPrice = Min, MaxPrice = Max, Locations = string.Join(",", Locations!),
        Typologies = string.Join(",", Typologies!), Sort = Sort, HideAppliedProperties = HideApplied,
        HasElevator = Extras!.Contains("elevator"), HasAirConditioning = Extras!.Contains("ac"),
        HasGarage = Extras!.Contains("garage"), AllowsPets = Extras!.Contains("pets"),
        IsFurnished = Extras!.Contains("furnished"), HasOfficialContract = Extras!.Contains("contract")
    };
}

public sealed class SavedSearches(CatalogDbContext db, IDataProtectionProvider protection)
{
    private IDataProtector For(SavedSearch search) => protection.CreateProtector(
        "WeKaza.Discovery.v1", search.UserId.ToString("N"), search.Id.ToString("N"));
    public SearchFilters Read(SavedSearch search) =>
        JsonSerializer.Deserialize<SearchFilters>(For(search).Unprotect(search.ProtectedFilters))!.Normalize();

    public async Task<object> ListAsync(Guid user, DateTime now, CancellationToken ct)
    {
        var items = await db.SavedSearches.AsNoTracking().Where(s => s.UserId == user && s.ExpiresAt > now)
            .OrderByDescending(s => s.CreatedAt).ToListAsync(ct);
        return items.Select(s => new { s.Id, s.Revision, s.ExpiresAt, s.Frequency, s.PausedAt, Filters = Read(s) }).ToArray();
    }

    public async Task<SavedSearch> AddAsync(ListingDiscovery.Member user, SearchFilters input, DiscoveryPolicy policy,
        DateTime now, CancellationToken ct)
    {
        if (user.Restricted || !policy.Searches) throw new InvalidDataException("As novas pesquisas estão em pausa.");
        var filters = input.Normalize();
        var keyData = JsonSerializer.Serialize(filters with { Sort = null });
        var key = EncryptionHelperV2.ComputeBlindIndex($"saved-search:{user.Id:N}:{keyData}")!;
        var mine = db.SavedSearches.Where(s => s.UserId == user.Id);
        var existing = await mine.FirstOrDefaultAsync(s => s.FilterKey == key, ct);
        if (existing != null && existing.ExpiresAt > now) throw new InvalidDataException("Já guardaste esta pesquisa.");
        if (existing != null) db.SavedSearches.Remove(existing);
        if (await mine.CountAsync(s => s.ExpiresAt > now, ct) >= policy.SearchLimit)
            throw new InvalidDataException("Atingiste o limite de pesquisas. Elimina uma antes de continuar.");
        var saved = new SavedSearch { UserId = user.Id, FilterKey = key, CreatedAt = now, ExpiresAt = now.AddDays(policy.SearchDays) };
        saved.ProtectedFilters = For(saved).Protect(JsonSerializer.SerializeToUtf8Bytes(filters));
        db.SavedSearches.Add(saved);
        await db.SaveChangesAsync(ct);
        return saved;
    }

    public async Task ChangeAsync(ListingDiscovery.Member user, Guid id, Guid revision, string action, DiscoveryPolicy policy,
        DateTime now, CancellationToken ct)
    {
        var search = await db.SavedSearches.SingleOrDefaultAsync(s => s.Id == id && s.UserId == user.Id, ct);
        if (search == null || search.ExpiresAt <= now) throw new KeyNotFoundException();
        if (search.Revision != revision) throw new DbUpdateConcurrencyException();
        switch (action)
        {
            case "delete":
                db.SavedSearches.Remove(search);
                if (!await db.SavedSearches.AnyAsync(s => s.UserId == user.Id && s.Id != id && s.ExpiresAt > now, ct))
                    db.DigestMatches.RemoveRange(await db.DigestMatches.Where(m => m.UserId == user.Id).ToListAsync(ct));
                break;
            case "pause" when search.Frequency != "off":
                search.PausedAt = now;
                break;
            case "off":
                search.Frequency = "off";
                search.OptedInAt = search.PausedAt = search.LastCheckedAt = null;
                break;
            case "daily" or "weekly":
                if (!policy.Searches || !policy.Digests || !user.EmailEnabled || user.Restricted)
                    throw new InvalidDataException("Confirma se os resumos e as notificações por email estão ativos.");
                search.Frequency = action;
                search.OptedInAt = now;
                search.PausedAt = search.LastCheckedAt = null;
                break;
            default: throw new InvalidDataException("Opção de alerta inválida.");
        }
        if (action != "delete") search.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
    }
}
