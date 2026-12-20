using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;

namespace TrustRent.Modules.Leasing.Storage;

// A separate context keeps an upload journal even if signing or generation is rolled back.
public sealed class DocumentArchive(DbContextOptions<LeasingDbContext> options, IPrivateObjects objects, DocumentKeys keys)
{
    public static bool IsStored(string? value) => value?.StartsWith("wk1/", StringComparison.Ordinal) == true;

    public static Guid Parse(string locator) =>
        IsStored(locator) && Guid.TryParseExact(locator[4..], "N", out var id)
            ? id : throw new InvalidDataException("Invalid document reference.");

    public Task<DocumentRecord> SaveAsync(Guid leaseId, Purpose purpose, byte[] bytes, Guid? signedId = null,
        CancellationToken ct = default)
    {
        if (purpose is not (Purpose.Original or Purpose.Signed or Purpose.SigningAudit) ||
            (purpose == Purpose.SigningAudit) != signedId.HasValue)
            throw new ArgumentException("Expected an archive document and a matching purpose.");
        return WriteAsync(new DocumentRecord { ScopeId = leaseId, Purpose = purpose, RelatedId = signedId }, bytes, ct);
    }

    internal async Task<DocumentRecord> WriteAsync(DocumentRecord record, byte[] bytes, CancellationToken ct)
    {
        if (record.ScopeId == Guid.Empty || bytes.Length is 0 or > S3PrivateObjects.Limit)
            throw new ArgumentException("Invalid scope or size.");
        await using var db = new LeasingDbContext(options);
        if (record.RelatedId is Guid signedId && !await db.Documents.AnyAsync(d => d.Id == signedId &&
            d.ScopeId == record.ScopeId && d.Purpose == Purpose.Signed && d.State == DocumentState.Ready, ct))
            throw new InvalidOperationException("Signed version unavailable.");
        record.Id = Guid.NewGuid();
        record.KeyId = keys.Current;
        record.CreatedAt = DateTime.UtcNow;
        record.Revision = Guid.NewGuid();
        record.Digest = Convert.ToBase64String(SHA256.HashData(bytes));
        record.Size = bytes.Length;
        var encrypted = keys.Seal(record.KeyId, record.Binding, bytes);
        db.Documents.Add(record);
        await db.SaveChangesAsync(ct);
        try
        {
            await objects.PutAsync(record.Area, record.Id, encrypted, ct);
            await ReadCopyAsync(record, record.Area, ct);
            if (record.Area != Container.Temporary)
            {
                await objects.PutAsync(Container.Recovery, record.Id, encrypted, ct);
                await ReadCopyAsync(record, Container.Recovery, ct);
            }
            record.State = DocumentState.Ready;
            record.VerifiedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return record;
        }
        catch
        {
            record.State = DocumentState.Failed;
            record.FailedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<byte[]> ReadContractAsync(Guid leaseId, string locator, CancellationToken ct = default)
    {
        var id = Parse(locator);
        await using var db = new LeasingDbContext(options);
        var record = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id && d.ScopeId == leaseId &&
            d.State == DocumentState.Ready && (d.Purpose == Purpose.Original || d.Purpose == Purpose.Signed), ct)
            ?? throw new FileNotFoundException("Documento indisponível.");
        return await ReadCopyAsync(record, Container.Contracts, ct);
    }

    internal async Task<byte[]> ReadCopyAsync(DocumentRecord record, Container area, CancellationToken ct)
    {
        var bytes = keys.Open(record.KeyId, record.Binding, await objects.GetAsync(area, record.Id, ct));
        if (bytes.LongLength != record.Size || Convert.ToBase64String(SHA256.HashData(bytes)) != record.Digest)
            throw new InvalidDataException("Document integrity check failed.");
        return bytes;
    }

    // Only an explicit operator recovery can write to an existing primary key.
    public async Task VerifyAsync(Guid id, bool restore = false, CancellationToken ct = default)
    {
        await using var db = new LeasingDbContext(options);
        var record = await db.Documents.SingleAsync(d => d.Id == id && d.State == DocumentState.Ready, ct);
        if (record.Area == Container.Temporary) throw new InvalidOperationException("Temporary document.");
        try
        {
            var backup = await ReadCopyAsync(record, Container.Recovery, ct);
            if (restore)
            {
                await objects.PutAsync(record.Area, id, keys.Seal(record.KeyId, record.Binding, backup), ct);
                record.RestoredAt = DateTime.UtcNow;
            }
            await ReadCopyAsync(record, record.Area, ct);
            record.VerifiedAt = DateTime.UtcNow;
            record.FailedAt = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            record.FailedAt = DateTime.UtcNow;
            throw;
        }
        finally
        {
            await db.SaveChangesAsync(ct);
        }
    }
}
