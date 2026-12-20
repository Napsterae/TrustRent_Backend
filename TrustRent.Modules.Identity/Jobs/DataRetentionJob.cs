using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Modules.Identity.Jobs;

public class DataRetentionJob
{
    private readonly IdentityDbContext _db;
    private readonly ILogger<DataRetentionJob> _logger;
    private readonly IRejectedApplicantRetentionService? _rejectedApplicantRetention;

    public DataRetentionJob(
        IdentityDbContext db,
        ILogger<DataRetentionJob> logger,
        IRejectedApplicantRetentionService? rejectedApplicantRetention = null)
    {
        _db = db;
        _logger = logger;
        _rejectedApplicantRetention = rejectedApplicantRetention;
    }

    public async Task RunCleanupAsync()
    {
        _logger.LogInformation("Starting data retention cleanup job");
        var now = DateTime.UtcNow;

        // 1. Purge expired email login codes (30 days after expiry)
        var emailCutoff = now.AddDays(-30);
        var expiredEmailCodes = await _db.EmailLoginCodes
            .Where(x => x.ExpiresAt < emailCutoff)
            .ToListAsync();
        if (expiredEmailCodes.Count > 0)
        {
            _db.EmailLoginCodes.RemoveRange(expiredEmailCodes);
            _logger.LogInformation("Purging {Count} expired email login codes", expiredEmailCodes.Count);
        }

        // 2. Purge expired WhatsApp one-time codes (30 days after expiry)
        var expiredWhatsAppCodes = await _db.WhatsAppOneTimeCodes
            .Where(x => x.ExpiresAt < emailCutoff)
            .ToListAsync();
        if (expiredWhatsAppCodes.Count > 0)
        {
            _db.WhatsAppOneTimeCodes.RemoveRange(expiredWhatsAppCodes);
            _logger.LogInformation("Purging {Count} expired WhatsApp codes", expiredWhatsAppCodes.Count);
        }

        // 3. Clear expired Telegram pending verification data (7 days after expiry)
        var telegramCutoff = now.AddDays(-7);
        var usersWithExpiredTelegram = await _db.Users
            .Where(u => u.TelegramPendingVerificationExpiresAt.HasValue
                        && u.TelegramPendingVerificationExpiresAt < telegramCutoff
                        && (u.TelegramPendingVerificationToken != null
                            || u.TelegramPendingExpectedPhoneNumber != null
                            || u.TelegramPendingVerificationError != null))
            .ToListAsync();

        foreach (var user in usersWithExpiredTelegram)
        {
            user.TelegramPendingVerificationToken = null;
            user.TelegramPendingExpectedPhoneNumber = null;
            user.TelegramPendingVerificationError = null;
            user.TelegramPendingVerificationExpiresAt = null;
        }
        if (usersWithExpiredTelegram.Count > 0)
        {
            _logger.LogInformation("Clearing expired Telegram verification data for {Count} users", usersWithExpiredTelegram.Count);
        }

        // A prior verification date says nothing about the age of a replacement number.
        // Legacy rows get one full window from first observation. A concurrent restage
        // changes PendingPhoneSince and prevents this job from clearing the replacement.
        var stalePhoneCutoff = now.AddDays(-30);
        var pending = await _db.Users.Where(u => u.PendingPhoneNumber != null &&
            (u.PendingPhoneSince == null || u.PendingPhoneSince <= stalePhoneCutoff)).ToListAsync();
        var cleared = 0;
        foreach (var user in pending)
        {
            if (user.PendingPhoneSince == null)
            {
                user.PendingPhoneSince = now;
                continue;
            }
            user.PendingPhoneNumber = null;
            user.PendingPhoneSince = null;
            user.PendingPhoneCountryCode = null;
            user.PendingPhoneContactPlatform = null;
            user.TelegramPendingVerificationToken = null;
            user.TelegramPendingExpectedPhoneNumber = null;
            user.TelegramPendingVerificationError = null;
            user.TelegramPendingVerificationExpiresAt = null;
            cleared++;
        }
        if (cleared > 0) _logger.LogInformation("Clearing stale pending phone data for {Count} users", cleared);

        await _db.SaveChangesAsync();

        // 5. GDPR art. 5(1)(e): purge rejected applicants' PII and income-validation artifacts
        //    after the configured retention window while keeping a minimal audit skeleton.
        await PurgeRejectedApplicantsAsync();

        _logger.LogInformation("Data retention cleanup job completed");
    }

    public async Task<int> PurgeRejectedApplicantsAsync(CancellationToken ct = default)
    {
        if (_rejectedApplicantRetention == null)
            return 0;

        var purgedCount = await _rejectedApplicantRetention.PurgeRejectedApplicantsAsync(ct);
        if (purgedCount > 0)
        {
            _logger.LogInformation("Purged personal data for {Count} rejected applications", purgedCount);
        }

        return purgedCount;
    }
}
