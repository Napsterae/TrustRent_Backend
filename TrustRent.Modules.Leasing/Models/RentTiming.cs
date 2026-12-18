namespace TrustRent.Modules.Leasing.Models;

public static class RentTiming
{
    // An observed success is an upper bound on confirmation time, even without the webhook.
    public static DateTime? ReceiptAt(Payment p) =>
        p.PaidAt is DateTime local && (p.ProviderConfirmedAt == null || local < p.ProviderConfirmedAt)
            ? local : p.ProviderConfirmedAt;

    // A delayed provider or callback cannot establish personal lateness.
    public static bool ConfirmedAfter(Payment p, DateTime deadline) =>
        p.InitiatedAt is DateTime start && p.ProviderConfirmedAt is DateTime confirmed &&
        start <= confirmed && start.Date > deadline.Date && ReceiptAt(p)?.Date > deadline.Date;
}
