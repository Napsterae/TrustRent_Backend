namespace TrustRent.Modules.Leasing.Models;

public enum RentShareState { Outstanding, Review, Covered, Verified }
public enum RentPunctuality { Unknown, WithinGrace, AfterGrace }

// A covered obligation may lack evidence for personal attribution (e.g. an alternate payer).
public sealed record RentShare(Guid TenantId, decimal Amount, RentShareState State,
    DateTime? ReceiptAt = null, RentPunctuality Timing = RentPunctuality.Unknown);

public static class RentEvidence
{
    // One result per expected payer. Failed attempts never create additional obligations.
    public static IReadOnlyList<RentShare> Evaluate(Lease lease, DateTime dueDate, decimal rent,
        IEnumerable<Payment> attempts, DateTime asOf, DateTime graceDeadline)
    {
        var period = dueDate.Date.AddDays(1 - dueDate.Day);
        var split = lease.CoTenantId.HasValue && lease.TenantSharePercentage.HasValue;
        var rows = attempts.Where(p => p.LeaseId == lease.Id && p.Type == PaymentType.MonthlyRent &&
            RentSchedule.BillingPeriod(p) == period).ToList();
        return RentSchedule.GetExpectedPayers(lease, RentSchedule.PeriodRent(lease, period, rent)).Select(payer =>
        {
            var (id, amount) = payer;
            var review = new RentShare(id, amount, RentShareState.Review);
            var own = rows.Where(p => !split || p.TenantId == id).ToList();
            var receipts = own.Where(p => p.Status is PaymentStatus.Succeeded or
                PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded).ToList();
            if (receipts.Count > 1 || own.Any(p => p.RequiresReconciliation || p.DisputedAmount != 0 ||
                p.DisputeDebits != 0 || p.DisputeStatus is not (null or "won" or "warning_closed") ||
                p.Status is PaymentStatus.Pending or PaymentStatus.Processing))
                return review;

            if (receipts.Count == 0) return new RentShare(id, amount, RentShareState.Outstanding);

            var receipt = receipts[0];
            var observed = RentTiming.ReceiptAt(receipt);
            if (receipt.Status != PaymentStatus.Succeeded || receipt.RefundedAmount != 0 ||
                receipt.TransferReversed != 0 || receipt.Currency != "eur" || receipt.RepairOffset < 0 ||
                receipt.Amount + receipt.RepairOffset != amount || receipt.Amount <= 0 ||
                receipt.DepositAmount != 0 || receipt.AdvanceRentAmount != 0 ||
                (receipt.RentAmount != 0 && receipt.RentAmount != receipt.Amount) ||
                (receipt.AmountReceived.HasValue && receipt.AmountReceived != receipt.Amount) ||
                (receipt.RentDueOn.HasValue && receipt.RentDueOn != DateOnly.FromDateTime(dueDate)) ||
                observed == null || observed.Value.Date > asOf.Date)
                return review;

            if (receipt.TenantId != id || receipt.AmountReceived == null || receipt.RentAmount != receipt.Amount ||
                string.IsNullOrWhiteSpace(receipt.StripePaymentIntentId))
                return new RentShare(id, amount, RentShareState.Covered, observed);

            var timing = observed.Value.Date <= graceDeadline.Date ? RentPunctuality.WithinGrace
                : RentTiming.ConfirmedAfter(receipt, graceDeadline) &&
                  !own.Any(p => p.Status == PaymentStatus.Failed && p.InitiatedAt?.Date <= graceDeadline.Date)
                    ? RentPunctuality.AfterGrace : RentPunctuality.Unknown;
            return new RentShare(id, amount, RentShareState.Verified, observed, timing);
        }).ToList();
    }
}
