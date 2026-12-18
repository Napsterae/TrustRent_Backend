using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class RentDisputePolicy
{
    // Held due dates remain excluded from automatic back-charging and default after resolution.
    public static bool Covers(LeaseDispute dispute, DateTime dueDate) =>
        dispute.HoldFrom is DateTime first && first.Date <= dueDate.Date &&
        (dispute.ResolvedAt == null || DateOnly.FromDateTime(dueDate) <= NoticeDeliveryRules.LocalDate(dispute.ResolvedAt.Value));

    public static bool Held(Lease lease, DateTime dueDate) => lease.Disputes.Any(d => Covers(d, dueDate));

    public static async Task<bool> HeldAsync(LeasingDbContext db, Guid leaseId, DateTime dueDate) =>
        (await db.LeaseDisputes.AsNoTracking().Where(d => d.LeaseId == leaseId && d.HoldFrom <= dueDate)
            .ToListAsync()).Any(d => Covers(d, dueDate));

    public static Task<bool> PendingAsync(LeasingDbContext db, Guid leaseId) =>
        db.LeaseDisputes.AnyAsync(d => d.LeaseId == leaseId && d.HoldFrom != null && d.ResolvedAt == null);

    public static async Task<bool> HeldPaymentAsync(LeasingDbContext db, Payment payment)
    {
        if (payment.Type != PaymentType.MonthlyRent) return false;
        var lease = await db.Leases.AsNoTracking().SingleOrDefaultAsync(l => l.Id == payment.LeaseId);
        return RentSchedule.BillingPeriod(payment) is not DateTime month ||
            (lease != null && await HeldAsync(db, lease.Id, RentSchedule.DueDate(lease, month)));
    }

    public record Offer(DateTime DueDate, decimal Amount, int PreviousAttempts);

    public static async Task<List<Offer>> OffersAsync(LeasingDbContext db, Lease lease, Guid actor, DateTime today)
    {
        var offers = new List<Offer>();
        if (lease.Status != TrustRent.Shared.Models.LeaseStatus.Active || actor != lease.TenantId || lease.CoTenantId != null)
            return offers;

        var first = lease.Disputes.Where(d => d.ResolvedAt == null).Min(d => d.HoldFrom);
        if (!first.HasValue || first > today) return offers;
        var payments = (await db.Payments.AsNoTracking().Where(p => p.LeaseId == lease.Id &&
            p.Type == PaymentType.MonthlyRent).ToListAsync()).ToLookup(RentSchedule.BillingPeriod);
        var increases = await db.RentIncreaseRequests.AsNoTracking().Where(r => r.LeaseId == lease.Id && r.Applied)
            .OrderBy(r => r.EffectiveDate).ToListAsync();
        for (var month = first.Value.AddDays(1 - first.Value.Day); month <= today && month < lease.EndDate; month = month.AddMonths(1))
        {
            var due = RentSchedule.DueDate(lease, month);
            if (due > today || due < first || !RentSchedule.IsBillable(lease, month) ||
                payments[month].Any(p => p.Status != PaymentStatus.Failed)) continue;
            var rent = increases.FirstOrDefault(r => r.EffectiveDate.Date > due)?.CurrentRent ?? lease.MonthlyRent;
            offers.Add(new(due, rent, payments[month].Count()));
        }
        return offers;
    }
}
