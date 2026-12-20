using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Shared.Models.DocumentExtraction;

namespace TrustRent.Api.Services;

// Short-lived proof of extraction only. The client never supplies trusted holder fields.
public sealed class OwnershipReceipts(IDataProtectionProvider provider)
{
    private sealed record Evidence(string? Article, string? Fraction, string? Parish,
        string? Registry, string? Office, int? Confidence, RegisteredHolder[] Holders);

    private ITimeLimitedDataProtector For(Guid owner) =>
        provider.CreateProtector("WeKaza.PropertyRead.v1", owner.ToString("N")).ToTimeLimitedDataProtector();

    public DocumentExtractionResultDto Issue(Guid owner, DocumentExtractionResultDto data)
    {
        if (data.Holders == null) return data;
        var holders = data.Holders.Where(h => h != null && (!string.IsNullOrWhiteSpace(h.OwnerName)
            || !string.IsNullOrWhiteSpace(h.OwnerNif))).Distinct().ToArray();
        if (holders.Length > 50 || holders.Any(h => h.OwnerName?.Length > 200 || h.OwnerNif?.Length > 20 ||
                h.Share?.Length > 60 || h.Right?.Length > 100))
            throw new InvalidOperationException("É necessário rever os titulares deste documento.");
        var evidence = new Evidence(data.MatrixArticle, data.PropertyFraction, data.ParishConcelho,
            data.PermanentCertNumber, data.PermanentCertOffice, data.ReadConfidence is >= 0 and <= 100 ? data.ReadConfidence : null, holders);
        return data with { HolderCount = holders.Length, OwnershipReceipt =
            For(owner).Protect(JsonSerializer.Serialize(evidence), TimeSpan.FromHours(4)) };
    }

    public void Read(Guid owner, string? token, CreatePropertyDto dto)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        Evidence value;
        try
        {
            value = JsonSerializer.Deserialize<Evidence>(For(owner).Unprotect(token))!;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            throw new InvalidOperationException("A leitura expirou. Volta a carregar o documento.");
        }
        static bool Same(string? a, string? b) =>
            string.Equals(a?.Trim() ?? "", b?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
        var matches = !string.IsNullOrWhiteSpace(value.Article)
            ? Same(value.Article, dto.MatrixArticle) && Same(value.Fraction, dto.PropertyFraction)
                && Same(value.Parish, dto.ParishConcelho)
            : !string.IsNullOrWhiteSpace(value.Registry) && Same(value.Registry, dto.PermanentCertNumber)
                && Same(value.Office, dto.PermanentCertOffice);
        // Corrections remain editable, but cannot carry over the original match.
        dto.OwnershipReadConfidence = matches ? value.Confidence : null;
        dto.OwnershipReadSource = matches ? (string.IsNullOrWhiteSpace(value.Article) ? "Registry" : "Tax") : null;
        dto.AdditionalOwners = Math.Max(dto.AdditionalOwners, value.Holders.Length - 1);
        dto.ExtractedHolders = matches ? value.Holders : [];
    }
}
