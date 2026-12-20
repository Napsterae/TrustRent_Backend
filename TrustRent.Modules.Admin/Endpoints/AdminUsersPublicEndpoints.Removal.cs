using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Admin.Endpoints;

public static partial class AdminUsersPublicEndpoints
{
    private static async Task<bool> NeedsReviewAsync(LeasingDbContext db, Guid id, CancellationToken ct)
    {
        var rentals = db.Leases.AsNoTracking().Where(l => l.LandlordId == id || l.TenantId == id ||
            l.CoTenantId == id || l.GuarantorUserId == id);
        var ids = rentals.Select(l => l.Id);
        if (await rentals.AnyAsync(l => l.Status != LeaseStatus.Cancelled && l.Status != LeaseStatus.Expired &&
                l.Status != LeaseStatus.TerminatedEarly && l.Status != LeaseStatus.ManagementEnded, ct) ||
            await db.LeaseDisputes.AnyAsync(d => ids.Contains(d.LeaseId) && d.ResolvedAt == null, ct) ||
            await db.LeaseTerminationRequests.AnyAsync(r => ids.Contains(r.LeaseId) &&
                (r.Status == "Pending" || r.Status == "NeedsReview"), ct) ||
            await db.LeaseRenewalNotifications.AnyAsync(n => ids.Contains(n.LeaseId) && n.DisputedAt != null && !n.Processed, ct) ||
            await db.RentIncreaseRequests.AnyAsync(r => ids.Contains(r.LeaseId) &&
                (r.Status == "Contested" || r.Status == "NeedsReview"), ct) ||
            await db.ActivationCredits.AnyAsync(c => c.LandlordId == id && c.State != CreditState.Applied &&
                c.State != CreditState.Refunded, ct)) return true;

        var exits = db.MutualExits.AsNoTracking().Where(e => ids.Contains(e.LeaseId) && e.ClosedAt == null);
        if (await exits.AnyAsync(e => e.State != "Completed", ct) ||
            await db.Documents.AnyAsync(d => d.Hold && (ids.Contains(d.ScopeId) ||
                rentals.Select(l => l.ApplicationId).Contains(d.ScopeId) || exits.Select(e => e.Id).Contains(d.ScopeId)), ct))
            return true;
        var payments = db.Payments.AsNoTracking().Where(p => p.TenantId == id || p.LandlordId == id || ids.Contains(p.LeaseId));
        if (await payments.AnyAsync(p => p.RequiresReconciliation || p.DisputedAmount > 0 ||
            (p.DisputeStatus != null && p.DisputeStatus != "won" && p.DisputeStatus != "warning_closed") ||
            p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Processing, ct)) return true;

        // A refund that still needs authorization has no payment row yet.
        foreach (var e in await exits.ToListAsync(ct))
            foreach (var item in e.Returns)
                if (!await payments.AnyAsync(p => p.LeaseId == e.LeaseId && p.ExitOriginalId == item.PaymentId &&
                        p.Type == PaymentType.MutualExitRefund && p.Amount == -item.Amount && p.Status == PaymentStatus.Succeeded, ct))
                    return true;

        var deposits = await payments.Where(p => p.Type == PaymentType.InitialPayment && p.DepositAmount > 0 &&
                (p.Status == PaymentStatus.Succeeded || p.Status == PaymentStatus.PartiallyRefunded))
            .Select(p => new { p.Id, p.LeaseId, p.DepositAmount }).ToListAsync(ct);
        foreach (var charge in deposits)
        {
            var paid = -await payments.Where(p => p.LeaseId == charge.LeaseId && p.Type == PaymentType.DepositRefund &&
                p.Status == PaymentStatus.Succeeded).SumAsync(p => p.Amount, ct);
            if (paid == charge.DepositAmount) continue;
            var decision = await db.DepositSettlements.AsNoTracking().SingleOrDefaultAsync(d =>
                d.LeaseId == charge.LeaseId && d.PaymentId == charge.Id && d.SupersededAt == null, ct);
            var lease = await rentals.SingleOrDefaultAsync(l => l.Id == charge.LeaseId, ct);
            if (decision == null || lease == null || !DepositPolicy.Agreed(lease, decision) ||
                decision.Opening != charge.DepositAmount || decision.Deductions + paid != charge.DepositAmount ||
                paid == 0 && decision.RetentionConfirmedAt == null) return true;
        }
        return false;
    }

    private static async Task<IResult?> ReviewBeforeRemovalAsync(Guid id, AdminDbContext admin,
        LeasingDbContext leasing, IAuditLogService audit, HttpContext ctx)
    {
        var ct = ctx.RequestAborted;
        var key = $"/admin/users/{id}";
        var ticket = await admin.SupportTickets.FirstOrDefaultAsync(t => t.Kind == SupportTicketKind.Support &&
            t.Category == "privacy" && t.PagePath == key && t.OpenedByUserId == null &&
            t.State != SupportTicketState.Closed && t.State != SupportTicketState.Resolved, ct);
        if (ticket == null)
        {
            if (!await NeedsReviewAsync(leasing, id, ct)) return null;
            var now = DateTime.UtcNow;
            ticket = new SupportTicket
            {
                Id = Guid.NewGuid(), Category = "privacy", Subject = "Revisão de pedido de apagamento", PagePath = key, SourceChannel = "backoffice",
                State = SupportTicketState.PendingAdmin, Priority = SupportTicketPriority.High, CreatedAt = now
            };
            ticket.Messages.Add(new SupportTicketMessage
            {
                Id = Guid.NewGuid(), TicketId = ticket.Id, IsAdmin = true, AuthorId = GetAdminId(ctx),
                IsInternalNote = true, CreatedAt = now,
                Body = $"Pedido de apagamento da conta {id}. Rever obrigações e restrições. Preservar o acesso essencial. " +
                    "Fechar o pedido não apaga dados. A ação exige nova autorização e verificação."
            });
            admin.SupportTickets.Add(ticket);
            await audit.WriteAsync(GetAdminId(ctx), "user.removal_review", "User", id.ToString(),
                null, System.Text.Json.JsonSerializer.Serialize(new { ticket.Id }), null, ctx);
            await admin.SaveChangesAsync(ct);
        }
        return Results.Conflict(new { code = "review_required", ticketId = ticket.Id,
            error = $"Conta preservada. Pedido em análise no apoio · {ticket.Id}. Mantém-se o acesso atual." });
    }
}
