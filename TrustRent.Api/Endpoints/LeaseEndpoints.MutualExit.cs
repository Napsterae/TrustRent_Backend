using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Endpoints;

public static partial class LeaseEndpoints
{
    public record ExitPreview(DateOnly? Through, decimal? AgreedRent);

    private static async Task<IResult> PreviewMutualExitAsync(Guid leaseId, ExitPreview input,
        LeasingDbContext db, ClaimsPrincipal user, HttpResponse response, CancellationToken ct)
    {
        response.Headers.CacheControl = "private, no-store";
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        var lease = await db.Leases.AsNoTracking().SingleOrDefaultAsync(l => l.Id == leaseId, ct);
        if (lease == null) return Results.NotFound();
        if (!CanManageTerm(lease, actor)) return Results.Forbid();
        if (lease.Status != LeaseStatus.Active || lease.ManagementEndedAt.HasValue)
            return Results.Conflict("O arrendamento não está ativo.");
        var rule = await db.AdvanceRentPolicies.AsNoTracking().SingleAsync(p => p.Id == 1, ct);
        var payments = await db.Payments.AsNoTracking().Where(p => p.LeaseId == leaseId &&
                (p.Type == PaymentType.InitialPayment || p.Type == PaymentType.MonthlyRent))
            .OrderBy(p => p.BillingMonth).ThenBy(p => p.CreatedAt).ToListAsync(ct);
        var today = DateOnly.FromDateTime(LeaseDecisionPolicy.Today);
        var earliest = DateOnly.FromDateTime(lease.StartDate) > today ? DateOnly.FromDateTime(lease.StartDate) : today;
        ExitRentQuote? quote = null;
        if (input.Through is DateOnly day)
        {
            if (day < earliest) return Results.BadRequest("Escolhe uma data a partir do início do arrendamento e não anterior a hoje.");
            try { quote = MutualExitBilling.Quote(lease, rule, day, input.AgreedRent, payments); }
            catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
        }
        return Results.Ok(new
        {
            Mode = rule.MutualExitMode, rule.Revision, Earliest = earliest,
            Latest = DateOnly.FromDateTime(lease.EndDate).AddDays(-1), lease.MonthlyRent, Quote = quote,
            History = payments.Where(p => p.Status != PaymentStatus.Failed).Select(p => new
            {
                p.RentDueOn, p.RentAmount, p.AdvanceRentAmount, p.FirstAdvanceMonth, p.AdvanceMonths,
                Confirmed = p.Status == PaymentStatus.Succeeded && !p.RequiresReconciliation
            })
        });
    }
}
