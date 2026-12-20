using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Modules.Leasing.Services;

public static class PropertySetup
{
    public static async Task<AdvanceRentPolicy> PolicyAsync(LeasingDbContext db) =>
        await db.AdvanceRentPolicies.AsNoTracking().SingleOrDefaultAsync(p => p.Id == 1) ?? new();

    public static async Task<bool> ReadyAsync(IStripeAccountService accounts, Guid owner, Guid? propertyId)
    {
        bool Active(StripeAccountDto? account) => account != null && account.UserId == owner &&
            account.ChargesEnabled && account.PayoutsEnabled && !string.IsNullOrWhiteSpace(account.StripeAccountId);
        if (propertyId.HasValue && Active(await accounts.GetAccountForPropertyAsync(propertyId.Value))) return true;
        return Active(await accounts.GetDefaultAccountAsync(owner));
    }

    public static async Task RemindAsync(LeasingDbContext db, IStripeAccountService accounts,
        ICatalogAccessService catalog, INotificationService notifications, ILogger logger, DateTime now)
    {
        var policy = await PolicyAsync(db);
        if (policy.SetupReminderDays <= 0) return;
        var cutoff = now.AddDays(-policy.SetupReminderDays);
        var due = db.Leases.Where(l => l.Status == TrustRent.Shared.Models.LeaseStatus.AwaitingServiceActivation &&
            l.RequiresServiceActivation && l.ServicePaidAt == null && l.ServiceIntentId == null &&
            (l.LastSetupReminderAt ?? l.UpdatedAt ?? l.CreatedAt) <= cutoff);
        foreach (var row in await due.AsNoTracking().Select(l =>
                     new { l.Id, l.ApplicationId, l.LandlordId, l.PropertyId }).ToListAsync())
        {
            try
            {
                var app = await catalog.GetApplicationContextAsync(row.ApplicationId);
                if (app == null || app.PropertyId != row.PropertyId || app.LandlordId != row.LandlordId ||
                    app.SelectedLeaseId.HasValue && app.SelectedLeaseId != row.Id) continue;
                var issue = Issue(policy, app);
                if (issue == null && await ReadyAsync(accounts, row.LandlordId, row.PropertyId)) continue;
                // Reserve before notifying. A failed delivery can retry at the next interval.
                if (db.Database.IsRelational())
                {
                    if (await due.Where(l => l.Id == row.Id).ExecuteUpdateAsync(update =>
                        update.SetProperty(l => l.LastSetupReminderAt, now)) == 0) continue;
                }
                else
                {
                    var lease = await due.SingleOrDefaultAsync(l => l.Id == row.Id);
                    if (lease == null) continue;
                    lease.LastSetupReminderAt = now;
                    await db.SaveChangesAsync();
                }
                await notifications.SendNotificationAsync(row.LandlordId, "LeaseActivationReminder",
                    issue ?? "Configura a conta de recebimento antes de ativar a gestão do arrendamento.", row.Id);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unable to send setup reminder for lease {LeaseId}", row.Id);
            }
        }
    }

    public static string? Issue(AdvanceRentPolicy policy, ApplicationContext app) =>
        app.AuthorityPending ? "Faltam autorizações dos titulares para este arrendamento." :
        policy.Requirement(app.LeaseRegime, false)?.Issue(app.OwnershipStatus, app.OwnershipReviewedAt,
            app.OwnershipReadAt, app.OwnershipReadSource, app.OwnershipReadConfidence, DateTime.UtcNow);
}
