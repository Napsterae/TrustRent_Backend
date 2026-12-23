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
    public record LifecycleAction(string Action, Guid? Version, DateOnly TermEnd, bool Confirmed,
        string? Reason = null, decimal? Amount = null, Guid? IssueId = null, Guid? ProposalId = null,
        string? Inspection = null, DepositItem[]? Items = null);

    private static bool CanManageTerm(Lease lease, Guid actor) =>
        actor == lease.LandlordId || actor == lease.TenantId || actor == lease.CoTenantId;

    private static bool ConfirmedReturn(Lease lease, Guid actor) =>
        actor == lease.LandlordId ? lease.LandlordHandoverAt.HasValue :
        actor == lease.TenantId ? lease.TenantHandoverAt.HasValue : lease.CoTenantHandoverAt.HasValue;

    private static bool CanContinue(Lease lease, DateTime today) =>
        lease.Status == LeaseStatus.Active && lease.MutualThrough == null && lease.LeaseRegime == LeaseRegime.NonPermanentHousing &&
        !lease.AllowsRenewal && lease.TemporaryPurpose != null && TemporaryHousing.Supports(lease.LeaseRegime, lease.TemporaryPurpose) &&
        lease.DurationMonths is > 0 and <= 360 && lease.EndDate.Date > today && lease.EndDate.Date <= today.AddDays(30) &&
        !lease.CoTenantId.HasValue && !lease.GuarantorUserId.HasValue && !lease.GuarantorRecordId.HasValue &&
        lease.RequiredSignaturesCount <= 2 && !lease.ManagementEndedAt.HasValue;

    private static async Task<IResult> EndedLeasesAsync(string role, LeasingDbContext db, ClaimsPrincipal user, HttpResponse response,
        [FromServices] ICatalogAccessService catalog)
    {
        response.Headers.CacheControl = "private, no-store";
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        if (role is not ("landlord" or "tenant")) return Results.BadRequest();
        var rows = await db.Leases.AsNoTracking().Where(l =>
            (role == "landlord" ? l.LandlordId == actor : l.TenantId == actor || l.CoTenantId == actor) &&
            (l.Status == LeaseStatus.Expired || l.Status == LeaseStatus.TerminatedEarly))
            .OrderByDescending(l => l.EndDate).Select(l => new { l.Id, l.PropertyId, l.EndDate, l.MutualThrough,
                CanRequestLegal = l.LandlordId == actor || l.TenantId == actor, Status = l.Status.ToString() })
            .ToListAsync();
        var titles = new Dictionary<Guid, string?>();
        foreach (var id in rows.Select(r => r.PropertyId).Distinct())
            titles[id] = (await catalog.GetPropertyContextAsync(id))?.Title;
        return Results.Ok(rows.Select(r => new { r.Id, r.PropertyId, r.Status, r.CanRequestLegal,
            EndDate = r.MutualThrough?.ToDateTime(TimeOnly.MinValue) ?? r.EndDate, Title = titles[r.PropertyId] }));
    }

    private static async Task<IResult> GetLifecycleAsync(Guid leaseId, LeasingDbContext db,
        ClaimsPrincipal user, HttpResponse response, CancellationToken ct)
    {
        response.Headers.CacheControl = "private, no-store";
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        var lease = await db.Leases.AsNoTracking().SingleOrDefaultAsync(l => l.Id == leaseId, ct);
        if (lease == null) return Results.NotFound();
        if (!CanManageTerm(lease, actor)) return Results.Forbid();
        var today = LeaseDecisionPolicy.Today;
        var review = await HandoverPolicy.UnderReviewAsync(db, leaseId, ct);
        var ended = lease.Status is LeaseStatus.Expired or LeaseStatus.TerminatedEarly;
        var settlement = ended ? await DepositPolicy.ViewAsync(db, lease, actor, review) : null;
        var refund = ended ? await db.Payments.Where(p => p.LeaseId == leaseId && p.Type == PaymentType.DepositRefund)
            .OrderByDescending(p => p.CreatedAt).Select(p => new { p.Status, p.Amount }).FirstOrDefaultAsync(ct) : null;
        return Results.Ok(new
        {
            Settlement = settlement, RefundStatus = refund?.Status.ToString(), RefundAmount = -refund?.Amount,
            lease.HandoverDays, lease.HandoverDueOn, lease.HandoverPausedOn, lease.HandoverAssumedAt, lease.Deposit,
            Issues = await db.LeaseDisputes.AsNoTracking().Where(d => d.LeaseId == leaseId &&
                (d.Kind == "Handover" || d.Kind == "Deposit")).OrderByDescending(d => d.OpenedAt)
                .Select(d => new { d.Id, d.Kind, d.IssueReason, d.DisputedAmount, d.OpenedAt, d.ResolvedAt,
                    Mine = d.OpenedById == actor }).ToListAsync(ct),
            Version = lease.LifecycleVersion, TermEnd = DateOnly.FromDateTime(lease.EndDate),
            lease.PropertyId, lease.TemporaryPurpose, lease.MonthlyRent, lease.DurationMonths,
            Landlord = lease.LandlordId == actor, Ended = ended, UnderReview = review,
            ShowReminder = lease.Status == LeaseStatus.Active && !lease.AllowsRenewal &&
                lease.LeaseRegime == LeaseRegime.NonPermanentHousing && lease.EndDate.Date <= today.AddDays(30),
            ExtensionEnd = CanContinue(lease, today) && !review
                ? DateOnly.FromDateTime(lease.EndDate.AddMonths(lease.DurationMonths)) : (DateOnly?)null,
            Pending = lease.ExtensionRequestedBy.HasValue, RequestedByMe = lease.ExtensionRequestedBy == actor,
            MyReturn = ConfirmedReturn(lease, actor), AllReturned = HandoverPolicy.Confirmed(lease), Released = lease.PropertyReleasedAt.HasValue
        });
    }

    private static async Task<IResult> ChangeLifecycleAsync(Guid leaseId, LifecycleAction input,
        LeasingDbContext db, ClaimsPrincipal user, [FromServices] ICatalogAccessService catalog,
        [FromServices] IReviewService reviews, INotificationService notifications, ILoggerFactory loggerFactory, CancellationToken ct)
    {
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        // Serialize the private catalog release with new objections and deadline processing.
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        var lease = db.Database.IsNpgsql()
            ? await db.Leases.FromSqlInterpolated($"SELECT * FROM leasing.\"Leases\" WHERE \"Id\" = {leaseId} FOR UPDATE").SingleOrDefaultAsync(ct)
            : await db.Leases.SingleOrDefaultAsync(l => l.Id == leaseId, ct);
        if (lease == null) return Results.NotFound();
        if (!CanManageTerm(lease, actor)) return Results.Forbid();
        if (!input.Confirmed) return Results.BadRequest("Confirma os dados antes de continuar.");
        var issueAction = input.Action is "ReportDeposit" or "ReportHandover" or "ResolveIssue";
        var depositAction = input.Action is "ProposeDeposit" or "AcceptDeposit" or "ConfirmRetention";
        if (lease.LifecycleVersion != input.Version || DateOnly.FromDateTime(lease.EndDate) != input.TermEnd ||
            (lease.PropertyReleasedAt.HasValue && !issueAction && !depositAction) || lease.ManagementEndedAt.HasValue)
            return Results.Conflict("O arrendamento foi atualizado. Revê o estado atual.");
        var today = LeaseDecisionPolicy.Today;
        var ended = lease.Status is LeaseStatus.Expired or LeaseStatus.TerminatedEarly;
        var now = DateTime.UtcNow;
        var logger = loggerFactory.CreateLogger("LeaseLifecycle");
        var linkedProposal = input.ProposalId;
        var linkedIssue = input.IssueId;
        string message;
        try
        {
            if (!issueAction && input.Action is not ("Decline" or "ProposeDeposit") && await HandoverPolicy.UnderReviewAsync(db, leaseId, ct))
                return Results.Conflict("Há uma questão pendente. Revê os pedidos e desacordos.");
            switch (input.Action)
            {
                case "ProposeDeposit" or "AcceptDeposit" or "ConfirmRetention" when ended:
                    try
                    {
                        message = await DepositPolicy.ChangeAsync(db, lease, actor, input.Action,
                            input.ProposalId, input.Inspection, input.Items);
                        if (input.Action == "ProposeDeposit")
                            linkedProposal = db.DepositSettlements.Local.Single(x => x.LeaseId == leaseId && x.SupersededAt == null).Id;
                    }
                    catch (InvalidOperationException ex) { return Results.Conflict(ex.Message); }
                    break;
                case "ReportHandover" when ended:
                case "ReportDeposit" when ended:
                    var deposit = input.Action == "ReportDeposit";
                    var kind = deposit ? "Deposit" : "Handover";
                    if (deposit ? lease.Deposit is not > 0 || input.Reason is not ("Damage" or "Deduction" or "MissingRefund")
                        : input.Reason is not ("Keys" or "Occupied" or "Inspection"))
                        return Results.BadRequest("Escolhe um motivo válido.");
                    if (input.Amount is decimal amount && (!deposit || amount <= 0 ||
                        amount > lease.Deposit || decimal.Round(amount, 2) != amount))
                        return Results.BadRequest("Confirma o valor contestado.");
                    if (await db.LeaseDisputes.AnyAsync(d => d.LeaseId == leaseId && d.OpenedById == actor &&
                            d.Kind == kind && d.ResolvedAt == null, ct))
                        return Results.Conflict("Já tens uma contestação deste tipo em aberto.");
                    linkedProposal = deposit ? (await DepositPolicy.CurrentAsync(db, leaseId))?.Id : null;
                    linkedIssue = Guid.NewGuid();
                    db.LeaseDisputes.Add(new LeaseDispute
                    {
                        Id = linkedIssue.Value, LeaseId = leaseId, DecisionId = Guid.NewGuid(), OpenedById = actor, Kind = kind,
                        IssueReason = input.Reason, DisputedAmount = input.Amount, OpenedAt = now
                    });
                    if (!lease.PropertyReleasedAt.HasValue) HandoverPolicy.Pause(lease, DateOnly.FromDateTime(today));
                    message = deposit ? "Há uma contestação da caução. Revê os comprovativos e contacta a outra parte."
                        : "Há uma contestação da entrega do imóvel. Revê os registos e contacta a outra parte.";
                    break;
                case "ResolveIssue" when ended:
                    var issue = await db.LeaseDisputes.SingleOrDefaultAsync(d => d.Id == input.IssueId && d.LeaseId == leaseId &&
                        (d.Kind == "Deposit" || d.Kind == "Handover") && d.ResolvedAt == null, ct);
                    if (issue == null) return Results.Conflict();
                    if (issue.OpenedById != actor) return Results.Forbid();
                    issue.ResolvedAt = now;
                    issue.Resolution = "ClosedByReporter";
                    issue.Version = Guid.NewGuid();
                    message = "Quem comunicou o problema encerrou a contestação. Não houve movimentação de dinheiro.";
                    // Persist the resolution before testing for other holds. The transaction remains open.
                    lease.LifecycleVersion = Guid.NewGuid();
                    await db.SaveChangesAsync(ct);
                    if (lease.HandoverPausedOn != null && !await HandoverPolicy.UnderReviewAsync(db, leaseId, ct))
                    {
                        HandoverPolicy.Resume(lease, DateOnly.FromDateTime(today));
                        message += $" Prazo retomado até {lease.HandoverDueOn:dd/MM/yyyy} inclusive.";
                    }
                    break;
                case "Continue" when CanContinue(lease, today) && lease.ExtensionRequestedBy != actor:
                    if (lease.ExtensionRequestedBy == null)
                    {
                        lease.ExtensionRequestedBy = actor;
                        message = $"Confirma se a prorrogação até {lease.EndDate.AddMonths(lease.DurationMonths):dd/MM/yyyy} já foi acordada por escrito. Sem confirmação de ambos, o prazo mantém-se.";
                    }
                    else
                    {
                        LeaseValidator.Renew(lease);
                        lease.ExtensionRequestedBy = null;
                        message = $"Ambas as partes confirmaram a prorrogação por escrito até {lease.EndDate:dd/MM/yyyy}. A gestão continua sem nova ativação. O senhorio deve verificar se há alterações a comunicar à AT até ao fim do mês seguinte à data em que produzem efeitos.";
                    }
                    break;
                case "Decline" when lease.Status == LeaseStatus.Active && lease.ExtensionRequestedBy.HasValue:
                    lease.ExtensionRequestedBy = null;
                    message = "Pedido de registo da prorrogação encerrado. O prazo na WeKaza mantém-se.";
                    break;
                case "Return" when ended && !ConfirmedReturn(lease, actor):
                    if (actor == lease.LandlordId) lease.LandlordHandoverAt = now;
                    else if (actor == lease.TenantId) lease.TenantHandoverAt = now;
                    else lease.CoTenantHandoverAt = now;
                    if (HandoverPolicy.Confirmed(lease)) lease.HandoverDueOn = null;
                    message = HandoverPolicy.Confirmed(lease) ? "Todos confirmaram a entrega das chaves. O senhorio já pode preparar o imóvel para nova publicação."
                        : "Foi registada uma confirmação de entrega das chaves. Confirma a tua parte após a vistoria.";
                    break;
                case "Release" when ended && actor == lease.LandlordId &&
                    (HandoverPolicy.Confirmed(lease) || lease.HandoverAssumedAt.HasValue):
                    if (await db.Leases.AnyAsync(l => l.PropertyId == lease.PropertyId && l.Id != leaseId &&
                            l.Status != LeaseStatus.Cancelled && (l.CreatedAt >= lease.CreatedAt || l.Status == LeaseStatus.Active), ct) ||
                        !await catalog.ReleaseAfterHandoverAsync(lease.ApplicationId, leaseId, lease.PropertyId, actor, lease.TenantId))
                        return Results.Conflict("A ocupação do imóvel mudou. Revê o imóvel antes de continuar.");
                    lease.PropertyReleasedAt = now;
                    message = "Imóvel devolvido. O anúncio permanece privado até nova publicação. A caução e os pagamentos são tratados em separado.";
                    break;
                default:
                    return Results.Conflict("Esta ação já não está disponível.");
            }
            lease.LifecycleVersion = Guid.NewGuid();
            lease.UpdatedAt = now;
            db.LeaseHistories.Add(new LeaseHistory
            {
                LeaseId = leaseId, ActorId = actor, Action = "Lifecycle" + input.Action, Message = message,
                EventData = System.Text.Json.JsonSerializer.Serialize(new { input.TermEnd, lease.EndDate, lease.TemporaryPurpose, lease.MonthlyRent, ProposalId = linkedProposal, IssueId = linkedIssue })
            });
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException) { return Results.Conflict("Revê o estado atualizado do arrendamento."); }

        foreach (var recipient in new Guid?[] { lease.LandlordId, lease.TenantId, lease.CoTenantId, lease.GuarantorUserId }.OfType<Guid>().Distinct().Where(id => id != actor))
        {
            if (depositAction && recipient == lease.GuarantorUserId) continue;
            try { await notifications.SendNotificationAsync(recipient, "lease", message, leaseId); }
            catch (Exception ex) { logger.LogWarning(ex, "Lifecycle notification failed for {LeaseId}", leaseId); }
        }
        if (input.Action == "Return" && HandoverPolicy.Confirmed(lease))
        {
            try { await reviews.CreateLeaseReviewPairAsync(leaseId); }
            catch (Exception ex) { logger.LogWarning(ex, "Handover reviews failed for {LeaseId}", leaseId); }
        }
        return Results.Ok(new { Message = message });
    }
}
