using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Contracts.Database;

namespace TrustRent.Modules.Admin.Models;

public sealed record TrustPolicy
{
    public const string Key = "trust.profiles.v1";
    public bool PrivateProfiles { get; init; } = true;
    public bool Exchange { get; init; }
    public bool ShowIdentity { get; init; } = true;
    public bool ShowPhone { get; init; } = true;
    public bool ShowAddress { get; init; } = true;
    public bool ShowTaxClearance { get; init; } = true;
    public bool ShowPunctuality { get; init; } = true;
    public bool ShowReviews { get; init; } = true;
    public bool PropertyChecks { get; init; } = true;
    public int ExchangeDays { get; init; } = 14;
    public int MinimumRentMonths { get; init; } = 1;
    public int MinimumPropertyTenancies { get; init; } = 5;
    public bool ApplicationDocuments { get; init; }
    public int AfterCompletionDays { get; init; } = 7;
    public int InactivityDays { get; init; } = 30;
    public int WarningHours { get; init; } = 48;
    public int DraftInactivityDays { get; init; } = 30;
    public int DraftWarningDays { get; init; } = 7;
    public int StorageAlertGb { get; init; } = 10;
    public int MaxPdfMb { get; init; } = 10;
    public int MaxDocuments { get; init; } = 6;
    public bool AllowCondominiumRules { get; init; } = true;
    public bool AllowInventory { get; init; } = true;
    public bool AllowInstructions { get; init; }

    public string? Validate()
    {
        if (Exchange && !PrivateProfiles) return "Ative os perfis antes de permitir trocas.";
        if (ExchangeDays is < 1 or > 90 || MinimumRentMonths is < 1 or > 120 ||
            MinimumPropertyTenancies is < 5 or > 100)
            return "Confirme a validade da troca e os mínimos de histórico.";
        if (AfterCompletionDays is < 1 or > 30 || InactivityDays is < 1 or > 90 ||
            WarningHours < 1 || WarningHours >= Math.Min(AfterCompletionDays, InactivityDays) * 24)
            return "O aviso tem de anteceder ambos os prazos de eliminação.";
        if (DraftInactivityDays is < 2 or > 90 || DraftWarningDays < 1 || DraftWarningDays >= DraftInactivityDays)
            return "Escolha entre 2 e 90 dias para o rascunho e um aviso anterior à eliminação.";
        if (StorageAlertGb is < 1 or > 100000) return "Escolha um limite entre 1 e 100 000 GB.";
        if (MaxPdfMb is < 1 or > 20 || MaxDocuments is < 1 or > 20)
            return "O tamanho e o número de documentos têm de estar entre 1 e 20.";
        return null;
    }

    public static TrustPolicy Parse(string? json)
    {
        if (json == null) return new();
        try
        {
            var value = JsonSerializer.Deserialize<TrustPolicy>(json);
            if (value != null && value.Validate() == null) return value;
        }
        catch (JsonException) { }
        return new() { PrivateProfiles = false, PropertyChecks = false };
    }

    public static async Task<TrustPolicy> LoadAsync(AdminDbContext db) =>
        Parse(await db.PlatformSettings.AsNoTracking().Where(p => p.Key == Key).Select(p => p.Value).SingleOrDefaultAsync());
}
