using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;

namespace TrustRent.Modules.Leasing.Storage;

public sealed record TemporaryLimits(int CompletionDays, int InactivityDays, int WarningHours, int MaxFiles, int MaxMb);

public sealed class TemporaryFiles(LeasingDbContext db, DocumentArchive archive, IPrivateObjects store)
{
    private static readonly TimeZoneInfo Lisbon = TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon");

    private static DateTime Deadline(DateTime utc, int days)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, Lisbon).AddDays(days);
        if (Lisbon.IsInvalidTime(local)) local = local.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, Lisbon);
    }

    public async Task<DocumentRecord> SaveScannedAsync(Guid application, Purpose purpose, byte[] pdf, string audience,
        TemporaryLimits limits, DateTime now, CancellationToken ct, Guid? replacement = null)
    {
        var record = new DocumentRecord
        {
            ScopeId = application, Purpose = purpose, Audience = audience, CompletionDays = limits.CompletionDays,
            InactivityDays = limits.InactivityDays, WarningHours = limits.WarningHours
        };
        if (record.Area != Container.Temporary || string.IsNullOrWhiteSpace(audience) ||
            limits.MaxFiles is < 1 or > 20 || limits.MaxMb is < 1 or > 20 ||
            limits.CompletionDays is < 1 or > 30 || limits.InactivityDays is < 1 or > 90 ||
            limits.WarningHours < 1 || limits.WarningHours >= 24 * Math.Min(limits.CompletionDays, limits.InactivityDays) ||
            pdf.Length > limits.MaxMb * 1024 * 1024 || !pdf.AsSpan().StartsWith("%PDF-"u8))
            throw new InvalidDataException("Temporary document outside policy.");
        var slots = await db.Documents.AsNoTracking().Where(d => d.ScopeId == application && d.Slot != null)
            .Select(d => new { d.Id, d.Slot, d.Purpose, d.RevokedAt, d.ExpiresAt }).ToListAsync(ct);
        var active = slots.Where(d => d.RevokedAt == null && d.ExpiresAt > now).ToList();
        var replacing = active.Any(d => d.Id == replacement && d.Purpose == purpose);
        if (active.Count >= limits.MaxFiles && !replacing)
            throw new InvalidDataException("Limite de documentos atingido.");
        record.Slot = Enumerable.Range(1, slots.Count + 1).First(s => slots.All(d => d.Slot != s));
        record.ExpiresAt = Deadline(now, limits.InactivityDays);
        record.WarnAt = record.ExpiresAt.Value.AddHours(-limits.WarningHours);
        return await archive.WriteAsync(record, pdf, ct);
    }

    public static bool Available(DocumentRecord file, DateTime now) => file.Area == Container.Temporary &&
        file.State == DocumentState.Ready && file.ExpiresAt > now && file.RevokedAt == null;

    // Apply real application events only. Viewing a file never extends its lifetime.
    public static bool Update(DocumentRecord file, DateTime now, DateTime? completed, bool revoked, DateTime? activity = null)
    {
        if (file.Area != Container.Temporary || file.State == DocumentState.Removed || file.RevokedAt != null) return false;
        if (revoked) file.RevokedAt = now;
        else
        {
            if (file.CompletedAt.HasValue || file.ExpiresAt == null) return false;
            if (completed is DateTime last && last <= now && last < file.ExpiresAt)
            {
                file.CompletedAt = last;
                file.ExpiresAt = Deadline(last, file.CompletionDays);
            }
            else if (activity is DateTime changed && changed <= now && changed < file.ExpiresAt &&
                     Deadline(changed, file.InactivityDays) > file.ExpiresAt)
                file.ExpiresAt = Deadline(changed, file.InactivityDays);
            else return false;
            file.WarnAt = file.ExpiresAt.Value.AddHours(-file.WarningHours);
            file.WarnedAt = null;
            file.WarningRecipients = 0;
        }
        file.Revision = Guid.NewGuid();
        return true;
    }

    public async Task PurgeAsync(DocumentRecord file, DateTime now, CancellationToken ct)
    {
        if (file.Area != Container.Temporary || file.State == DocumentState.Removed || file.Hold ||
            (file.RevokedAt == null && (file.ExpiresAt == null || file.ExpiresAt > now)) ||
            (file.State == DocumentState.Writing && file.CreatedAt > now.AddHours(-1))) return;
        file.State = DocumentState.Removing;
        file.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        try
        {
            await store.DeleteTemporaryAsync(file.Id, ct);
            file.RemovedAt = now;
            file.State = DocumentState.Removed;
            file.Slot = null;
            file.FailedAt = null;
        }
        catch
        {
            file.FailedAt = now;
            throw;
        }
        finally
        {
            file.Revision = Guid.NewGuid();
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    public async Task<byte[]> ReadAsync(DocumentRecord file, string audience, DateTime now, CancellationToken ct)
    {
        if (!Available(file, now) || file.Audience != audience) throw new FileNotFoundException();
        return await archive.ReadCopyAsync(file, Container.Temporary, ct);
    }
}
