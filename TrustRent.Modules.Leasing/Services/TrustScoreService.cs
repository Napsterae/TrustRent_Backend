using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Identity.Services;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

public sealed class TrustScoreService(IdentityDbContext identity, LeasingDbContext leasing,
    TimeProvider? clock = null) : ITrustScoreService
{
    private DateTime Today => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime.Date;

    private static IQueryable<User> Facts(IdentityDbContext db) => db.Users.AsNoTracking().Where(u => u.AnonymizedAt == null)
        .Select(u => new User
        {
            Id = u.Id, TrustScore = u.TrustScore, IsIdentityVerified = u.IsIdentityVerified,
            IdentityExpiryDate = u.IdentityExpiryDate, IsNoDebtVerified = u.IsNoDebtVerified,
            NoDebtExpiryDate = u.NoDebtExpiryDate, IsAddressVerified = u.IsAddressVerified
        });

    public static async Task<ILookup<Guid, int>> RatingsAsync(LeasingDbContext leasing, Guid[] ids)
    {
        var ratings = await leasing.Reviews.AsNoTracking()
            .Where(r => ids.Contains(r.ReviewedUserId) && r.Status == ReviewStatus.Published &&
                r.ReviewerId != r.ReviewedUserId && r.Rating >= 1 && r.Rating <= 5)
            .Select(r => new { r.Id, r.PairId, r.ReviewedUserId, r.PublishedAt, r.Rating })
            .ToListAsync();

        // One direction per review pair. Legacy unpaired records retain their own identity.
        return ratings.OrderByDescending(r => r.PublishedAt).ThenBy(r => r.Id)
            .DistinctBy(r => (r.ReviewedUserId, Pair: r.PairId == Guid.Empty ? r.Id : r.PairId))
            .ToLookup(r => r.ReviewedUserId, r => r.Rating);
    }

    public Task SaveVerificationAsync(User user) => RefreshAsync(user.Id, user);
    public Task RecalculateAsync(Guid userId) => RefreshAsync(userId, null);

    private async Task RefreshAsync(Guid userId, User? verification)
    {
        // Serialize competing refreshes per user. Save the verification and score in one
        // transaction and read fresh facts even when the caller has a tracked profile.
        var reviewTx = verification == null ? leasing.Database.CurrentTransaction : null;
        await using var linked = reviewTx == null ? null : new IdentityDbContext(
            new DbContextOptionsBuilder<IdentityDbContext>().UseNpgsql(leasing.Database.GetDbConnection()).Options);
        if (linked != null) await linked.Database.UseTransactionAsync(reviewTx!.GetDbTransaction());
        var db = linked ?? identity;
        await using var tx = db.Database.IsNpgsql() && db.Database.CurrentTransaction == null
            ? await db.Database.BeginTransactionAsync() : null;
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT 1 FROM identity."Users" WHERE "Id" = {userId} FOR UPDATE""");
        if (verification != null)
        {
            if (identity.Entry(verification).State == EntityState.Detached)
                throw new InvalidOperationException("Verification requires the current identity context.");
            await identity.SaveChangesAsync();
        }

        var facts = await Facts(db).SingleOrDefaultAsync(u => u.Id == userId);
        if (facts != null)
        {
            var ratings = await RatingsAsync(leasing, [userId]);
            var score = TrustScorePolicy.Calculate(facts, DateOnly.FromDateTime(Today), ratings[userId]);
            var tracked = identity.Users.Local.FirstOrDefault(u => u.Id == userId);
            if (score != facts.TrustScore)
            {
                if (db.Database.IsRelational())
                    await db.Users.Where(u => u.Id == userId && u.AnonymizedAt == null)
                        .ExecuteUpdateAsync(set => set.SetProperty(u => u.TrustScore, score));
                else
                {
                    tracked ??= await identity.Users.SingleAsync(u => u.Id == userId);
                    tracked.TrustScore = score;
                    await identity.SaveChangesAsync();
                }
            }
            if (tracked != null)
            {
                var value = identity.Entry(tracked).Property(u => u.TrustScore);
                value.CurrentValue = value.OriginalValue = score;
                value.IsModified = false;
            }
        }
        if (tx != null) await tx.CommitAsync();
    }

    // Only the due cohort. A missed UTC run can be replayed with its original date.
    public async Task RefreshExpiredAsync(DateTime? runDateUtc = null)
    {
        var end = runDateUtc?.Date ?? Today;
        var start = end.AddDays(-1);
        var due = await Facts(identity).Where(u =>
            (u.IsIdentityVerified && u.IdentityExpiryDate >= start && u.IdentityExpiryDate < end) ||
            (u.IsNoDebtVerified && u.NoDebtExpiryDate >= start && u.NoDebtExpiryDate < end))
            .Select(u => u.Id).ToListAsync();
        foreach (var id in due) await RecalculateAsync(id);
    }

    // Aggregate comparison only. Never return user identifiers or load encrypted profile fields.
    public async Task<TrustComparison> CompareAsync()
    {
        var date = DateOnly.FromDateTime(Today);
        int examined = 0, higher = 0, lower = 0, invalid = 0;
        long largest = 0;
        Guid? last = null;
        while (true)
        {
            var query = Facts(identity);
            if (last.HasValue) query = query.Where(u => u.Id.CompareTo(last.Value) > 0);
            var batch = await query.OrderBy(u => u.Id).Take(500).ToListAsync();
            if (batch.Count == 0) break;
            var ratings = await RatingsAsync(leasing, batch.Select(u => u.Id).ToArray());
            foreach (var user in batch)
            {
                var score = TrustScorePolicy.Calculate(user, date, ratings[user.Id]);
                examined++;
                if (score > user.TrustScore) higher++;
                if (score < user.TrustScore) lower++;
                if (user.TrustScore is < 0 or > 100) invalid++;
                largest = Math.Max(largest, Math.Abs((long)user.TrustScore - score));
            }
            last = batch[^1].Id;
        }
        return new TrustComparison(date, examined, higher, lower, invalid, largest);
    }
}

public record TrustComparison(DateOnly DateUtc, int Examined, int Higher, int Lower,
    int OutsideRange, long LargestChange);
