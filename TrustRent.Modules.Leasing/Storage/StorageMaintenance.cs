using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Security;

namespace TrustRent.Modules.Leasing.Storage;

public sealed class StorageMaintenance(LeasingDbContext db, DocumentArchive archive)
{
    [Hangfire.DisableConcurrentExecution(300)]
    public async Task ScheduledVerificationAsync(CancellationToken ct)
    {
        if (await VerifyAllAsync(ct) != 0)
            throw new InvalidOperationException("Archive copy verification failed. Review storage status.");
    }

    public async Task<int> VerifyAllAsync(CancellationToken ct)
    {
        var ids = await db.Documents.AsNoTracking().Where(d => d.State == DocumentState.Ready &&
            (d.Purpose == Purpose.Original || d.Purpose == Purpose.Signed || d.Purpose == Purpose.SigningAudit))
            .Select(d => d.Id).ToListAsync(ct);
        var failures = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try { await archive.VerifyAsync(id, ct: ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.WriteLine($"Storage verification failed for {id:N} ({ex.GetType().Name})");
                failures++;
            }
        }
        return failures;
    }

    // Only migrate a fully consistent set. Leave the local originals on disk for rollback.
    public async Task<string> ReconcileAsync(Guid leaseId, string root, bool apply, CancellationToken ct)
    {
        await using var tx = apply && db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct) : null;
        var lease = await db.Leases.Include(l => l.Signatures).SingleAsync(l => l.Id == leaseId, ct);
        var finalPath = lease.ContractFilePath;
        if (string.IsNullOrEmpty(finalPath)) throw new InvalidDataException("Missing contract reference.");
        var signatures = lease.Signatures.Where(s => s.SignedFilePath != null).ToList();
        var signed = signatures.Count > 0;
        var originalPath = lease.OriginalContractPath ?? (signed ? null : finalPath);
        if (originalPath == null || (!signed && (lease.ContractSignedAt != null || originalPath != finalPath)) ||
            signatures.Any(s => !s.Signed || s.SignedFilePath != finalPath || s.SignedFileHash != signatures[0].SignedFileHash))
            throw new InvalidDataException("Inconsistent version references.");
        var stored = DocumentArchive.IsStored(finalPath);
        if (stored != DocumentArchive.IsStored(originalPath))
            throw new InvalidDataException("Mixed storage references.");

        async Task<byte[]> Read(string path, Purpose purpose, string? digest)
        {
            byte[] data;
            if (stored)
            {
                var id = DocumentArchive.Parse(path);
                if (!await db.Documents.AnyAsync(d => d.Id == id && d.Purpose == purpose && d.ScopeId == leaseId, ct))
                    throw new InvalidDataException("Mismatched archive reference.");
                data = await archive.ReadContractAsync(leaseId, path, ct);
            }
            else data = await LocalAsync(root, leaseId, path, ct);
            ContractEvidence.RequireHash(data, digest);
            return data;
        }

        var original = await Read(originalPath, Purpose.Original, lease.ContractFileHash);
        var final = signed ? await Read(finalPath, Purpose.Signed, signatures[0].SignedFileHash) : null;
        byte[]? audit = null;
        if (signed)
        {
            var events = await db.LeaseHistories.AsNoTracking().Where(h => h.LeaseId == leaseId &&
                h.Action == "ProviderSignatureRecorded" && h.EventData != null).Select(h => h.EventData).ToListAsync(ct);
            string? digest = null;
            foreach (var json in events)
            {
                using var data = JsonDocument.Parse(json!);
                if (data.RootElement.TryGetProperty("AuditSha256", out var value) && value.GetString() is string hash)
                    digest = hash;
            }
            if (stored && digest != null)
            {
                var related = DocumentArchive.Parse(finalPath);
                var record = await db.Documents.AsNoTracking().SingleAsync(d => d.ScopeId == leaseId &&
                    d.Purpose == Purpose.SigningAudit && d.RelatedId == related && d.State == DocumentState.Ready, ct);
                audit = await archive.ReadCopyAsync(record, Container.Evidence, ct);
                ContractEvidence.RequireHash(audit, digest);
            }
            if (!stored && (digest != null || File.Exists(finalPath + ".audit.enc")))
            {
                var ciphertext = await LocalAsync(root, leaseId, finalPath + ".audit.enc", ct);
                var text = EncryptionHelperV2.Decrypt(Encoding.UTF8.GetString(ciphertext));
                audit = Encoding.UTF8.GetBytes(text ?? throw new InvalidDataException());
                ContractEvidence.RequireHash(audit, digest);
            }
            if (lease.SignatureProvider == "Documenso" && digest == null)
                throw new InvalidDataException("Review missing signing audit before migration.");
        }
        if (stored || !apply) return stored ? "archived" : "local";
        var first = await archive.SaveAsync(leaseId, Purpose.Original, original, ct: ct);
        var last = first;
        if (final != null)
        {
            last = await archive.SaveAsync(leaseId, Purpose.Signed, final, ct: ct);
            if (audit != null) await archive.SaveAsync(leaseId, Purpose.SigningAudit, audit, last.Id, ct);
            foreach (var signature in signatures) signature.SignedFilePath = last.Locator;
        }
        lease.OriginalContractPath = first.Locator;
        lease.ContractFilePath = last.Locator;
        await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
        return "migrated";
    }

    private static async Task<byte[]> LocalAsync(string root, Guid lease, string path, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(Path.GetFullPath(root), full);
        var parts = relative.Split(Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(relative) || parts.Length is < 2 or > 3 || (parts.Length == 3 && parts[0] != "signed") ||
            !Guid.TryParse(parts[^2], out var scope) || scope != lease ||
            parts.Any(p => p == "..") || (!full.EndsWith(".pdf") && !full.EndsWith(".pdf.audit.enc")))
            throw new InvalidDataException("Unknown legacy file layout.");
        var current = Path.GetFullPath(root);
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Linked documents require review.");
        }
        if (new FileInfo(full).Length is <= 0 or > S3PrivateObjects.Limit)
            throw new InvalidDataException("Invalid document size.");
        return await File.ReadAllBytesAsync(full, ct);
    }
}
