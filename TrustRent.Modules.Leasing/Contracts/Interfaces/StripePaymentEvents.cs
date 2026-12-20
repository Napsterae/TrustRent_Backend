using Stripe;

namespace TrustRent.Modules.Leasing.Contracts.Interfaces;

public sealed record StripeSuccessTiming(DateTime ConfirmedAt, DateTime ReceivedAt);

public static class StripePaymentEvents
{
    // Store the provider key needed for reconciliation, never payment credentials or raw payloads.
    public static string? Reference(object? payload) => payload switch
    {
        PaymentIntent intent => intent.Id,
        Account account => account.Id,
        Charge charge => charge.Id,
        Refund refund => refund.ChargeId,
        Dispute dispute => dispute.ChargeId,
        Transfer transfer => transfer.SourceTransactionId,
        ApplicationFee fee => fee.ChargeId,
        _ => null
    };

    public static async Task<bool> DispatchAsync(string type, string? id, IStripePaymentService payments,
        IStripeAccountService accounts, DateTime? providerCreatedAt = null, DateTime? receivedAt = null)
    {
        switch (type)
        {
            case "payment_intent.succeeded" or "payment_intent.payment_failed" or "payment_intent.processing"
                or "payment_intent.canceled" or "payment_intent.requires_action":
                StripeSuccessTiming? timing = type == "payment_intent.succeeded" &&
                    providerCreatedAt is DateTime confirmed && receivedAt is DateTime received &&
                    confirmed > DateTime.UnixEpoch && confirmed <= received
                        ? new(confirmed, received) : null;
                await payments.ReconcileIntentAsync(Required(id), timing);
                return true;
            case "charge.refunded" or "charge.refund.updated" or "refund.created" or "refund.updated"
                or "refund.failed" or "charge.dispute.created" or "charge.dispute.updated" or "charge.dispute.closed"
                or "charge.dispute.funds_withdrawn" or "charge.dispute.funds_reinstated"
                or "application_fee.refunded" or "transfer.reversed":
                await payments.ReconcileChargeAsync(Required(id));
                return true;
            case "account.updated":
                await accounts.HandleAccountUpdatedWebhookAsync(Required(id));
                return true;
            default: return false;
        }
    }

    private static string Required(string? id) => string.IsNullOrWhiteSpace(id) || id == "unknown"
        ? throw new InvalidOperationException("Referência Stripe indisponível.") : id;
}
