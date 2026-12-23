using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Endpoints;

public static partial class LeaseEndpoints
{
    private static async Task<IResult> ExitRequestAsync(HttpContext ctx, Func<Guid, Task<IResult>> run)
    {
        ctx.Response.Headers.CacheControl = "private, no-store";
        if (!TryGetUserId(ctx.User, out var actor)) return Results.Unauthorized();
        try { return await run(actor); }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (DbUpdateException) { return Results.Conflict("O processo mudou. Atualiza os dados."); }
        catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
        catch (HttpRequestException) { return Results.Problem("Prestador temporariamente indisponível.", statusCode: 503); }
    }

    public record ExitRefund(Guid Version, Guid PaymentId, decimal Amount, Guid? RetryOf, bool Confirmed);

    private static void MapMutualExits(RouteGroupBuilder group)
    {
        var route = group.MapGroup("/{leaseId:guid}/mutual-exit").RequireAuthorization();
        route.MapGet("", (Guid leaseId, HttpContext ctx, [FromServices] MutualExitWorkflow workflow) =>
            ExitRequestAsync(ctx, async actor => Results.Ok(await workflow.ViewAsync(leaseId, actor))));
        route.MapPost("", (Guid leaseId, HttpContext ctx, [FromServices] MutualExitWorkflow workflow, ExitAction command) =>
            ExitRequestAsync(ctx, async actor => Results.Ok(await workflow.ActAsync(leaseId, actor, command))));
        route.MapPost("/refund", (Guid leaseId, HttpContext ctx,
            [FromServices] TrustRent.Modules.Leasing.Contracts.Interfaces.IStripePaymentService payments, ExitRefund input) =>
            ExitRequestAsync(ctx, async actor =>
            {
                if (!input.Confirmed) return Results.BadRequest("Autoriza expressamente a devolução.");
                await payments.ReturnExitRentAsync(leaseId, actor, input.Version, input.PaymentId, input.Amount, input.RetryOf);
                return Results.NoContent();
            }));
        route.MapGet("/{exitId:guid}/document", (Guid leaseId, Guid exitId, HttpContext ctx, [FromServices] MutualExitWorkflow workflow) =>
            ExitRequestAsync(ctx, async actor => Results.File(await workflow.DocumentAsync(leaseId, actor, exitId),
                "application/pdf", $"WeKaza-cessacao-{exitId:N}.pdf")));
    }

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
            Hash = quote == null ? null : ExitSettlement.Fingerprint(lease, quote, payments),
            Mode = rule.MutualExitMode, rule.Revision, Earliest = earliest,
            Latest = DateOnly.FromDateTime(lease.EndDate).AddDays(-1), lease.MonthlyRent, Quote = quote,
            History = payments.Where(p => p.Status != PaymentStatus.Failed).Select(p => new
            {
                p.RentDueOn, p.RentAmount, p.RepairOffset, p.AdvanceRentAmount, p.FirstAdvanceMonth, p.AdvanceMonths,
                Confirmed = p.Status == PaymentStatus.Succeeded && !p.RequiresReconciliation
            })
        });
    }
}
