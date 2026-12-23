using Microsoft.EntityFrameworkCore;
using Stripe;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

public partial class StripePaymentService
{
    // Both delivery and admin replay read the current provider state, never the stale event status.
    public async Task<string> ReconcileIntentAsync(string intentId, StripeSuccessTiming? timing = null)
    {
        var intent = await StripeGetPaymentIntentAsync(intentId);
        if (intent.Id != intentId) throw new InvalidOperationException("Identificador de pagamento inválido.");
        var payment = await _db.Payments.SingleOrDefaultAsync(p => p.StripePaymentIntentId == intentId);
        if (payment == null && Guid.TryParse(intent.Metadata?.GetValueOrDefault("wekaza_payment_id"), out var reservation))
        {
            payment = await _db.Payments.SingleOrDefaultAsync(p => p.Id == reservation &&
                p.Type == PaymentType.MonthlyRent && p.StripePaymentIntentId.StartsWith("pending_"));
            if (payment != null)
            {
                if (intent.Metadata["trustrent_lease_id"] != payment.LeaseId.ToString() ||
                    intent.Metadata["trustrent_tenant_id"] != payment.TenantId.ToString() ||
                    intent.Metadata["billing_period"] != RentSchedule.BillingPeriod(payment)?.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture))
                    throw new InvalidOperationException("Reserva de pagamento inválida.");
                ValidateIntent(payment, intent);
                payment.StripePaymentIntentId = intentId;
                payment.UpdatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
            }
        }

        if (payment == null)
        {
            if (intent.Metadata?.GetValueOrDefault("type") == "management_activation")
            {
                if (intent.Status == "succeeded") await HandlePaymentSucceededAsync(intentId);
            }
            else if (Guid.TryParse(intent.Metadata?.GetValueOrDefault("trustrent_lease_id"), out var leaseId) &&
                     await _db.Leases.AnyAsync(l => l.Id == leaseId))
                throw new InvalidOperationException("Movimento ainda sem correspondência local.");
            return intent.Status;
        }

