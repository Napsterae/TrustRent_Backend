using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Catalog.Jobs;

public class GuarantorTokenCleanupJob
{
    private readonly CatalogDbContext _db;
    private readonly ILogger<GuarantorTokenCleanupJob> _logger;

    public GuarantorTokenCleanupJob(CatalogDbContext db, ILogger<GuarantorTokenCleanupJob> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task RunCleanupAsync()
    {
        var now = DateTime.UtcNow;

        // Revoke tokens for guarantors who have submitted data or whose invite has
        // expired. Rows already rejected are terminal and were revoked at reject
        // time — skip them so the job never re-touches them.
        var submittedGuarantors = await _db.Guarantors
            .Where(g => g.GuestAccessToken != null
                        && g.GuestAccessToken != string.Empty
                        && g.InviteStatus != GuarantorInviteStatus.Rejected
                        && (g.InviteStatus == GuarantorInviteStatus.Accepted
                            || g.ExpiresAt < now))
            .ToListAsync();

        foreach (var g in submittedGuarantors)
        {
            // Per-row revocation sentinel, never the empty string: GuestAccessToken
            // is NOT NULL under a UNIQUE index, so writing "" to several rows would
            // collide. The sentinel is deterministic per row, so re-runs are no-ops.
            g.GuestAccessToken = GuarantorService.BuildRevokedToken(g.Id);
        }

        if (submittedGuarantors.Count > 0)
        {
            _logger.LogInformation("Nullified {Count} guarantor access tokens (data submitted or expired)", submittedGuarantors.Count);
        }

        await _db.SaveChangesAsync();
    }
}
