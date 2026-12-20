using Microsoft.Extensions.Configuration;
using Stripe;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

public record RefundResult(string? Id, string Status);
public interface IActivationRefunds
{
    Task<bool> IsFundedAsync(Lease source, int refundedCents);
    Task<RefundResult> ReconcileAsync(Lease source, ActivationCredit row);
    Task<bool> CloseCheckoutAsync(string intentId);
}

public sealed class ActivationRefunds(IConfiguration config) : IActivationRefunds
{
    private StripeClient Client() => new(config["Stripe:SecretKey"] ?? throw new InvalidOperationException("Stripe unavailable."));

    public async Task<bool> CloseCheckoutAsync(string intentId)
    {
        var intents = new PaymentIntentService(Client());
        var intent = await intents.GetAsync(intentId);
        if (intent.Status is "succeeded" or "processing") return false;
        if (intent.Status == "canceled") return true;
        return (await intents.CancelAsync(intentId)).Status == "canceled";
    }

    private async Task<PaymentIntent?> VerifiedPaymentAsync(Lease source)
    {
        var payment = await new PaymentIntentService(Client()).GetAsync(source.ServiceIntentId,
            new PaymentIntentGetOptions { Expand = ["latest_charge"] });
        var charge = payment.LatestCharge;
        var expected = ActivationLedger.Due(source);
        if (payment.Status != "succeeded" || payment.Currency != "eur" || payment.Id != source.ServiceIntentId ||
            payment.AmountReceived != expected || payment.Metadata?.GetValueOrDefault("type") != "management_activation" ||
            payment.Metadata.GetValueOrDefault("landlord_id") != source.LandlordId.ToString() ||
            payment.Metadata.GetValueOrDefault("lease_id") != source.Id.ToString() ||
            payment.Metadata.GetValueOrDefault("terms") != source.ServiceTermsVersion ||
            charge == null || !charge.Paid || charge.Disputed || charge.AmountCaptured != expected)
            return null;
        return payment;
    }

    public async Task<bool> IsFundedAsync(Lease source, int refundedCents)
    {
        if (source.ServicePaidAt == null || source.ServiceIntentId == null ||
            source.Status != TrustRent.Shared.Models.LeaseStatus.Cancelled) return false;
        var payment = await VerifiedPaymentAsync(source);
        return payment != null && payment.LatestCharge.AmountRefunded == refundedCents;
    }

    public async Task<RefundResult> ReconcileAsync(Lease source, ActivationCredit row)
    {
        var payment = await VerifiedPaymentAsync(source);
        if (payment == null) return new(null, "unverified");
        var charge = payment.LatestCharge;
        var expected = ActivationLedger.Due(source);
        var refunds = new RefundService(Client());
        var key = $"activation-credit-{row.Id:N}";
        // Reconcile by metadata even if a process died after Stripe accepted a request.
        // Never rely on Stripe retaining an idempotency key indefinitely.
        Refund? match = null;
        long other = 0;
        await foreach (var existing in refunds.ListAutoPagingAsync(new RefundListOptions { PaymentIntent = payment.Id }))
        {
            if (existing.Metadata?.GetValueOrDefault("settlement") == key)
            {
                if (match != null || existing.Amount != row.Cents || existing.Currency != "eur" ||
                    row.RefundId != null && existing.Id != row.RefundId) return new(null, "mismatch");
                match = existing;
            }
            else
            {
                if (existing.Metadata?.GetValueOrDefault("settlement")?.StartsWith("activation-credit-") != true)
                    return new(null, "external");
                other += existing.Amount;
            }
        }
        if (match != null) return new(match.Id, match.Status);
        if (row.RefundId != null || other != charge.AmountRefunded || other + row.Cents > expected)
            return new(null, "mismatch");
        var result = await refunds.CreateAsync(new RefundCreateOptions
        {
            PaymentIntent = payment.Id, Amount = row.Cents, Metadata = new() { ["settlement"] = key }
        }, new RequestOptions { IdempotencyKey = key });
        return new(result.Id, result.Status);
    }
}
