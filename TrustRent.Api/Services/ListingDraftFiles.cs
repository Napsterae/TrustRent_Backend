using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Leasing.Storage;

namespace TrustRent.Api.Services;

public sealed class ListingDraftFiles(DbContextOptions<CatalogDbContext> options, ApplicationPdfScanner scanner,
    IPrivateObjects? store = null, DocumentKeys? keys = null)
{
    public bool Enabled => store != null && keys != null && scanner.Configured;
    private static string Context(Guid owner, Guid draft, Guid id) => $"listing-draft/{owner:N}/{draft:N}/{id:N}";

    public async Task<string> InspectAsync(byte[] data, bool photo, CancellationToken ct)
    {
        if (!Enabled) throw new InvalidDataException("O armazenamento privado de ficheiros está indisponível.");
        if (!photo && data.AsSpan().StartsWith("%PDF-"u8))
        {
            await scanner.InspectAsync(data, null, ct);
            return "application/pdf";
        }
        var mime = data.AsSpan().StartsWith(new byte[] { 255, 216, 255 }) ? "image/jpeg"
            : data.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "image/png"
            : data.Length > 12 && data.AsSpan().StartsWith("RIFF"u8) && data.AsSpan(8, 4).SequenceEqual("WEBP"u8)
                ? "image/webp" : null;
        if (mime == null || !await scanner.ScanAsync(data, ct))
            throw new InvalidDataException("Ficheiro recusado. Verifica o formato e o conteúdo.");
        return mime;
    }

    public async Task<DraftBlob> WriteAsync(Guid owner, Guid draft, byte[] data, CancellationToken ct)
    {
        if (!Enabled) throw new IOException("Private storage unavailable");
        var blob = new DraftBlob { Id = Guid.NewGuid(), KeyId = keys!.Current, CleanupAfter = DateTime.UtcNow.AddHours(1) };
        // Journal first, so a failed upload or revision conflict cannot leave an untracked object.
        await using var journal = new CatalogDbContext(options);
        journal.DraftBlobs.Add(blob);
        await journal.SaveChangesAsync(ct);
        var encrypted = keys.Seal(blob.KeyId, Context(owner, draft, blob.Id), data);
        await store!.PutAsync(Container.Temporary, blob.Id, encrypted, ct);
        return blob;
    }

    public async Task<byte[]> ReadAsync(Guid owner, Guid draft, Guid id, CancellationToken ct)
    {
        if (store == null || keys == null) throw new IOException("Private storage unavailable");
        await using var db = new CatalogDbContext(options);
        var blob = await db.DraftBlobs.AsNoTracking().SingleOrDefaultAsync(b => b.Id == id && b.DraftId == draft &&
            db.ListingDrafts.Any(d => d.Id == draft && d.OwnerId == owner && d.ExpiresAt > DateTime.UtcNow), ct)
            ?? throw new KeyNotFoundException();
        var encrypted = await store!.GetAsync(Container.Temporary, blob.Id, ct);
        return keys!.Open(blob.KeyId, Context(owner, draft, blob.Id), encrypted);
    }

    public async Task CleanupAsync(DateTime now, CancellationToken ct)
    {
        if (store == null) return;
        await using var db = new CatalogDbContext(options);
        var stale = await db.DraftBlobs.Where(b => b.DraftId == null && b.CleanupAfter <= now)
            .OrderBy(b => b.CleanupAfter).Take(100).ToListAsync(ct);
        foreach (var blob in stale)
        {
            try
            {
                await store!.DeleteTemporaryAsync(blob.Id, ct);
                db.DraftBlobs.Remove(blob);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                blob.CleanupAfter = now.AddMinutes(15);
            }
        }
        await db.SaveChangesAsync(ct);
    }
}
