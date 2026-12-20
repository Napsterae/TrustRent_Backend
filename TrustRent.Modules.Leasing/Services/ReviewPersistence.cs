using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class ReviewPersistence
{
    // Derive the affected accounts before EF forgets deleted rows and previous publication states.
    public static async Task SaveReviewsAsync(this LeasingDbContext db, ITrustScoreService scores)
    {
        var ids = db.ChangeTracker.Entries<Review>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Where(e => e.Entity.Status == ReviewStatus.Published ||
                e.Property(r => r.Status).OriginalValue == ReviewStatus.Published)
            .Select(e => e.Entity.ReviewedUserId).Distinct().Order().ToArray();
        if (ids.Length == 0)
        {
            await db.SaveChangesAsync();
            return;
        }

        // Lock accounts in a stable order even when both directions publish at once.
        await using var tx = db.Database.IsNpgsql() && db.Database.CurrentTransaction == null
            ? await db.Database.BeginTransactionAsync() : null;
        await db.SaveChangesAsync(acceptAllChangesOnSuccess: false);
        foreach (var id in ids) await scores.RecalculateAsync(id);
        if (tx != null) await tx.CommitAsync();
        db.ChangeTracker.AcceptAllChanges();
    }
}
