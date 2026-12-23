using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Endpoints;

public static class FinanceEndpoints
{
    public record Input(Guid Id, Guid LeaseId, string Category, decimal Amount, DateOnly OccurredOn,
        string Description, DateOnly? RentPeriod, bool CoTenant = false);

    private static Guid Actor(HttpContext ctx) => Guid.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? ctx.User.FindFirstValue("sub")!);

    private static async ValueTask<object?> Guard(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "private, no-store";
        try { return await next(context); }
        catch (InvalidDataException) { return Results.BadRequest(new { error = "Não foi possível validar o PDF." }); }
        catch (IOException) { return Results.StatusCode(503); }
        catch (System.Net.Sockets.SocketException) { return Results.StatusCode(503); }
        catch (DbUpdateConcurrencyException) { return Results.Conflict(); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        { return Results.Conflict(new { error = "Movimento já registado. Atualiza o extrato." }); }
    }

    public static void MapFinanceEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/finance").RequireAuthorization().AddEndpointFilter(Guard);
        group.MapGet("/statement", StatementAsync);
        group.MapPost("/entries", (Input input, HttpContext ctx, LeasingDbContext db, CancellationToken ct) =>
            AddAsync(input, Actor(ctx), db, null, ct)).RequireRateLimiting("application-documents");
        group.MapPost("/finance-evidence", async (HttpContext ctx, LeasingDbContext db, IApplicationPdfScanner scanner, CancellationToken ct) =>
        {
            if (ctx.Request.Headers["X-WeKaza-Document"] != "1") return Results.BadRequest();
            Input? input;
            try
            {
                var data = Uri.UnescapeDataString(ctx.Request.Headers["X-Finance-Entry"].ToString());
                input = JsonSerializer.Deserialize<Input>(data, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            }
            catch (JsonException) { return Results.BadRequest(); }
            if (input == null) return Results.BadRequest();
            return await AddAsync(input, Actor(ctx), db, async () =>
            {
                var bytes = await ApplicationDocumentEndpoints.ParsePdfAsync(ctx.Request, 5 * 1024 * 1024, ct);
                await scanner.InspectAsync(bytes, null, ct);
                return bytes;
            }, ct);
        }).RequireRateLimiting("application-documents");
        group.MapGet("/entries/{id:guid}/file", async (Guid id, HttpContext ctx, LeasingDbContext db, CancellationToken ct) =>
        {
            var actor = Actor(ctx);
            var body = await (from e in db.Set<FinanceEntry>()
                              join pdf in db.Set<FinanceEvidence>() on e.Id equals pdf.Id
                              where e.Id == id && e.AuthorId == actor && e.ClosedAt == null
                              select pdf.Content).SingleOrDefaultAsync(ct);
            return body == null ? Results.NotFound() : Results.File(Convert.FromBase64String(body), "application/pdf", "comprovativo.pdf");
        });
        group.MapPost("/entries/{id:guid}/{action}", (Guid id, string action, HttpContext ctx, LeasingDbContext db,
            CancellationToken ct) => DecideAsync(id, action, Actor(ctx), db, ct));
        app.MapGet("/api/admin/finance/overview", OverviewAsync).AddEndpointFilter(Guard)
            .RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsRead));
    }

    private static async Task<IResult> StatementAsync(int year, string role, HttpContext ctx,
        LeasingDbContext db, ICatalogAccessService catalog, CancellationToken ct)
    {
        if (role is not ("landlord" or "tenant") || year < 2000 || year > LeaseDecisionPolicy.Today.Year + 1)
            return Results.BadRequest();
        var actor = Actor(ctx);
        var owner = role == "landlord";
        var leases = await db.Leases.AsNoTracking().Include(l => l.Disputes)
            .Where(l => (owner ? l.LandlordId == actor : l.TenantId == actor || l.CoTenantId == actor) &&
                (l.Status == LeaseStatus.Active || l.Status == LeaseStatus.Expired || l.Status == LeaseStatus.TerminatedEarly ||
                 l.Status == LeaseStatus.ManagementEnded || owner && l.ServicePaidAt != null))
            .OrderByDescending(l => l.StartDate).ToListAsync(ct);
        var withdrawn = leases.Where(l => l.Status == LeaseStatus.ManagementEnded).Select(l => l.Id).ToArray();
        var activated = await db.LeaseHistories.AsNoTracking().Where(h => withdrawn.Contains(h.LeaseId) &&
            h.Action == "LeaseActivatedAfterPayment").Select(h => h.LeaseId).Distinct().ToListAsync(ct);
        bool Abandoned(Lease l) => l.Status == LeaseStatus.ManagementEnded && !activated.Contains(l.Id);
        leases.RemoveAll(l => Abandoned(l) && (!owner || l.ServicePaidAt == null));
        var names = new Dictionary<Guid, string?>();
        foreach (var id in leases.Select(l => l.PropertyId).Distinct())
            names[id] = (await catalog.GetPropertyContextAsync(id))?.Title;
        var statement = await FinanceLedger.ReadAsync(db, leases, actor, owner, year, ct);
        return Results.Ok(new
        {
            statement.Lines, statement.Balances, categories = FinanceLedger.Categories, external = FinanceLedger.External,
            leases = leases.Select(l => new { l.Id, l.PropertyId, title = names[l.PropertyId],
                start = DateOnly.FromDateTime(l.StartDate), closed = FinanceLedger.Closed(l),
                writable = !Abandoned(l) && (l.Status == LeaseStatus.Active || FinanceLedger.Closed(l)),
                split = owner && l.CoTenantId.HasValue && l.TenantSharePercentage.HasValue })
        });
    }

    public static async Task<IResult> AddAsync(Input input, Guid actor, LeasingDbContext db,
        Func<Task<byte[]>>? read, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(LeaseDecisionPolicy.Today);
        var external = input.Category == FinanceLedger.External;
        if (input.Id == Guid.Empty || input.Amount is <= 0 or > 99999999 || decimal.Round(input.Amount, 2) != input.Amount ||
            input.Description?.Trim().Length is not (>= 2 and <= 240) || input.OccurredOn > today ||
            input.OccurredOn.Year < 2000 || external != input.RentPeriod.HasValue ||
            !external && !FinanceLedger.Categories.Contains(input.Category))
            return Results.BadRequest(new { error = "Confirma a data, a descrição, a categoria e o valor." });

        var lease = await db.Leases.AsNoTracking().SingleOrDefaultAsync(l => l.Id == input.LeaseId &&
            (l.LandlordId == actor || l.TenantId == actor || l.CoTenantId == actor), ct);
        if (lease == null || lease.Status != LeaseStatus.Active && !FinanceLedger.Closed(lease)) return Results.NotFound();

        if (await AbandonedAsync(db, lease, ct)) return Results.Conflict();

        var entry = new FinanceEntry { Id = input.Id, LeaseId = lease.Id, AuthorId = actor, OccurredOn = input.OccurredOn,
            Description = input.Description.Trim(), Amount = input.Amount, Category = input.Category, RentPeriod = input.RentPeriod };
        if (input.RentPeriod is DateOnly month)
        {
            var period = month.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            var payer = actor == lease.LandlordId ? input.CoTenant ? lease.CoTenantId : lease.TenantId : actor;
            if (month.Day != 1 || month.Year < 2000 || month > today || !RentSchedule.IsBillable(lease, period) ||
                DateOnly.FromDateTime(RentSchedule.DueDate(lease, period)) > today ||
                payer == null || !RentSchedule.GetExpectedPayers(lease, lease.MonthlyRent).Any(s => s.TenantId == payer && s.Amount > 0))
                return Results.BadRequest(new { error = "Escolhe um mês de renda regular e um pagador válido." });
            entry.PayerId = payer;
            if (await ConflictAsync(db, lease, entry, ct)) return Conflict();
            if (await db.Set<FinanceEntry>().AnyAsync(e => e.LeaseId == entry.LeaseId && e.RentPeriod == month &&
                e.PayerId == payer && e.ClosedAt == null, ct))
                return Results.Conflict(new { error = "Este mês já tem uma comunicação para este pagador." });
        }
        if (read != null)
        {
            var pdf = await read();
            db.Add(new FinanceEvidence { Id = input.Id, Content = Convert.ToBase64String(pdf) });
            entry.HasProof = true;
        }
        db.Add(entry);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<bool> AbandonedAsync(LeasingDbContext db, Lease lease, CancellationToken ct) =>
        lease.Status == LeaseStatus.ManagementEnded && !await db.LeaseHistories.AsNoTracking()
            .AnyAsync(h => h.LeaseId == lease.Id && h.Action == "LeaseActivatedAfterPayment", ct);

    private static IResult Conflict() => Results.Conflict(new { error = "Há um movimento da WeKaza a conferir para este mês. Contacta o apoio." });

    private static async Task<bool> ConflictAsync(LeasingDbContext db, Lease lease, FinanceEntry entry, CancellationToken ct)
    {
        if (entry.RentPeriod is not DateOnly month) return true;
        var period = month.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        if (!RentSchedule.IsBillable(lease, period)) return true;
        // A completed tenant notice does not replace the original contractual EndDate.
        // Recheck on confirmation as the notice may have completed since the report.
        if (lease.Status == LeaseStatus.TerminatedEarly && lease.MutualThrough == null)
        {
            var due = RentSchedule.DueDate(lease, period);
            if (!await db.LeaseTerminationRequests.AnyAsync(r => r.LeaseId == lease.Id &&
                r.Status == "Completed" && r.ProposedTerminationDate >= due, ct)) return true;
        }
        return FinanceLedger.Overlaps(lease, entry, await db.Payments.AsNoTracking().Where(p => p.LeaseId == entry.LeaseId &&
            p.Type == PaymentType.MonthlyRent).ToListAsync(ct));
    }

    public static async Task<IResult> DecideAsync(Guid id, string action, Guid actor, LeasingDbContext db, CancellationToken ct)
    {
        var e = await db.Set<FinanceEntry>().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (e == null) return Results.NotFound();
        var l = await db.Leases.AsNoTracking().SingleAsync(x => x.Id == e.LeaseId, ct);
        if (actor != e.AuthorId && (e.PayerId == null || actor != e.PayerId && actor != l.LandlordId))
            return Results.NotFound();
        if (e.PayerId != null && (e.PayerId != l.TenantId && e.PayerId != l.CoTenantId ||
            e.AuthorId != e.PayerId && e.AuthorId != l.LandlordId)) return Results.Conflict();
        if (e.AcceptedAt != null || e.ClosedAt != null) return Results.Conflict();
        if (action == "close")
        {
            e.ClosedAt = DateTime.UtcNow;
            e.ClosedBy = actor;
        }
        else if (action == "accept" && e.PayerId != null && actor != e.AuthorId && FinanceLedger.Closed(l))
        {
            if (await AbandonedAsync(db, l, ct) || await ConflictAsync(db, l, e, ct)) return Conflict();
            e.AcceptedAt = DateTime.UtcNow;
            e.AcceptedBy = actor;
        }
        else return Results.Conflict();
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    public static async Task<IResult> OverviewAsync(int year, LeasingDbContext db, CancellationToken ct)
    {
        if (year < 2000 || year > LeaseDecisionPolicy.Today.Year) return Results.BadRequest();
        var lisbon = TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon");
        var from = TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, 1, 1), lisbon);
        var until = from.AddYears(1);
        var payments = await db.Payments.AsNoTracking().Where(p =>
            (p.ProviderConfirmedAt ?? p.PaidAt ?? p.CreatedAt) >= from &&
            (p.ProviderConfirmedAt ?? p.PaidAt ?? p.CreatedAt) < until).ToListAsync(ct);
        var byId = payments.ToDictionary(p => p.Id);
        // A January refund can refer to a December charge. Never infer the source from lease or amount alone.
        var sources = payments.Where(p => p.Amount < 0).Select(FinanceLedger.SourcePayment).OfType<Guid>()
            .Where(id => !byId.ContainsKey(id)).Distinct().ToArray();
        if (sources.Length > 0)
            foreach (var original in await db.Payments.AsNoTracking().Where(p => sources.Contains(p.Id)).ToListAsync(ct))
                byId.Add(original.Id, original);
        var lines = payments.Select(p => FinanceLedger.ReviewedLine(p, true, byId)).ToList();
        var activations = await db.Leases.AsNoTracking().Where(l => l.RequiresServiceActivation &&
            l.ServicePaidAt >= from && l.ServicePaidAt < until).ToListAsync(ct);
        lines.AddRange(activations.Select(l => FinanceLedger.ActivationLine(l, l.ServicePaidAt!.Value)));
        var refunds = await db.ActivationCredits.AsNoTracking().Where(c => c.State == CreditState.Refunded &&
            c.UpdatedAt >= from && c.UpdatedAt < until).ToListAsync(ct);
        lines.AddRange(refunds.Select(FinanceLedger.CreditLine));
        var external = await db.Set<FinanceEntry>().AsNoTracking().Where(e => e.RentPeriod != null &&
            e.OccurredOn.Year == year && e.ClosedAt == null && e.AcceptedAt == null)
            .Select(e => new { e.Id, e.LeaseId, e.OccurredOn, e.Amount }).ToListAsync(ct);
        lines.AddRange(external.Select(e => new FinanceMovement(e.Id, e.LeaseId, e.OccurredOn, FinanceLedger.External,
            "Conferir", e.Amount)));
        var returned = refunds.ToDictionary(c => c.Id, c => c.SourceLeaseId);
        return Results.Ok(lines.OrderByDescending(l => l.Date).ThenBy(l => l.Id).Select(line =>
        {
            var payment = byId.GetValueOrDefault(line.Id);
            var charge = payment?.Type is PaymentType.InitialPayment or PaymentType.MonthlyRent;
            Guid? sourceId = returned.TryGetValue(line.Id, out var source) ? source :
                payment != null ? FinanceLedger.SourcePayment(payment) : null;
            var draft = payment == null ? null : BillingDraft.Prepare(payment, line, sourceId);
            return new
            {
                line.Id, line.LeaseId, line.Date, line.Label, line.State, line.Rent, line.Deposit, line.Fee,
                charge, advance = line.Advance, processorCost = charge ? payment!.ProcessorCost : null,
                sourceId, draft
            };
        }).Where(l => l.Fee != 0 || l.State != "Confirmado" || l.charge).ToList());
    }
}
