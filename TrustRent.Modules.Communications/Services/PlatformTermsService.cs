using Microsoft.EntityFrameworkCore;
using Npgsql;
using TrustRent.Modules.Communications.Contracts.Database;
using TrustRent.Modules.Communications.Models;
using TrustRent.Shared.Contracts.DTOs;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Modules.Communications.Services;

public sealed record PlatformTermsStatus(string Version, string BodyHtml, string ContentHash, bool Required);
public sealed record AcceptPlatformTerms(string Version, string ContentHash, bool Accept);

public sealed class PlatformTermsService(CommunicationsDbContext db, ICommunicationContentService content)
{
    private const string Terms = LegalDocumentTypes.TermsOfUse;

    // Guid.Empty represents the first acceptance, including sites using the built-in terms.
    private async Task<(string? Version, Guid Cycle)?> CurrentAsync(CancellationToken ct)
    {
        var current = await db.LegalDocumentVersions.AsNoTracking()
            .Where(d => d.DocumentType == Terms && d.IsCurrent)
            .OrderByDescending(d => d.PublishedAt)
            .Select(d => new { d.Version, d.AcceptanceCycle }).FirstOrDefaultAsync(ct);
        if (current != null) return (current.Version, current.AcceptanceCycle);
        if (await db.LegalDocumentVersions.AnyAsync(d => d.DocumentType == Terms, ct)) return null;
        return (null, Guid.Empty);
    }

    private Task<bool> AcceptedAsync(Guid userId, Guid cycle, CancellationToken ct) =>
        db.PlatformTermsAcceptances.AnyAsync(a => a.UserId == userId && a.AcceptanceCycle == cycle, ct);

    public async Task<bool> CanProceedAsync(Guid userId, CancellationToken ct = default)
    {
        var current = await CurrentAsync(ct);
        return current.HasValue && await AcceptedAsync(userId, current.Value.Cycle, ct);
    }

    private async Task<(PlatformTermsStatus Status, Guid Cycle)?> LoadAsync(Guid userId, CancellationToken ct)
    {
        var current = await CurrentAsync(ct);
        if (current == null) return null;
        var document = await content.GetLegalDocumentAsync(Terms, current.Value.Version, ct);
        if (document == null || !document.IsCurrent || string.IsNullOrWhiteSpace(document.BodyHtml)) return null;
        var required = !await AcceptedAsync(userId, current.Value.Cycle, ct);
        return (new PlatformTermsStatus(document.Version, document.BodyHtml,
            RentalDeclaration.Hash(document.BodyHtml), required), current.Value.Cycle);
    }

    public async Task<PlatformTermsStatus?> StatusAsync(Guid userId, CancellationToken ct = default)
        => (await LoadAsync(userId, ct))?.Status;

    public async Task<bool> AcceptAsync(Guid userId, AcceptPlatformTerms input, CancellationToken ct = default)
    {
        if (!input.Accept) return false;
        // Hold the published version stable from validation through persistence.
        await using var tx = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (tx != null)
            await db.Database.ExecuteSqlRawAsync("""LOCK TABLE communications."LegalDocumentVersions" IN SHARE MODE""", ct);
        var current = await LoadAsync(userId, ct);
        if (current == null || current.Value.Status.Version != input.Version ||
            current.Value.Status.ContentHash != input.ContentHash) return false;
        var (status, cycle) = current.Value;
        if (!status.Required) return true;
        var record = new PlatformTermsAcceptance
        {
            UserId = userId, AcceptanceCycle = cycle, Version = status.Version,
            BodyHtml = status.BodyHtml, ContentHash = status.ContentHash, AcceptedAt = DateTime.UtcNow
        };
        db.PlatformTermsAcceptances.Add(record);
        try
        {
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: not null } pg &&
            pg.ConstraintName.StartsWith("IX_PlatformTermsAcceptances_UserId_", StringComparison.Ordinal))
        {
            // A concurrent submission already recorded the same account and cycle.
            db.Entry(record).State = EntityState.Detached;
        }
        return true;
    }
}
