using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;
using PaymentType = TrustRent.Modules.Leasing.Models.PaymentType;

namespace TrustRent.Modules.Leasing.Services;

public sealed class RentIncreaseProcessor(LeasingDbContext db, IIneCoefficientService rates,
    INotificationService notifications, ILogger<RentIncreaseProcessor> logger)
{
    public async Task ApplyDueAsync(DateTime today)
    {
        // Only new requests explicitly scheduled from an eligible delivery can change billing.
        var ids = await db.RentIncreaseRequests.AsNoTracking().Where(r => r.Status == "Scheduled" &&
            !r.Applied && !r.Contested && r.EffectiveDate <= today).Select(r => r.Id).ToListAsync();
        foreach (var id in ids)
        {
            var request = await db.RentIncreaseRequests.SingleAsync(r => r.Id == id);
            if (request.Status != "Scheduled" || request.Applied || request.Contested || request.EffectiveDate > today)
                continue;
            var lease = await db.Leases.Include(l => l.Disputes).SingleOrDefaultAsync(l => l.Id == request.LeaseId);
            var reason = lease == null ? "Arrendamento indisponível."
                : RentDisputePolicy.Held(lease, request.EffectiveDate) ? "Período de cobrança em análise."
                : await ValidateAsync(lease, request, today);
            try
            {
                if (reason != null || lease == null)
                {
                    request.Status = "NeedsReview";
                    request.ReviewReason = reason;
                    await db.SaveChangesAsync();
                    continue;
                }

                var now = DateTime.UtcNow;
                lease.InitialMonthlyRent ??= lease.MonthlyRent;
                lease.MonthlyRent = request.ProposedRent;
                lease.UpdatedAt = now;
                request.Status = "Effective";
                request.Applied = true;
                request.ProcessedAt = now;
                var text = $"Renda atualizada de {request.CurrentRent:F2} € para {request.ProposedRent:F2} € a partir de {today:dd/MM/yyyy}.";
                foreach (var recipient in new[] { lease.LandlordId, lease.TenantId })
                    db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                    {
                        LeaseId = lease.Id, RentIncreaseRequestId = id, CommunicationType = "RentIncreaseApplied",
                        RecipientId = recipient, Content = text, SentAt = now, SenderIpAddress = "system",
                        ContentHash = NoticeDeliveryRules.Hash(text)
                    });

                // One transaction covers the revision check, lease, request and both audit entries.
                await db.SaveChangesAsync();
                await NotifyAsync(lease.LandlordId, "RentIncreaseApplied", text +
                    $" Confirma com a AT se a atualização exige comunicação até {Jobs.DailyMaintenanceJob.GetTaxRegistrationDeadline(request.EffectiveDate):dd/MM/yyyy}. " +
                    "Se houver revisão das cláusulas com aumento de renda, verifica o Imposto do Selo sobre o aumento.", lease.Id);
                await NotifyAsync(lease.TenantId, "RentIncreaseApplied", text, lease.Id);
                if (LeaseValidator.DepositExceedsCap(lease.MonthlyRent, lease.Deposit))
                    await NotifyAsync(lease.LandlordId, "DepositCapWarning",
                        $"Revê a caução de {lease.Deposit:F2} €. Excede duas rendas mensais (art. 1076.º do Código Civil).", lease.Id);
            }
            catch (DbUpdateConcurrencyException)
            {
                // A competing worker, correction or contest won. Never retry using stale amounts.
                db.ChangeTracker.Clear();
                logger.LogInformation("Rent increase {Id} changed during collection", id);
            }
        }
    }

    private async Task<string?> ValidateAsync(Lease lease, RentIncreaseRequest request, DateTime today)
    {
        if (request.EffectiveDate != today || request.ContestationDeadline >= today)
            return "O vencimento previsto passou ou o prazo de contestação está aberto.";
        var delivery = await db.NoticeDeliveries.AsNoTracking().Include(d => d.Communication)
            .Where(d => d.Communication.RentIncreaseRequestId == request.Id &&
                        d.Communication.CommunicationType == "RentIncreaseNotice")
            .OrderByDescending(d => d.Revision).FirstOrDefaultAsync();
        if (delivery == null || request.DeliveryId != delivery.Id ||
            request.ContestationDeadline != RentIncreasePolicy.Deadline(delivery) ||
            request.EffectiveDate != RentIncreasePolicy.DueAfter(lease, delivery))
            return "A entrega ou os prazos precisam de confirmação.";

        var anchor = (await RentIncreasePolicy.LastAsync(db, lease.Id))?.EffectiveDate ?? lease.StartDate;
        var reason = RentIncreasePolicy.Check(lease, request, delivery, delivery.Communication, anchor.Date, rates);
        if (reason != null) return reason;
        if (await db.RentIncreaseRequests.AnyAsync(r => r.LeaseId == lease.Id && r.Id != request.Id &&
                RentIncreasePolicy.Open.Contains(r.Status)))
            return "Há outro pedido de atualização em aberto.";
        var payments = await db.Payments.AsNoTracking()
            .Where(p => p.LeaseId == lease.Id && p.Type == PaymentType.MonthlyRent)
            .Select(p => new Payment { IdempotencyKey = p.IdempotencyKey, CreatedAt = p.CreatedAt }).ToListAsync();
        return payments.Any(p => RentSchedule.BillingPeriod(p) is not DateTime period || RentSchedule.DueDate(lease, period) == today)
            ? "Já existe uma cobrança para este vencimento." : null;
    }

    private async Task NotifyAsync(Guid recipient, string type, string text, Guid leaseId)
    {
        try { await notifications.SendNotificationAsync(recipient, type, text, leaseId); }
        catch (Exception ex) { logger.LogWarning(ex, "Rent update notification failed for lease {LeaseId}", leaseId); }
    }
}
