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
    public record LifecycleAction(string Action, Guid? Version, DateOnly TermEnd, bool Confirmed);

    private static bool CanManageTerm(Lease lease, Guid actor) =>
        actor == lease.LandlordId || actor == lease.TenantId || actor == lease.CoTenantId;

    private static bool Returned(Lease lease) => lease.LandlordHandoverAt.HasValue &&
        lease.TenantHandoverAt.HasValue && (!lease.CoTenantId.HasValue || lease.CoTenantHandoverAt.HasValue);

    private static bool ConfirmedReturn(Lease lease, Guid actor) =>
        actor == lease.LandlordId ? lease.LandlordHandoverAt.HasValue :
        actor == lease.TenantId ? lease.TenantHandoverAt.HasValue : lease.CoTenantHandoverAt.HasValue;

    private static async Task<bool> UnderReviewAsync(LeasingDbContext db, Guid id, CancellationToken ct) =>
        await db.LeaseDisputes.AnyAsync(d => d.LeaseId == id && d.ResolvedAt == null, ct) ||
        await db.LeaseTerminationRequests.AnyAsync(r => r.LeaseId == id &&
            (r.Status == "Pending" || r.Status == "NeedsReview"), ct) ||
        await db.LeaseRenewalNotifications.AnyAsync(n => n.LeaseId == id && !n.Processed && n.DisputedAt != null, ct);

    private static bool CanContinue(Lease lease, DateTime today) =>
        lease.Status == LeaseStatus.Active && lease.LeaseRegime == LeaseRegime.NonPermanentHousing &&
        !lease.AllowsRenewal && lease.TemporaryPurpose != null && TemporaryHousing.Supports(lease.LeaseRegime, lease.TemporaryPurpose) &&
        lease.DurationMonths is > 0 and <= 360 && lease.EndDate.Date > today && lease.EndDate.Date <= today.AddDays(30) &&
        !lease.CoTenantId.HasValue && !lease.GuarantorUserId.HasValue && !lease.GuarantorRecordId.HasValue &&
        lease.RequiredSignaturesCount <= 2 && !lease.ManagementEndedAt.HasValue;

    private static async Task<IResult> GetLifecycleAsync(Guid leaseId, LeasingDbContext db,
        ClaimsPrincipal user, HttpResponse response, CancellationToken ct)
    {
        response.Headers.CacheControl = "private, no-store";
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        var lease = await db.Leases.AsNoTracking().SingleOrDefaultAsync(l => l.Id == leaseId, ct);
        if (lease == null) return Results.NotFound();
        if (!CanManageTerm(lease, actor)) return Results.Forbid();
        var today = LeaseDecisionPolicy.Today;
        var review = await UnderReviewAsync(db, leaseId, ct);
        var ended = lease.Status is LeaseStatus.Expired or LeaseStatus.TerminatedEarly;
        return Results.Ok(new
        {
            Version = lease.LifecycleVersion, TermEnd = DateOnly.FromDateTime(lease.EndDate),
            lease.PropertyId, lease.TemporaryPurpose, lease.MonthlyRent, lease.DurationMonths,
            Landlord = lease.LandlordId == actor, Ended = ended, UnderReview = review,
            ShowReminder = lease.Status == LeaseStatus.Active && !lease.AllowsRenewal &&
                lease.LeaseRegime == LeaseRegime.NonPermanentHousing && lease.EndDate.Date <= today.AddDays(30),
            ExtensionEnd = CanContinue(lease, today) && !review
                ? DateOnly.FromDateTime(lease.EndDate.AddMonths(lease.DurationMonths)) : (DateOnly?)null,
            Pending = lease.ExtensionRequestedBy.HasValue, RequestedByMe = lease.ExtensionRequestedBy == actor,
            MyReturn = ConfirmedReturn(lease, actor), AllReturned = Returned(lease), Released = lease.PropertyReleasedAt.HasValue
        });
    }

    private static async Task<IResult> ChangeLifecycleAsync(Guid leaseId, LifecycleAction input,
        LeasingDbContext db, ClaimsPrincipal user, [FromServices] ICatalogAccessService catalog,
        [FromServices] IReviewService reviews, INotificationService notifications, ILoggerFactory loggerFactory, CancellationToken ct)
    {
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        var lease = await db.Leases.SingleOrDefaultAsync(l => l.Id == leaseId, ct);
        if (lease == null) return Results.NotFound();
        if (!CanManageTerm(lease, actor)) return Results.Forbid();
        if (!input.Confirmed) return Results.BadRequest("Confirma os dados antes de continuar.");
        if (lease.LifecycleVersion != input.Version || DateOnly.FromDateTime(lease.EndDate) != input.TermEnd ||
            lease.PropertyReleasedAt.HasValue || lease.ManagementEndedAt.HasValue)
            return Results.Conflict("O arrendamento foi atualizado. Revê o estado atual.");
        var today = LeaseDecisionPolicy.Today;
        var ended = lease.Status is LeaseStatus.Expired or LeaseStatus.TerminatedEarly;
        var now = DateTime.UtcNow;
        var logger = loggerFactory.CreateLogger("LeaseLifecycle");
        string message;
        try
        {
            if (input.Action != "Decline" && await UnderReviewAsync(db, leaseId, ct))
                return Results.Conflict("Há uma questão pendente. Revê os pedidos e desacordos.");
            switch (input.Action)
            {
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
                        message = $"Ambas as partes confirmaram a prorrogação por escrito até {lease.EndDate:dd/MM/yyyy}. A gestão continua sem nova ativação.";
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
                    message = Returned(lease) ? "Todos confirmaram a entrega das chaves. O senhorio já pode preparar o imóvel para nova publicação."
                        : "Foi registada uma confirmação de entrega das chaves. Confirma a tua parte após a vistoria.";
                    break;
                case "Release" when ended && actor == lease.LandlordId && Returned(lease):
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
                EventData = System.Text.Json.JsonSerializer.Serialize(new { input.TermEnd, lease.EndDate, lease.TemporaryPurpose, lease.MonthlyRent })
            });
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException) { return Results.Conflict("Revê o estado atualizado do arrendamento."); }

        foreach (var recipient in new Guid?[] { lease.LandlordId, lease.TenantId, lease.CoTenantId }.OfType<Guid>().Distinct().Where(id => id != actor))
        {
            try { await notifications.SendNotificationAsync(recipient, "lease", message, leaseId); }
            catch (Exception ex) { logger.LogWarning(ex, "Lifecycle notification failed for {LeaseId}", leaseId); }
        }
        if (input.Action == "Return" && Returned(lease))
        {
            try { await reviews.CreateLeaseReviewPairAsync(leaseId); }
            catch (Exception ex) { logger.LogWarning(ex, "Handover reviews failed for {LeaseId}", leaseId); }
        }
        return Results.Ok(new { Message = message });
    }
}
