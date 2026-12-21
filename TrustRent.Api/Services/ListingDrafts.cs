using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Api.Services;

public sealed class ListingDrafts(CatalogDbContext db, IDataProtectionProvider protection, ListingDraftFiles files,
    INotificationService notifications, ILogger<ListingDrafts> logger)
{
    public record AssetRequest(Guid? Id, string Kind, string? Category, bool Main);
    public record Asset(Guid Id, string Kind, string? Category, bool Main, string Mime, string Digest, long Size);
    public record Contents(SortedDictionary<string, JsonElement> Fields, List<Asset> Assets);
    private static readonly HashSet<string> Fields = "additionalOwners matrixArticle propertyFraction parishConcelho energyClass energyCertNumber atRegistrationNumber permanentCertNumber permanentCertOffice licenseNumber licenseDate licenseIssuer energyCertExpiry licensePre1951Exempt licensePre1951Proof hasOfficialContract title price propertyType typology description area rooms bathrooms floor furnishedDescription leaseRegime nonPermanentReason acceptedPeriodicities deposit advanceRentMonths condoPaidBy waterPaidBy electricityPaidBy gasPaidBy selectedAmenities street postalCode district municipality parish doorNumber markerPosition".Split(' ').ToHashSet();
    private static readonly HashSet<string> Kinds = ["photo", "caderneta", "certidao", "certificado", "licenca", "procuracao", "modelo2"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private IDataProtector Protector(ListingDraft draft) => protection.CreateProtector(
        "WeKaza.ListingDraft.v1", draft.OwnerId.ToString("N"), draft.Id.ToString("N"));

    private Contents Read(ListingDraft draft) =>
        JsonSerializer.Deserialize<Contents>(Protector(draft).Unprotect(draft.ProtectedData), Json)!;

    private async Task<ListingDraft> Find(Guid owner, Guid id, DateTime now, CancellationToken ct) =>
        await db.ListingDrafts.SingleOrDefaultAsync(d => d.OwnerId == owner && d.Id == id && d.ExpiresAt > now, ct)
            ?? throw new KeyNotFoundException();

    private static void CheckRevision(ListingDraft draft, Guid? revision)
    {
        if (draft.Revision != revision) throw new DbUpdateConcurrencyException();
    }

    private static object View(ListingDraft draft, Contents contents) => new
    {
        draft.Id, draft.Revision, draft.SavedAt, draft.ExpiresAt, contents.Fields,
        Assets = contents.Assets.Select(a => new { a.Id, a.Kind, a.Category, a.Main, a.Mime })
    };

    public async Task<object> ListAsync(Guid owner, DateTime now, CancellationToken ct)
    {
        var drafts = await db.ListingDrafts.AsNoTracking().Where(d => d.OwnerId == owner && d.ExpiresAt > now)
            .OrderByDescending(d => d.SavedAt).ToListAsync(ct);
        return drafts.Select(d => new {
            d.Id, d.Revision, d.SavedAt, d.ExpiresAt,
            Title = Read(d).Fields.TryGetValue("title", out var title) ? title.ToString() : ""
        }).ToArray();
    }

    public async Task<object> GetAsync(Guid owner, Guid id, DateTime now, CancellationToken ct)
    {
        var draft = await Find(owner, id, now, ct);
        return View(draft, Read(draft));
    }

    public async Task<(byte[] Bytes, string Mime)> PhotoAsync(Guid owner, Guid id, Guid file, CancellationToken ct)
    {
        var data = Read(await Find(owner, id, DateTime.UtcNow, ct));
        var photo = data.Assets.SingleOrDefault(a => a.Id == file && a.Kind == "photo") ?? throw new KeyNotFoundException();
        return (await files.ReadAsync(owner, id, photo.Id, ct), photo.Mime);
    }

    private static bool Valid(string field, JsonElement value)
    {
        if (!Fields.Contains(field)) return false;
        if (field == "markerPosition") return value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 2 &&
            value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.Number && Math.Abs(v.GetDouble()) <= 180);
        if (field == "acceptedPeriodicities") return value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 360 &&
            value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n is > 0 and <= 360);
        if (field == "selectedAmenities") return value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 200 &&
            value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String && v.TryGetGuid(out _));
        if (field is "licensePre1951Exempt" or "hasOfficialContract") return value.ValueKind is JsonValueKind.True or JsonValueKind.False;
        if (field == "additionalOwners") return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count is >= 0 and <= 50;
        if (field == "leaseRegime" && value.ValueKind == JsonValueKind.Null) return true;
        return value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 16000;
    }

    public async Task<object> SaveAsync(Guid owner, Guid? id, Guid? revision, IFormCollection form, TrustPolicy policy,
        DateTime now, CancellationToken ct)
    {
        var draft = id.HasValue ? await Find(owner, id.Value, now, ct) : new ListingDraft { Id = Guid.NewGuid(), OwnerId = owner };
        if (id.HasValue) CheckRevision(draft, revision);
        else if (await db.ListingDrafts.CountAsync(d => d.OwnerId == owner && d.ExpiresAt > now, ct) >= 30)
            throw new InvalidDataException("Atingiste o limite de 30 rascunhos. Elimina um para continuar.");
        var json = form["fields"].ToString();
        if (json.Length is 0 or > 60000 || form["assets"].ToString().Length > 12000) throw new InvalidDataException();
        var values = JsonSerializer.Deserialize<SortedDictionary<string, JsonElement>>(json, Json);
        var requests = JsonSerializer.Deserialize<AssetRequest[]>(form["assets"].ToString(), Json);
        if (values == null || values.Any(pair => !Valid(pair.Key, pair.Value)) || requests == null || requests.Length > 36 ||
            requests.Any(r => r == null || !Kinds.Contains(r.Kind) || r.Category?.Length > 80) ||
            requests.Where(r => r.Kind != "photo").GroupBy(r => r.Kind).Any(g => g.Count() > 1))
            throw new InvalidDataException("Revê os campos e ficheiros do rascunho.");
        var prior = id.HasValue ? Read(draft).Assets : [];
        var assets = new List<Asset>();
        var newFiles = new List<DraftBlob>();
        for (var index = 0; index < requests.Length; index++)
        {
            var r = requests[index];
            Asset asset;
            if (r.Id.HasValue)
            {
                asset = prior.SingleOrDefault(a => a.Id == r.Id && a.Kind == r.Kind) ?? throw new InvalidDataException();
            }
            else
            {
                var upload = form.Files.GetFile("file" + index);
                if (upload == null || upload.Length is <= 0 or > 20971520) throw new InvalidDataException("Usa ficheiros até 20 MB.");
                var data = new byte[upload.Length];
                await using var stream = upload.OpenReadStream();
                await stream.ReadExactlyAsync(data, ct);
                var digest = Convert.ToHexString(SHA256.HashData(data));
                var original = prior.FirstOrDefault(a => a.Kind == r.Kind && a.Digest == digest && assets.All(b => b.Id != a.Id));
                if (original != null) asset = original;
                else
                {
                    var mime = await files.InspectAsync(data, r.Kind == "photo", ct);
                    var blob = await files.WriteAsync(owner, draft.Id, data, ct);
                    newFiles.Add(blob);
                    asset = new Asset(blob.Id, r.Kind, null, false, mime, digest, data.Length);
                }
            }
            if (assets.Any(a => a.Id == asset.Id)) throw new InvalidDataException();
            assets.Add(asset with { Category = r.Kind == "photo" ? r.Category : null, Main = r.Kind == "photo" && r.Main });
        }
        if (assets.Sum(a => a.Size) > 100 * 1024 * 1024) throw new InvalidDataException("O rascunho admite até 100 MB.");
        if (!id.HasValue && assets.Count == 0 && !values.Any(pair => pair.Value.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(pair.Value.GetString()) && pair.Key is not ("typology" or "propertyType" or "advanceRentMonths" or
            "condoPaidBy" or "waterPaidBy" or "electricityPaidBy" or "gasPaidBy")) &&
            !values.Any(p => p.Key is "selectedAmenities" or "acceptedPeriodicities" && p.Value.GetArrayLength() > 0))
            throw new InvalidDataException("Preenche pelo menos um campo, por exemplo o título.");
        var contents = new Contents(values, assets);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(contents, Json);
        if (id.HasValue && draft.ExpiresAt <= DateTime.UtcNow) throw new KeyNotFoundException();
        if (id.HasValue && bytes.AsSpan().SequenceEqual(Protector(draft).Unprotect(draft.ProtectedData)))
            return View(draft, contents);
        foreach (var blob in newFiles)
        {
            db.Attach(blob);
            blob.DraftId = draft.Id;
            blob.CleanupAfter = now;
        }
        var removed = prior.Where(old => assets.All(a => a.Id != old.Id)).Select(a => a.Id).ToArray();
        if (removed.Length > 0)
            foreach (var blob in await db.DraftBlobs.Where(b => b.DraftId == draft.Id && removed.Contains(b.Id)).ToListAsync(ct))
                blob.DraftId = null;
        if (!id.HasValue) db.ListingDrafts.Add(draft);
        draft.ProtectedData = Protector(draft).Protect(bytes);
        draft.Touch(now, policy.DraftInactivityDays, policy.DraftWarningDays);
        await db.SaveChangesAsync(ct);
        return View(draft, contents);
    }

    public async Task DeleteAsync(Guid owner, Guid id, Guid revision, DateTime now, CancellationToken ct)
    {
        var draft = await Find(owner, id, now, ct);
        CheckRevision(draft, revision);
        db.ListingDrafts.Remove(draft);
        await db.SaveChangesAsync(ct);
    }

    // Mark for deletion in the same CatalogDbContext.SaveChanges that inserts the property.
    public async Task PrepareConversionAsync(Guid owner, Guid id, Guid revision, CreatePropertyDto dto,
        IDocumentExtractionService extraction, OwnershipReceipts receipts, CancellationToken ct)
    {
        var draft = await Find(owner, id, DateTime.UtcNow, ct);
        CheckRevision(draft, revision);
        var saved = Read(draft);
        foreach (var ownership in saved.Assets.Where(a => a.Kind is "caderneta" or "certidao"))
        {
            var bytes = await files.ReadAsync(owner, id, ownership.Id, ct);
            await files.InspectAsync(bytes, false, ct);
            var ext = ownership.Mime switch { "image/jpeg" => ".jpg", "image/png" => ".png", "image/webp" => ".webp", _ => ".pdf" };
            using var stream = new MemoryStream(bytes, false);
            var data = await extraction.ExtractDataAsync(stream, "document" + ext, ownership.Kind);
            var evidence = receipts.Issue(owner, data);
            if (string.IsNullOrEmpty(evidence.OwnershipReceipt))
                throw new InvalidDataException("Não foi possível rever os titulares. Confirma ou substitui o documento.");
            var previousCount = dto.ExtractedHolders?.Count ?? 0;
            var previous = dto.ExtractedHolders;
            var previousSource = dto.OwnershipReadSource;
            var previousConfidence = dto.OwnershipReadConfidence;
            receipts.Read(owner, evidence.OwnershipReceipt, dto);
            if (dto.OwnershipReadSource == null)
                throw new InvalidDataException("Os dados do imóvel não coincidem com o documento guardado. Revê o rascunho.");
            if (previousCount > (dto.ExtractedHolders?.Count ?? 0))
            {
                dto.ExtractedHolders = previous;
                dto.OwnershipReadSource = previousSource;
                dto.OwnershipReadConfidence = previousConfidence;
            }
        }
        if (draft.ExpiresAt <= DateTime.UtcNow) throw new KeyNotFoundException();
        db.ListingDrafts.Remove(draft);
    }

    [Hangfire.DisableConcurrentExecution(90)]
    public async Task SweepAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var due = await db.ListingDrafts.Where(d => d.ExpiresAt <= now || (d.WarnedAt == null && d.WarnAt <= now))
            .OrderBy(d => d.ExpiresAt).Take(100).ToListAsync(ct);
        foreach (var draft in due)
        {
            try
            {
                if (draft.ExpiresAt <= now) db.ListingDrafts.Remove(draft);
                else
                {
                    var day = TimeZoneInfo.ConvertTimeFromUtc(draft.ExpiresAt, TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon"));
                    await notifications.SendNotificationAsync(draft.OwnerId, "ListingDraftExpiring",
                        $"O teu rascunho de imóvel e os ficheiros privados serão eliminados em {day:dd/MM/yyyy}. Retoma o anúncio para guardar alterações.", draft.Id);
                    draft.WarnedAt = now;
                }
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                db.Entry(draft).State = EntityState.Detached;
                logger.LogWarning("Draft maintenance failed ({Failure})", ex.GetType().Name);
            }
        }
        await files.CleanupAsync(now, ct);
    }
}
