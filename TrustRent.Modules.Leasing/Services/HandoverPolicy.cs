using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class HandoverPolicy
{
    public static bool Confirmed(Lease lease) => lease.LandlordHandoverAt.HasValue &&
        lease.TenantHandoverAt.HasValue && (!lease.CoTenantId.HasValue || lease.CoTenantHandoverAt.HasValue);

    public static string Terms(int days) =>
        $"Após o aviso de fim do arrendamento na WeKaza, as partes dispõem de {days} dias seguidos, a partir do dia seguinte, para confirmar a entrega das chaves ou comunicar problemas. " +
        "Uma contestação da entrega ou da caução suspende a contagem. Sem contestação, no fim do prazo a plataforma regista a entrega como presumida. " +
        "Este registo administrativo não comprova a desocupação ou o estado do imóvel, não autoriza pagamentos ou retenções e não limita o direito de contestar nem altera os prazos legais.";

    public static async Task<bool> UnderReviewAsync(LeasingDbContext db, Guid id, CancellationToken ct = default) =>
        await db.LeaseDisputes.AnyAsync(d => d.LeaseId == id && d.ResolvedAt == null, ct) ||
        await db.LeaseTerminationRequests.AnyAsync(r => r.LeaseId == id &&
            (r.Status == "Pending" || r.Status == "NeedsReview"), ct) ||
        await db.LeaseRenewalNotifications.AnyAsync(n => n.LeaseId == id && !n.Processed && n.DisputedAt != null, ct);

    public static async Task<Payment?> RefundablePaymentAsync(LeasingDbContext db, Guid id)
    {
        if (await db.Payments.AnyAsync(p => p.LeaseId == id && p.Type == PaymentType.DepositRefund &&
            (p.Status != PaymentStatus.Failed || p.FailedRefundVerifiedAt == null)))
            return null;
        // Resolve the original collection before checking eligibility. Filtering out a
        // disputed duplicate first could make the remaining charge look unambiguous.
        var paid = await db.Payments.Where(p => p.LeaseId == id && p.Type == PaymentType.InitialPayment &&
            (p.Status == PaymentStatus.Succeeded || p.Status == PaymentStatus.PartiallyRefunded ||
             p.Status == PaymentStatus.Refunded || p.Status == PaymentStatus.Processing || p.RequiresReconciliation)).Take(2).ToListAsync();
        if (paid.Count != 1) return null;
        var source = paid[0];
        var rentReturned = -await db.Payments.Where(p => p.ExitOriginalId == source.Id &&
            p.Type == PaymentType.MutualExitRefund && p.Status == PaymentStatus.Succeeded).SumAsync(p => p.Amount);
        if (source.Status != (rentReturned > 0 ? PaymentStatus.PartiallyRefunded : PaymentStatus.Succeeded) ||
            source.RequiresReconciliation || source.DepositAmount + rentReturned > source.Amount ||
            source.Currency != "eur" || !source.StripePaymentIntentId.StartsWith("pi_", StringComparison.Ordinal) ||
            source.DepositAmount <= 0 || source.DepositAmount > source.Amount ||
            source.AmountReceived is decimal captured && captured != source.Amount ||
            source.RefundedAmount != rentReturned || source.TransferReversed != rentReturned || source.DisputeDebits != 0 ||
            source.DisputedAmount != 0 || source.DisputeStatus is not (null or "won" or "warning_closed"))
            return null;
        return await db.Leases.AnyAsync(l => l.Id == id && l.LandlordId == source.LandlordId &&
            l.TenantId == source.TenantId) ? source : null;
    }

    public static void Pause(Lease lease, DateOnly today)
    {
        if (lease.HandoverDays == null || Confirmed(lease)) return;
        // A late objection invalidates the platform assumption until the issue is resolved.
        lease.HandoverAssumedAt = null;
        if (lease.HandoverDueOn != null) lease.HandoverPausedOn ??= today;
    }

    public static void Resume(Lease lease, DateOnly today)
    {
        if (lease.HandoverPausedOn is not DateOnly paused || lease.HandoverDueOn is not DateOnly due) return;
        lease.HandoverDueOn = today.AddDays(Math.Max(1, due.DayNumber - paused.DayNumber));
        lease.HandoverPausedOn = null;
    }

    public static async Task ProcessAsync(LeasingDbContext db, DateOnly today, INotificationService notifications,
        ILogger logger, ICatalogAccessService? catalog = null, IEmailService? email = null)
    {
        // Only agreements that included this rule enter the clock. Never infer a physical return.
        var candidates = await db.Leases.Where(l => l.HandoverDays > 0 && l.HandoverAssumedAt == null &&
            l.PropertyReleasedAt == null && l.ManagementEndedAt == null &&
            (l.Status == LeaseStatus.Expired || l.Status == LeaseStatus.TerminatedEarly) &&
            (l.LandlordHandoverAt == null || l.TenantHandoverAt == null ||
                l.CoTenantId != null && l.CoTenantHandoverAt == null)).ToListAsync();
        foreach (var lease in candidates)
        {
            var review = await UnderReviewAsync(db, lease.Id);
            string action;
            string message;
            if (lease.HandoverDueOn == null)
            {
                lease.HandoverDueOn = today.AddDays(lease.HandoverDays!.Value);
                if (review) Pause(lease, today);
                action = "HandoverStarted";
                message = "Fim do arrendamento. Confirma a entrega das chaves ou comunica um problema com a entrega ou a caução. " +
                    (review ? "O prazo está suspenso." : $"Prazo até {lease.HandoverDueOn:dd/MM/yyyy} inclusive, hora de Lisboa.") +
                    " Sem contestação, a entrega será presumida na plataforma. A caução é tratada em separado.";
            }
            else if (review && lease.HandoverPausedOn == null)
            {
                Pause(lease, today);
                action = "HandoverPaused";
                message = "O prazo para registar a entrega está suspenso até à resolução das questões pendentes.";
            }
            else if (!review && lease.HandoverPausedOn != null)
            {
                Resume(lease, today);
                action = "HandoverResumed";
                message = $"O prazo para registar a entrega foi retomado até {lease.HandoverDueOn:dd/MM/yyyy} inclusive.";
            }
            else if (!review && today > lease.HandoverDueOn)
            {
                lease.HandoverAssumedAt = DateTime.UtcNow;
                action = "HandoverAssumed";
                message = "O prazo terminou. A entrega ficou presumida apenas na WeKaza. O imóvel continua privado. A caução não foi movimentada. Comunica qualquer problema no arrendamento.";
            }
            else continue;

            lease.LifecycleVersion = Guid.NewGuid();
            var marker = new LeaseHistory { LeaseId = lease.Id, Action = action, Message = message };
            db.LeaseHistories.Add(marker);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException)
            {
                db.Entry(marker).State = EntityState.Detached;
                await db.Entry(lease).ReloadAsync();
                continue;
            }
            foreach (var participant in new Guid?[] { lease.LandlordId, lease.TenantId, lease.CoTenantId, lease.GuarantorUserId }
                .OfType<Guid>().Distinct())
            {
                try { await notifications.SendNotificationAsync(participant, "lease", message, lease.Id); }
                catch (Exception ex) { logger.LogWarning(ex, "Handover notification failed for {LeaseId}", lease.Id); }
            }
            if (catalog == null || email == null || lease.GuarantorUserId != null || lease.GuarantorRecordId == null) continue;
            try
            {
                var app = await catalog.GetApplicationContextAsync(lease.ApplicationId);
                if (app != null && app.GuarantorRecordId == lease.GuarantorRecordId && !string.IsNullOrWhiteSpace(app.GuarantorGuestEmail))
                    await email.SendEmailAsync(app.GuarantorGuestEmail, "WeKaza · Entrega do imóvel",
                        System.Net.WebUtility.HtmlEncode(message));
            }
            catch (Exception ex) { logger.LogWarning(ex, "Guest handover notification failed for {LeaseId}", lease.Id); }
        }
    }
}
