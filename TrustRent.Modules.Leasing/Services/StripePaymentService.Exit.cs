using Microsoft.EntityFrameworkCore;
using Stripe;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public partial class StripePaymentService
{
    public async Task ReturnExitRentAsync(Guid leaseId, Guid actor, Guid version, Guid originalId,
        decimal amount, Guid? retryOf)
    {
        await using var tx = _db.Database.IsNpgsql() ? await _db.Database.BeginTransactionAsync() : null;
        if (tx != null)
            await _db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM leasing."Leases" WHERE "Id" = {leaseId} FOR UPDATE""");
        var lease = await _db.Leases.SingleOrDefaultAsync(l => l.Id == leaseId) ?? throw new KeyNotFoundException();
        if (lease.LandlordId != actor) throw new UnauthorizedAccessException();
        var exit = await _db.MutualExits.SingleOrDefaultAsync(x => x.LeaseId == leaseId && x.ClosedAt == null);
        var item = exit?.Returns.SingleOrDefault(x => x.PaymentId == originalId);
        if (lease.Status != LeaseStatus.TerminatedEarly || exit?.State != "Completed" || exit.Version != version ||
            item == null || item.Amount != amount || amount <= 0 || decimal.Round(amount, 2) != amount ||
            await HandoverPolicy.UnderReviewAsync(_db, leaseId))
            throw new InvalidOperationException("Revê o acerto, a data de cessação e as questões pendentes.");
        var payment = await _db.Payments.SingleAsync(p => p.Id == originalId);
        var previous = await _db.Payments.Where(p => p.ExitOriginalId == originalId)
            .OrderByDescending(p => p.CreatedAt).FirstOrDefaultAsync();
        var depositReturned = -await _db.Payments.Where(p => p.LeaseId == leaseId &&
            p.Type == PaymentType.DepositRefund && p.Status == PaymentStatus.Succeeded).SumAsync(p => p.Amount);
        if (!item.Initial) depositReturned = 0;
        if (previous?.Id != retryOf || previous != null && previous.FailedRefundVerifiedAt == null ||
            payment.LeaseId != leaseId || payment.TenantId != item.PayerId || payment.LandlordId != actor ||
            payment.Type != (item.Initial ? PaymentType.InitialPayment : PaymentType.MonthlyRent) ||
            payment.Status != (depositReturned > 0 ? PaymentStatus.PartiallyRefunded : PaymentStatus.Succeeded) ||
            payment.Currency != "eur" || !payment.StripePaymentIntentId.StartsWith("pi_", StringComparison.Ordinal) ||
            payment.AmountReceived is decimal captured && captured != payment.Amount ||
            payment.DisputeStatus is not (null or "won" or "warning_closed") ||
            payment.RequiresReconciliation || payment.DisputedAmount != 0 || payment.DisputeDebits != 0 ||
            payment.RefundedAmount != depositReturned || payment.TransferReversed != depositReturned ||
            payment.Amount - payment.DepositAmount < amount)
            throw new InvalidOperationException("Confirma a cobrança original e as devoluções anteriores.");
        var fullFee = amount == payment.Amount && payment.PlatformFee > 0;
        var row = new Models.Payment
        {
            Id = Guid.NewGuid(), LeaseId = leaseId, LandlordId = actor, TenantId = item.PayerId,
            ExitOriginalId = originalId, Type = PaymentType.MutualExitRefund, Status = PaymentStatus.Processing,
            StripePaymentIntentId = $"exit_{Guid.NewGuid():N}", IdempotencyKey = $"exit_{originalId:N}_{retryOf:N}",
            Amount = -amount, PlatformFee = fullFee ? -payment.PlatformFee : 0,
            RentAmount = -amount, LandlordAmount = -amount + (fullFee ? payment.PlatformFee : 0),
            Currency = "eur", CreatedAt = DateTime.UtcNow
        };
        _db.Payments.Add(row);
        lease.LifecycleVersion = lease.BillingVersion = Guid.NewGuid();
        payment.RequiresReconciliation = true;
        _db.LeaseHistories.Add(new LeaseHistory
        {
            LeaseId = leaseId, ActorId = actor, Action = "MutualExitRefund",
            Message = $"Devolução de renda autorizada pelo senhorio · {amount:F2} €.",
            EventData = System.Text.Json.JsonSerializer.Serialize(new { exit.Id, originalId, retryOf, refund = row.Id })
        });
        await _db.SaveChangesAsync();
        if (tx != null) await tx.CommitAsync();
        Refund result;
        try
        {
            result = await StripeCreateRefundAsync(new RefundCreateOptions
            {
                PaymentIntent = payment.StripePaymentIntentId, Amount = checked((long)(amount * 100)),
                ReverseTransfer = true, RefundApplicationFee = fullFee,
                Metadata = new() { ["type"] = "exit_refund", ["wekaza_refund_id"] = row.Id.ToString(),
                    ["trustrent_lease_id"] = leaseId.ToString(), ["original_payment_id"] = payment.Id.ToString() }
            });
        }
        catch (StripeException ex) { throw new InvalidOperationException("A devolução aguarda conferência.", ex); }
        if (result.PaymentIntentId != payment.StripePaymentIntentId || result.Currency != "eur" ||
            result.Amount != amount * 100 || string.IsNullOrWhiteSpace(result.Id))
            throw new InvalidOperationException("A devolução aguarda conferência.");
        row.StripeTransferId = result.Id;
        row.UpdatedAt = DateTime.UtcNow;
        if (result.Status == "succeeded")
        {
            row.Status = PaymentStatus.Succeeded;
            row.PaidAt = DateTime.UtcNow;
            payment.TransferReversed = payment.RefundedAmount = depositReturned + amount;
            payment.FeeRefunded = -row.PlatformFee;
            payment.Status = payment.RefundedAmount == payment.Amount ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        }
        else if (result.Status is "failed" or "canceled") row.Status = PaymentStatus.Failed;
        await _db.SaveChangesAsync();
    }
}
