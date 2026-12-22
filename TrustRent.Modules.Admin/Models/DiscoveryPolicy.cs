using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Contracts.Database;

namespace TrustRent.Modules.Admin.Models;

public sealed record DiscoveryPolicy
{
    public const string Key = "catalog.discovery.v1";
    public bool Favourites { get; init; } = true;
    public bool PublicCounts { get; init; } = true;
    public int PublicMinimum { get; init; } = 5;
    public int UnavailableDays { get; init; } = 30;
    public int ActiveDays { get; init; }
    public bool Statistics { get; init; } = true;
    public bool Suggestions { get; init; } = true;
    public int MinimumViews { get; init; } = 30;
    public int MinimumSaves { get; init; } = 5;
    public int LowInterestPercent { get; init; } = 5;
    public int LowConversionPercent { get; init; } = 2;
    public bool Searches { get; init; } = true;
    public bool Digests { get; init; } = true;
    public int SearchDays { get; init; } = 90;
    public int SearchLimit { get; init; } = 10;
    public int DigestLimit { get; init; } = 8;
    public int DigestHour { get; init; } = 9;

    public bool Valid() => PublicMinimum is >= 5 and <= 1000 && UnavailableDays is >= 1 and <= 365 &&
        ActiveDays is >= 0 and <= 730 && MinimumViews is >= 10 and <= 10000 && MinimumSaves is >= 5 and <= 1000 &&
        LowInterestPercent is >= 1 and <= 100 && LowConversionPercent is >= 1 and <= 100 &&
        SearchDays is >= 7 and <= 365 && SearchLimit is >= 1 and <= 50 && DigestLimit is >= 1 and <= 20 &&
        DigestHour is >= 0 and <= 23;

    public static async Task<DiscoveryPolicy> LoadAsync(AdminDbContext db)
    {
        var raw = await db.PlatformSettings.AsNoTracking().Where(p => p.Key == Key).Select(p => p.Value).SingleOrDefaultAsync();
        if (raw == null) return new();
        var result = JsonSerializer.Deserialize<DiscoveryPolicy>(raw);
        return result?.Valid() == true ? result : throw new InvalidDataException("Configuração de interesse inválida.");
    }
}
