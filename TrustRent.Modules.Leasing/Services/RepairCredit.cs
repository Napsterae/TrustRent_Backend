using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class RepairCredit
{
    // The caller reserves this amount together with the payment and Lease.BillingVersion.
    // Only the tenant who paid the supplier can use it. Cash refunds do not reverse the repair.
    public static async Task<decimal> ForCollectionAsync(LeasingDbContext db, Guid lease, Guid tenant, decimal cashLimit)
    {
        if (cashLimit <= 0) return 0;
        var earned = await (from job in db.RepairInvitations
                            join ticket in db.Tickets on job.TicketId equals ticket.Id
                            where ticket.LeaseId == lease && ticket.TenantId == tenant &&
                                job.Stage == RepairStage.Settled && job.TenantPays && job.RentCredit > 0
                            select job.RentCredit).SumAsync();
        if (earned <= 0) return 0;
        var applied = await db.Payments.Where(p => p.LeaseId == lease && p.TenantId == tenant &&
            p.Type == PaymentType.MonthlyRent && (p.Status != PaymentStatus.Failed || p.RequiresReconciliation))
            .SumAsync(p => p.RepairOffset);
        return Math.Clamp(earned - applied, 0, cashLimit);
    }
}