        ValidateIntent(payment, intent);
        switch (intent.Status)
        {
            case "succeeded":
                payment.AmountReceived = intent.AmountReceived / 100m;
                if (timing != null && payment.ProviderConfirmedAt == null)
                {
                    payment.ProviderConfirmedAt = timing.ConfirmedAt;
                    payment.WebhookReceivedAt = timing.ReceivedAt;
                }
                payment.MarkedLateAt = null;
                if (_db.Entry(payment).State == EntityState.Modified) await _db.SaveChangesAsync();
                await HandlePaymentSucceededAsync(intent.Id);
                if (intent.LatestChargeId != null) await ReconcileChargeAsync(intent.LatestChargeId);
                break;
            case "processing": await HandlePaymentProcessingAsync(intent.Id); break;
            case "requires_action": await HandlePaymentRequiresActionAsync(intent.Id); break;
            case "canceled": await HandlePaymentCanceledAsync(intent.Id); break;
            case "requires_payment_method" when intent.LastPaymentError != null:
                await HandlePaymentFailedAsync(intent.Id, intent.LastPaymentError.Message);
                break;
        }
        return intent.Status;
    }

    private static void ValidateIntent(Payment payment, PaymentIntent intent)
    {
        ValidateAllocation(payment, intent);
        if (payment.Amount * 100 != intent.Amount || payment.Currency != intent.Currency ||
            (intent.ApplicationFeeAmount ?? 0) != payment.PlatformFee * 100 ||
            (payment.StripeDestination != null && payment.StripeDestination != intent.TransferData?.DestinationId) ||
            (intent.Status == "succeeded" && intent.AmountReceived != intent.Amount))
            throw new InvalidOperationException("O movimento não corresponde ao montante, moeda, taxa ou destino previstos.");
    }

    private static void ValidateAllocation(Payment payment, PaymentIntent intent)
    {
        var metadata = intent.Metadata;
        bool Mismatch(string name, Guid expected) => metadata != null && metadata.TryGetValue(name, out var value)
            && (!Guid.TryParse(value, out var actual) || actual != expected);
        if (Mismatch("trustrent_lease_id", payment.LeaseId) || Mismatch("trustrent_tenant_id", payment.TenantId) ||
            Mismatch("wekaza_payment_id", payment.Id) ||
            (metadata?.TryGetValue("billing_period", out var period) == true &&
             RentSchedule.BillingPeriod(payment) is DateTime month &&
             month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture) != period))
            throw new InvalidOperationException("O pagamento não corresponde ao arrendamento, ao pagador ou ao período.");
    }

    protected virtual Task<Charge> ReadChargeAsync(string id) =>
        new ChargeService().GetAsync(id, new ChargeGetOptions
        {
            Expand = new() { "transfer", "application_fee", "balance_transaction" }
        });

    protected virtual async Task<List<Refund>> ReadRefundsAsync(string chargeId)
    {
        var items = new List<Refund>();
        await foreach (var refund in new RefundService().ListAutoPagingAsync(new RefundListOptions { Charge = chargeId }))
            items.Add(refund);
        return items;
    }

    protected virtual async Task<List<Dispute>> ReadDisputesAsync(string chargeId)
    {
        var items = new List<Dispute>();
        await foreach (var dispute in new DisputeService().ListAutoPagingAsync(new DisputeListOptions { Charge = chargeId }))
            items.Add(dispute);
        return items;
    }

    public async Task ReconcileChargeAsync(string chargeId)
    {
        var charge = await ReadChargeAsync(chargeId);
        if (charge.Id != chargeId || string.IsNullOrEmpty(charge.PaymentIntentId)) return;
        var payment = await _db.Payments.SingleOrDefaultAsync(p => p.StripePaymentIntentId == charge.PaymentIntentId);
        if (payment == null) return;
        if (charge.Currency != payment.Currency || charge.Amount != payment.Amount * 100 || !charge.Paid ||
            charge.AmountCaptured != charge.Amount || (charge.ApplicationFeeAmount ?? 0) != payment.PlatformFee * 100 ||
            (payment.StripeDestination != null && charge.TransferData?.DestinationId != payment.StripeDestination))
            throw new InvalidOperationException("A cobrança não corresponde ao pagamento.");
        if (payment.Status is not (PaymentStatus.Succeeded or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded))
            throw new InvalidOperationException("O pagamento original aguarda confirmação.");
        if (charge.Transfer == null || (payment.PlatformFee > 0 && charge.ApplicationFee == null))
            throw new InvalidOperationException("A transferência ainda não está disponível para conferência.");

        var now = DateTime.UtcNow;
        if (charge.Created > DateTime.UnixEpoch && charge.Created <= now)
            payment.InitiatedAt ??= charge.Created;
        payment.AmountReceived = charge.AmountCaptured / 100m;
        payment.StripeTransferId = charge.TransferId;
        if (charge.BalanceTransaction is { } balance)
            payment.ProcessorCost = balance.Currency == "eur" && balance.Currency == charge.Currency &&
                balance.Amount == charge.Amount && balance.Fee >= 0 && balance.Amount - balance.Fee == balance.Net
                    ? balance.Fee / 100m : null;
        payment.TransferReversed = charge.Transfer.AmountReversed / 100m;
        payment.FeeRefunded = (charge.ApplicationFee?.AmountRefunded ?? 0) / 100m;
        var localReturns = await _db.Payments.Where(p => p.StripePaymentIntentId == $"refund_{payment.Id:N}" ||
            p.ExitOriginalId == payment.Id && p.FailedRefundVerifiedAt == null).ToListAsync();
        var refunds = await ReadRefundsAsync(chargeId);
        var settled = refunds.Where(r => r.Status == "succeeded").Sum(r => r.Amount) / 100m;
        if (refunds.Any(r => r.Currency != payment.Currency || r.PaymentIntentId != payment.StripePaymentIntentId) ||
            settled > payment.Amount || settled < payment.RefundedAmount)
            throw new InvalidOperationException("Os reembolsos ainda não estão conciliados.");
        var failed = new List<Models.Payment>();
        var matched = new HashSet<string>();
        foreach (var refund in localReturns)
        {
            var match = refunds.SingleOrDefault(r => r.Id == refund.StripeTransferId ||
                (refund.StripeTransferId == null && r.Metadata?.GetValueOrDefault("wekaza_refund_id") == refund.Id.ToString()));
            if (match != null && !string.IsNullOrWhiteSpace(match.Id) && -refund.Amount * 100 == match.Amount && matched.Add(match.Id))
            {
                refund.StripeTransferId = match.Id;
                refund.UpdatedAt = now;
                if (match.Status == "succeeded")
                {
                    refund.Status = refund.Type is PaymentType.DepositRefund or PaymentType.MutualExitRefund ? PaymentStatus.Succeeded : PaymentStatus.Refunded;
                    refund.PaidAt ??= match.Created;
                }
                else if (match.Status is "failed" or "canceled" && refund.PaidAt == null)
                {
                    refund.Status = PaymentStatus.Failed;
                    if ((refund.Type == PaymentType.DepositRefund && payment.Type == PaymentType.InitialPayment ||
                         refund.Type == PaymentType.MutualExitRefund) &&
                        match.Metadata?.GetValueOrDefault("wekaza_refund_id") == refund.Id.ToString() &&
                        refunds.All(x => x.Status is "succeeded" or "failed" or "canceled") && charge.AmountRefunded == settled * 100)
                        failed.Add(refund);
                }
            }
        }
        payment.RefundedAmount = settled;
        if (settled > 0)
            payment.Status = settled == payment.Amount ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;

        // A bank dispute is a separate financial movement. It never schedules a second rent charge.
        var disputes = charge.Disputed || payment.DisputeStatus != null ? await ReadDisputesAsync(chargeId) : new List<Dispute>();
        if (charge.Disputed && disputes.Count == 0)
            throw new InvalidOperationException("A contestação ainda não está disponível.");
        var unresolved = disputes.Where(d => d.Status is not ("won" or "warning_closed")).ToList();
        payment.DisputeStatus = unresolved.FirstOrDefault(d => d.Status != "lost")?.Status ??
            unresolved.FirstOrDefault()?.Status ?? disputes.FirstOrDefault()?.Status;
        payment.DisputedAmount = unresolved.Sum(d => d.Amount) / 100m;
        var movements = disputes.SelectMany(d => d.BalanceTransactions ?? new()).ToList();
        payment.DisputeDebits = -movements.Where(tx => tx.Currency == payment.Currency).Sum(tx => tx.Net) / 100m;
        payment.RequiresReconciliation = unresolved.Count > 0 || payment.DisputeDebits != 0 ||
            movements.Any(tx => tx.Currency != payment.Currency) ||
            disputes.Any(d => d.Currency != payment.Currency) ||
            refunds.Any(r => r.Status is "pending" or "requires_action") ||
            localReturns.Any(r => r.PaidAt == null && !failed.Contains(r)) ||
            matched.Count != localReturns.Count || refunds.Any(r => r.Status == "succeeded" && !matched.Contains(r.Id)) ||
            settled != -localReturns.Where(r => !failed.Contains(r)).Sum(r => r.Amount) || settled != payment.TransferReversed ||
            payment.FeeRefunded != -localReturns.Where(r => !failed.Contains(r)).Sum(r => r.PlatformFee) ||
            charge.Transfer.Amount != charge.Amount || (charge.ApplicationFee?.Amount ?? 0) != payment.PlatformFee * 100;
        foreach (var refund in failed.Where(_ => !payment.RequiresReconciliation))
        {
            // Release the unique reservation only after a fresh, complete provider read.
            refund.FailedRefundVerifiedAt = now;
            refund.StripePaymentIntentId = $"failed_refund_{refund.Id:N}";
        }
        payment.UpdatedAt = now;
        await _db.SaveChangesAsync();
    }
}
