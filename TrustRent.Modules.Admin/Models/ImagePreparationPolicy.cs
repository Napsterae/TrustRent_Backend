using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Contracts.Database;

namespace TrustRent.Modules.Admin.Models;

// Browser preferences only. API and storage limits apply independently to the resulting file.
public sealed record ImagePreparationPolicy
{
    public const string Key = "web.image-preparation.v1";
    public bool Enabled { get; init; } = true;
    public int MaxOriginalMb { get; init; } = 50;
    public int LongestSide { get; init; } = 2560;
    public int Quality { get; init; } = 90;
    public int Parallelism { get; init; } = 1;

    public bool Valid() => MaxOriginalMb is >= 1 and <= 50 && LongestSide is >= 1024 and <= 4096
        && Quality is >= 70 and <= 100 && Parallelism is 1 or 2;

    public static async Task<ImagePreparationPolicy> LoadAsync(AdminDbContext db, CancellationToken ct)
    {
        var raw = await db.PlatformSettings.AsNoTracking().Where(p => p.Key == Key).Select(p => p.Value).SingleOrDefaultAsync(ct);
        if (raw == null) return new();
        var result = JsonSerializer.Deserialize<ImagePreparationPolicy>(raw);
        return result?.Valid() == true ? result : throw new InvalidDataException("Configuração de fotografias inválida.");
    }
}
