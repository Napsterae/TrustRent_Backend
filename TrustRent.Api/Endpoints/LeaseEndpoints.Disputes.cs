using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Endpoints;

public static partial class LeaseEndpoints
{
    public record DisputeAction(Guid Version, string Action);
    public record VoluntaryPayment(DateOnly DueDate, decimal Amount, bool Confirmed, int PreviousAttempts = 0);

    private static IEnumerable<object> DisputeSummary(Lease lease, Guid actor) =>
        lease.Disputes.Select(d => new
            {
                d.Id, d.Kind, d.Version, d.OpenedAt, d.HoldFrom, d.Proposal, d.ReferredAt, d.Resolution, d.ResolvedAt,
                CanWithdraw = d.OpenedById == actor, MyProposal = d.ProposedById == actor
            });

    private static async Task<IResult> GetDisputesAsync(Guid leaseId, LeasingDbContext db,
        ClaimsPrincipal user, HttpResponse response, CancellationToken ct)
    {
        response.Headers.CacheControl = "private, no-store";
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        var lease = await db.Leases.AsNoTracking().Include(l => l.Disputes.OrderByDescending(d => d.OpenedAt))
            .SingleOrDefaultAsync(l => l.Id == leaseId, ct);
        if (lease == null) return Results.NotFound();
        if (actor != lease.TenantId && actor != lease.LandlordId) return Results.Forbid();
        return Results.Ok(new
        {
            Disputes = DisputeSummary(lease, actor),
            VoluntaryPayments = await RentDisputePolicy.OffersAsync(db, lease, actor, LeaseDecisionPolicy.Today),
            Active = lease.Status == LeaseStatus.Active
        });
    }

    private static async Task<IResult> VoluntaryPaymentAsync(Guid leaseId, VoluntaryPayment input,
        ClaimsPrincipal user, LeasingDbContext db, [FromServices] IStripePaymentService payments, CancellationToken ct)
    {
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        if (!input.Confirmed || input.Amount <= 0) return Results.BadRequest();
        var lease = await db.Leases.AsNoTracking().Include(l => l.Disputes).SingleOrDefaultAsync(l => l.Id == leaseId, ct);
        if (lease == null) return Results.NotFound();
        if (actor != lease.TenantId) return Results.Forbid();
        var due = input.DueDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var offers = await RentDisputePolicy.OffersAsync(db, lease, actor, LeaseDecisionPolicy.Today);
        if (!offers.Contains(new RentDisputePolicy.Offer(due, input.Amount, input.PreviousAttempts))) return Results.Conflict();
        try
        {
            var payment = await payments.PayHeldRentAsync(leaseId, actor, due, input.Amount, input.PreviousAttempts);
            return payment == null ? Results.Conflict() : Results.Ok(new { payment.Id, payment.Status });
        }
        catch (InvalidOperationException) { return Results.Conflict(); }
    }

    private static async Task<IResult> DisputeActionAsync(Guid leaseId, Guid disputeId, DisputeAction input,
        LeasingDbContext db, ClaimsPrincipal user, INotificationService notifications,
        ILoggerFactory loggerFactory, CancellationToken ct)
    {
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        var lease = await db.Leases.SingleOrDefaultAsync(l => l.Id == leaseId, ct);
        if (lease == null) return Results.NotFound();
        if (actor != lease.TenantId && actor != lease.LandlordId) return Results.Forbid();
        var item = await db.LeaseDisputes.SingleOrDefaultAsync(d => d.Id == disputeId && d.LeaseId == leaseId, ct);
        if (item == null) return Results.NotFound();
        if (item.ResolvedAt != null || input.Version != item.Version || lease.Status != LeaseStatus.Active)
            return StaleDelivery();

        var now = DateTime.UtcNow;
        switch (input.Action)
        {
            case "Refer":
                if (item.ReferredAt != null) return Results.Conflict();
                item.ReferredAt = now;
                break;
            case "Continue":
            case "Reassess":
                if (item.Proposal != null) return Results.Conflict();
                item.ProposedById = actor;
                item.Proposal = input.Action;
                break;
            case "Decline":
                if (item.Proposal == null) return Results.Conflict();
                item.Proposal = null;
                item.ProposedById = null;
                break;
            case "Accept":
            case "Withdraw":
                if (input.Action == "Withdraw" && actor != item.OpenedById) return Results.Forbid();
                if (input.Action == "Accept" && (item.Proposal == null || item.ProposedById == actor))
                    return Results.Forbid();
                item.Resolution = input.Action == "Withdraw" ? "Withdrawn" : item.Proposal;
                item.ResolvedAt = now;
                if (!await ReconcileDecisionAsync(db, lease, item, ct)) return Results.Conflict();
                break;
            default:
                return Results.BadRequest();
        }

        item.Version = Guid.NewGuid();
        db.LeaseHistories.Add(new LeaseHistory
        {
            LeaseId = leaseId, ActorId = actor, Action = "Dispute" + input.Action,
            Message = $"Contestação {item.Id}. Registo {item.Resolution ?? item.Proposal ?? input.Action}."
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return StaleDelivery(); }

        var other = actor == lease.LandlordId ? lease.TenantId : lease.LandlordId;
        var text = item.ResolvedAt.HasValue
            ? "Contestação encerrada. Consulta a decisão e confirma os períodos suspensos antes de qualquer acerto."
            : "Há novidades na contestação. Consulta os registos do arrendamento.";
        try { await notifications.SendNotificationAsync(other, "DisputeUpdated", text, leaseId); }
        catch (Exception ex) { loggerFactory.CreateLogger("LeaseDispute").LogWarning(ex, "Dispute notification failed for {Id}", item.Id); }
        return Results.Ok(new { item.Version, item.ResolvedAt, item.Resolution });
    }

    private static void ResetDisputeProposal(LeaseDispute dispute)
    {
        dispute.Proposal = null;
        dispute.ProposedById = null;
        dispute.Version = Guid.NewGuid();
    }

    private static async Task<bool> ReconcileDecisionAsync(LeasingDbContext db, Lease lease, LeaseDispute item, CancellationToken ct)
    {
        // Agreement can retire the challenged notice. Reassessment always repeats the usual delivery checks.
        if (item.Kind == "Renewal")
        {
            var renewal = await db.LeaseRenewalNotifications.SingleOrDefaultAsync(n =>
                n.LeaseId == lease.Id && n.Id == item.DecisionId, ct);
            if (renewal == null || renewal.Processed || renewal.DisputedById != item.OpenedById) return false;
            renewal.DisputedAt = null;
            renewal.DisputedById = null;
            renewal.Outcome = null;
            renewal.DecisionVersion = Guid.NewGuid();
        }
        else
        {
            var request = await db.LeaseTerminationRequests.SingleOrDefaultAsync(r =>
                r.LeaseId == lease.Id && r.Id == item.DecisionId, ct);
            if (request == null || request.DisputedById != item.OpenedById ||
                request.Status is not ("Pending" or "NeedsReview")) return false;
            request.Status = item.Resolution == "Continue" ? "Cancelled" : "Pending";
            request.ProcessedAt = item.Resolution == "Continue" ? item.ResolvedAt : null;
            request.DisputedAt = null;
            request.DisputedById = null;
            request.DecisionVersion = Guid.NewGuid();
        }
        return true;
    }
}
