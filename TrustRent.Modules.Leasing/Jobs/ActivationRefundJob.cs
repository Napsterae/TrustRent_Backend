using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Jobs;

public sealed class ActivationRefundJob(LeasingDbContext db, IActivationRefunds refunds,
    INotificationService notifications, ILogger<ActivationRefundJob> logger)
{
    [DisableConcurrentExecution(300)]
    public async Task ExecuteAsync()
    {
        var now = DateTime.UtcNow;
        var ids = await db.ActivationCredits.AsNoTracking().Where(c => c.State == CreditState.RefundPending ||
            (c.ExpiresAt <= now && (c.State == CreditState.Choice || c.State == CreditState.Available ||
                c.State == CreditState.Reserved))).Select(c => c.Id).ToListAsync();
        var failed = false;
        foreach (var id in ids)
        {
            try { await ProcessAsync(id, now); }
            catch (DbUpdateConcurrencyException) { /* Reload on the next pass. */ }
            catch (Exception ex)
            {
                failed = true;
                logger.LogWarning("Activation refund {Id} pending ({Failure})", id, ex.GetType().Name);
            }
            finally { db.ChangeTracker.Clear(); }
        }
        if (failed) throw new InvalidOperationException("Activation refund reconciliation incomplete.");
    }

    private async Task ProcessAsync(Guid id, DateTime now)
    {
        var row = await db.ActivationCredits.SingleAsync(c => c.Id == id);
        if (row.State == CreditState.Reserved && row.ExpiresAt <= now)
        {
            var target = await db.Leases.SingleAsync(l => l.Id == row.ReservedFor);
            if (target.Status != LeaseStatus.AwaitingServiceActivation || target.ServicePaidAt != null)
            {
                row.Move(CreditState.Review, now, "Reservation");
                await db.SaveChangesAsync();
                return;
            }
            // Never reuse money against a still-live payment intent.
            if (target.ServiceIntentId != null && !await refunds.CloseCheckoutAsync(target.ServiceIntentId))
            {
                row.Move(CreditState.Review, now, "PendingPayment");
                await db.SaveChangesAsync();
                return;
            }
            target.BillingVersion = Guid.NewGuid();
            await new ActivationLedger(db).ReleaseAsync(target, now);
            await db.SaveChangesAsync();
        }
        if (row.State is CreditState.Available or CreditState.Choice && row.ExpiresAt <= now)
            row.Move(CreditState.RefundPending, now);
        if (row.State != CreditState.RefundPending) return;

        var source = await db.Leases.SingleAsync(l => l.Id == row.SourceLeaseId);
        if (source.Status != LeaseStatus.Cancelled || source.ServicePaidAt == null ||
            string.IsNullOrEmpty(source.ServiceIntentId) || source.LandlordId != row.LandlordId ||
            source.PropertyId != row.PropertyId || row.Cents <= 0 ||
            await db.ActivationCredits.Where(c => c.SourceLeaseId == source.Id).SumAsync(c => c.Cents) != ActivationLedger.Due(source) ||
            await db.ManagementDocuments.AnyAsync(d => (d.LeaseId == row.LeaseId || d.LeaseId == source.Id) &&
                d.Kind == ManagementDocument.Withdrawal) ||
            await db.LeaseDisputes.AnyAsync(d => (d.LeaseId == row.LeaseId || d.LeaseId == source.Id) && d.ResolvedAt == null))
        {
            row.Move(CreditState.Review, now, "Reconciliation");
            await db.SaveChangesAsync();
            return;
        }

        row.RefundStartedAt ??= now;
        row.Move(CreditState.RefundPending, now);
        await db.SaveChangesAsync();
        var result = await refunds.ReconcileAsync(source, row);
        row.RefundId ??= result.Id;
        switch (result.Status)
        {
            case "succeeded" when result.Id != null: row.Move(CreditState.Refunded, now); break;
            case "pending": row.Move(CreditState.RefundPending, now); break;
            default: row.Move(CreditState.Review, now, result.Status); break;
        }
        await db.SaveChangesAsync();
        if (row.State == CreditState.Refunded)
            await notifications.SendNotificationAsync(row.LandlordId, "application",
                $"Reembolso da ativação confirmado no valor de {row.Cents / 100m:F2} €.", source.ApplicationId);
    }
}
