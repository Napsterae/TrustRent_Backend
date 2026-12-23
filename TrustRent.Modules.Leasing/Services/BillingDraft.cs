using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

// Provider-neutral input for a future certified issuer. A draft has no fiscal number or issue date.
// Resolve the bill-to account from the source payment server-side before issuing anything.
public sealed record BillingDraft(string Key, string Kind, Guid PaymentId, Guid LeaseId,
    DateOnly MovementDate, long AmountCents, string Currency, string? OriginalKey)
{
    private static string InvoiceKey(Guid id) => $"wekaza:fee:{id:N}";

    public static BillingDraft? Prepare(Payment payment, FinanceMovement line, Guid? original)
    {
        if (payment.Id != line.Id || payment.LeaseId != line.LeaseId || payment.PlatformFee != line.Fee ||
            line.State != "Confirmado" || line.Fee == 0 || payment.Currency != "eur" ||
            payment.RequiresReconciliation || decimal.Round(line.Fee, 2) != line.Fee)
            return null;
        var credit = line.Fee < 0;
        if (credit && (!original.HasValue || payment.Type is not (PaymentType.MonthlyRentRefund or PaymentType.MutualExitRefund)) ||
            !credit && payment.Type is not (PaymentType.InitialPayment or PaymentType.MonthlyRent))
            return null;
        return new(credit ? $"wekaza:credit:{line.Id:N}" : InvoiceKey(line.Id),
            credit ? "credit_note" : "invoice", line.Id, line.LeaseId, line.Date,
            checked((long)(Math.Abs(line.Fee) * 100)), "EUR", credit ? InvoiceKey(original!.Value) : null);
    }
}
