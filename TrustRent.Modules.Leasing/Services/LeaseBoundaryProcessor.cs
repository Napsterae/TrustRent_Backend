using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

// Collection runs before daily maintenance. Both paths must agree on who is active today.
public sealed class LeaseBoundaryProcessor(LeasingDbContext db, INotificationService notifications, ILogger logger)
{
    public async Task ProcessAsync(DateTime today)
    {
        var exits = await db.LeaseTerminationRequests.Where(r => r.Status == "Pending" &&
            (r.TerminationType == "EarlyTermination" || r.TerminationType == "HousingNeed") &&
            r.ProposedTerminationDate < today).Select(r => r.Id).ToListAsync();
        foreach (var id in exits)
            await DecideAsync(() => ProcessExitAsync(id, today));

        var ending = await db.Leases.Where(l => l.Status == LeaseStatus.Active && l.EndDate.Date <= today &&
            l.LeaseRegime != LeaseRegime.OpenEnded).Select(l => new { l.Id, l.EndDate }).ToListAsync();
        foreach (var term in ending)
            await DecideAsync(() => ProcessTermAsync(term.Id, term.EndDate));
    }

    private async Task DecideAsync(Func<Task> decide)
    {
        try { await decide(); }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException ||
            ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: "IX_LeaseRenewalNotifications_LeaseId_TermEnd" })
        {
            // Another worker or a participant changed this decision. Recheck only this request or term.
            db.ChangeTracker.Clear();
            await decide();
        }
    }

    private async Task ProcessExitAsync(Guid id, DateTime today)
    {
        var request = await db.LeaseTerminationRequests.SingleOrDefaultAsync(r =>
            r.Id == id && r.Status == "Pending" && r.ProposedTerminationDate < today);
        if (request == null) return;
        var lease = await db.Leases.FindAsync(request.LeaseId);
        if (lease?.Status == LeaseStatus.ManagementEnded) return;
        if (lease == null || lease.Status != LeaseStatus.Active)
        {
            request.Status = "Cancelled";
            request.ProcessedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return;
        }

        var eligible = await LeaseDecisionPolicy.EligibleExitAsync(db, lease, request);
        if (!eligible || await db.LeaseTerminationRequests.AnyAsync(r => r.LeaseId == lease.Id &&
                r.Id != request.Id && (r.Status == "Pending" || r.Status == "NeedsReview")))
        {
            if (request.DisputedAt.HasValue && await LeaseDecisionPolicy.SupportedExitAsync(db, lease, request))
            {
                // A recipient can contest the notice before the sender records service.
                var dispute = await db.LeaseDisputes.SingleOrDefaultAsync(d => d.DecisionId == id && d.ResolvedAt == null);
                if (dispute != null && dispute.HoldFrom == null)
                {
                    dispute.HoldFrom = request.ProposedTerminationDate.Date.AddDays(1);
                    dispute.Version = Guid.NewGuid();
                }
            }
            request.Status = "NeedsReview";
            request.ProcessedByNote = "Verificar o fundamento, os destinatários, a entrega e os prazos.";
            await db.SaveChangesAsync();
            return;
        }

        lease.Status = LeaseStatus.TerminatedEarly;
        lease.UpdatedAt = DateTime.UtcNow;
        request.Status = "Completed";
        request.ProcessedAt = DateTime.UtcNow;
        var text = $"A WeKaza registou o fim do arrendamento por denúncia do inquilino em {request.ProposedTerminationDate:dd/MM/yyyy}.";
        foreach (var recipient in new[] { lease.LandlordId, lease.TenantId })
            db.LegalCommunicationLogs.Add(new LegalCommunicationLog
            {
                LeaseId = lease.Id, TerminationRequestId = request.Id, CommunicationType = "EarlyTerminationCompleted",
                RecipientId = recipient, Content = text, SenderIpAddress = "system", ContentHash = NoticeDeliveryRules.Hash(text)
            });
        await db.SaveChangesAsync();
        await NotifyAsync(lease, "EarlyTerminationCompleted", text);
    }

    private async Task ProcessTermAsync(Guid id, DateTime end)
    {
        var lease = await db.Leases.SingleOrDefaultAsync(l => l.Id == id && l.Status == LeaseStatus.Active &&
            l.EndDate == end && l.LeaseRegime != LeaseRegime.OpenEnded);
        if (lease == null) return;
        // Avoid extending a term past an unresolved, otherwise supported earlier exit.
        if (await db.LeaseDisputes.AnyAsync(d => d.LeaseId == id && d.Kind == "EarlyTermination" &&
            d.ResolvedAt == null && d.HoldFrom <= end)) return;
        var notice = await db.LeaseRenewalNotifications.Where(n => n.LeaseId == lease.Id &&
                (n.TermEnd == lease.EndDate || n.TermEnd == null && !n.Processed))
            .OrderByDescending(n => n.TermEnd.HasValue).ThenByDescending(n => n.NotifiedAt).FirstOrDefaultAsync();
        if (notice is { Processed: true } || notice?.Outcome == "NeedsReview") return;
        var review = notice?.DisputedAt != null;
        var opposed = false;
        if (lease.AllowsRenewal && notice != null)
        {
            foreach (var landlord in new[] { true, false })
            {
                if ((landlord ? notice.LandlordResponse : notice.TenantResponse) != "Cancel") continue;
                var delivery = await LeaseDecisionPolicy.OppositionAsync(db, notice.Id, landlord ? lease.LandlordId : lease.TenantId);
                if (delivery == null) continue;
                if (LeaseDecisionPolicy.Timely(lease, notice, delivery, landlord)) opposed = true;
                else review = true;
            }
        }

        // Preserve the original term if an older worker disabled renewal on a click alone.
        if (!lease.AllowsRenewal && await db.LeaseRenewalNotifications.AnyAsync(n => n.LeaseId == lease.Id &&
                n.Processed && n.Outcome == null && (n.LandlordResponse == "Cancel" || n.TenantResponse == "Cancel")))
            review = true;

        if (notice == null && (lease.AllowsRenewal || review))
        {
            var days = LeaseDecisionPolicy.NoticeDays(lease);
            notice = new LeaseRenewalNotification
            {
                LeaseId = lease.Id, TermEnd = lease.EndDate, LandlordNoticeDays = days.Landlord, TenantNoticeDays = days.Tenant,
                DeadlineDate = lease.EndDate.AddDays(-Math.Max(days.Landlord, days.Tenant))
            };
            db.LeaseRenewalNotifications.Add(notice);
        }

        if (notice != null)
        {
            notice.TermEnd = lease.EndDate;
            notice.Processed = !review;
            notice.Outcome = review ? "NeedsReview" : opposed || !lease.AllowsRenewal ? "NonRenewed" : "Renewed";
            notice.DecisionVersion = Guid.NewGuid();
        }
        if (review)
        {
            await db.SaveChangesAsync();
            await NotifyAsync(lease, "LeaseReview", "A renovação requer análise. Confirma a situação com a outra parte.");
            return;
        }

        var renew = lease.AllowsRenewal && !opposed;
        if (renew) LeaseValidator.Renew(lease);
        else
        {
            lease.Status = LeaseStatus.Expired;
            lease.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync();
        await NotifyAsync(lease, renew ? "LeaseAutoRenewed" : "LeaseExpired", renew
            ? $"O arrendamento foi renovado até {lease.EndDate:dd/MM/yyyy}."
            : $"A WeKaza registou o fim do arrendamento em {lease.EndDate:dd/MM/yyyy}.");
    }

    private async Task NotifyAsync(Lease lease, string type, string text)
    {
        foreach (var recipient in new[] { lease.LandlordId, lease.TenantId })
        {
            try { await notifications.SendNotificationAsync(recipient, type, text, lease.Id); }
            catch (Exception ex) { logger.LogWarning(ex, "Lease decision notification failed for {LeaseId}", lease.Id); }
        }
    }
}
