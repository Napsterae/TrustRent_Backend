using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.AspNetCore.Mvc;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Shared.Communications;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Endpoints;

public static partial class LeaseEndpoints
{
    private static async Task<IResult> GetNoticeDeliveriesAsync(Guid leaseId, LeasingDbContext db,
        ClaimsPrincipal user, HttpResponse response, CancellationToken ct)
    {
        response.Headers.CacheControl = "private, no-store";
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        var lease = await db.Leases.AsNoTracking().SingleOrDefaultAsync(l => l.Id == leaseId, ct);
        if (lease is null) return Results.NotFound();
        if (actor != lease.LandlordId && actor != lease.TenantId) return Results.Forbid();

        var logs = await db.LegalCommunicationLogs.AsNoTracking()
            .Where(l => l.LeaseId == leaseId && (l.SenderId == actor || l.RecipientId == actor))
            .OrderByDescending(l => l.SentAt).ToListAsync(ct);
        var history = await db.NoticeDeliveries.AsNoTracking()
            .Where(d => d.Communication.LeaseId == leaseId && (d.ActorId == actor || d.RecipientId == actor))
            .OrderByDescending(d => d.Revision)
            .Select(d => new
            {
                d.CommunicationId, d.Revision, d.RecordedAt, d.Method, d.ServedOn,
                Status = "SenderDeclared",
                Reference = d.ActorId == actor ? d.Reference : null,
                DeliveredContent = d.ActorId == actor ? d.DeliveredContent : null,
                ContentHash = d.ActorId == actor ? d.ContentHash : null,
                Declaration = d.ActorId == actor ? d.Declaration : null,
                RecipientDeclaration = d.ActorId == actor ? d.RecipientDeclaration : null,
                CorrectionReason = d.ActorId == actor ? d.CorrectionReason : null
            }).ToListAsync(ct);
        var byLog = history.ToLookup(d => d.CommunicationId);
        var terminations = await db.LeaseTerminationRequests.AsNoTracking()
            .Where(r => r.LeaseId == leaseId && (r.Status == "Pending" || r.Status == "NeedsReview"))
            .Select(r => new
            {
                r.Id, r.TerminationType, r.Status, r.DisputedAt, r.ProposedTerminationDate, r.CureDeadline,
                CanDispute = lease.Status == LeaseStatus.Active && r.DisputedAt == null &&
                    (r.TerminationType == "EarlyTermination" ? actor == lease.LandlordId : actor == lease.TenantId)
            }).ToListAsync(ct);
        var renewals = await db.LeaseRenewalNotifications.AsNoTracking()
            .Where(n => n.LeaseId == leaseId && !n.Processed)
            .Select(n => new { n.Id, n.Outcome, n.DisputedAt,
                Retired = db.LeaseDisputes.Any(d => d.DecisionId == n.Id && d.Resolution == "Continue" && d.OpenedById == actor)
            }).ToListAsync(ct);
        lease.Disputes = await db.LeaseDisputes.AsNoTracking().Where(d => d.LeaseId == leaseId)
            .OrderByDescending(d => d.OpenedAt).ToListAsync(ct);
        return Results.Ok(new
        {
            Disputes = DisputeSummary(lease, actor),
            VoluntaryPayments = await RentDisputePolicy.OffersAsync(db, lease, actor, LeaseDecisionPolicy.Today),
            NoticeDeliveryRules.Methods,
            RecipientDeclaration = NoticeDeliveryRules.SingleRecipient,
            Terminations = terminations, Renewals = renewals,
            Declaration = NoticeDeliveryRules.Statement,
            Today = NoticeDeliveryRules.LocalDate(DateTime.UtcNow),
            Records = logs.Where(l => NoticeDeliveryRules.IsEligible(lease, l) &&
                    (l.SenderId == actor || byLog.Contains(l.Id)))
                .Select(l => new
                {
                    l.Id, l.CommunicationType, l.SenderId, l.RecipientId, l.RenewalNotificationId, l.TerminationRequestId,
                    RecipientRole = l.RecipientId == lease.TenantId ? "Tenant" : "Landlord",
                    Outgoing = l.SenderId == actor,
                    CanRecord = lease.Status == LeaseStatus.Active && l.SenderId == actor,
                    l.Content, l.SentAt, EarliestDate = NoticeDeliveryRules.LocalDate(l.SentAt),
                    History = byLog[l.Id]
                })
        });
    }

    private static async Task<IResult> RecordNoticeDeliveryAsync(Guid leaseId, Guid logId, DeliverySubmission input,
        LeasingDbContext db, ClaimsPrincipal user, [FromServices] IIneCoefficientService rates,
        INotificationService notifications, IdentityDbContext identity, ICommunicationContentService templates,
        IEmailService email, ILoggerFactory loggerFactory, CancellationToken ct)
    {
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        var lease = await db.Leases.AsNoTracking().SingleOrDefaultAsync(l => l.Id == leaseId, ct);
        if (lease is null) return Results.NotFound();
        if (actor != lease.LandlordId && actor != lease.TenantId) return Results.Forbid();
        var log = await db.LegalCommunicationLogs.AsNoTracking()
            .SingleOrDefaultAsync(l => l.Id == logId && l.LeaseId == leaseId, ct);
        if (log is null) return Results.NotFound();
        if (actor != log.SenderId) return Results.Forbid();
        if (lease.Status != LeaseStatus.Active || !NoticeDeliveryRules.IsEligible(lease, log))
            return Results.BadRequest(new { error = "Esta comunicação não permite registar uma entrega." });

        var now = DateTime.UtcNow;
        if (NoticeDeliveryRules.Validate(input, log, now) is { } error) return Results.BadRequest(new { error });
        if (input.RecipientDeclaration != null &&
            (input.RecipientDeclaration != NoticeDeliveryRules.SingleRecipient || input.Method != "RegisteredPost"
                || log.CommunicationType is not ("EarlyTerminationNotice" or "NonRenewalResponse")))
            return Results.BadRequest(new { error = "A confirmação dos destinatários não corresponde ao aviso ou ao meio de entrega." });
        var latest = await db.NoticeDeliveries.AsNoTracking().Where(d => d.CommunicationId == logId)
            .OrderByDescending(d => d.Revision).FirstOrDefaultAsync(ct);
        if ((latest?.Revision ?? 0) != input.ExpectedRevision) return StaleDelivery();
        var reference = input.Reference!.Trim();
        var content = input.DeliveredContent!;
        if (latest != null && latest.ServedOn == input.ServedOn && latest.Method == input.Method &&
            string.Equals(latest.Reference, reference, StringComparison.OrdinalIgnoreCase) &&
            latest.DeliveredContent.Trim() == content.Trim() && latest.RecipientDeclaration == input.RecipientDeclaration)
            return Results.Conflict(new { error = "Esta entrega já está registada." });

        db.Attach(log);
        var delivery = new NoticeDelivery
        {
            Communication = log,
            CommunicationId = logId, ActorId = actor, RecipientId = log.RecipientId,
            Revision = input.ExpectedRevision + 1, RecordedAt = now, ServedOn = input.ServedOn,
            Method = input.Method!, Reference = reference, DeliveredContent = content,
            ContentHash = NoticeDeliveryRules.Hash(content), Declaration = NoticeDeliveryRules.Statement,
            RecipientDeclaration = input.RecipientDeclaration,
            CorrectionReason = latest is null ? null : input.CorrectionReason!.Trim()
        };
        if (log.RenewalNotificationId is Guid renewalId && log.CommunicationType == "NonRenewalResponse")
        {
            var renewal = await db.LeaseRenewalNotifications.SingleOrDefaultAsync(n => n.Id == renewalId && n.LeaseId == leaseId, ct);
            if (renewal != null && !renewal.Processed)
                renewal.DecisionVersion = Guid.NewGuid();
            if (renewal?.DisputedAt != null)
            {
                var dispute = await db.LeaseDisputes.SingleOrDefaultAsync(d => d.DecisionId == renewalId && d.ResolvedAt == null, ct);
                if (dispute != null) ResetDisputeProposal(dispute);
            }
        }
        if (log.TerminationRequestId is Guid exitId && log.CommunicationType == "EarlyTerminationNotice")
        {
            var exit = await db.LeaseTerminationRequests.SingleOrDefaultAsync(r => r.Id == exitId && r.LeaseId == leaseId, ct);
            if (exit?.Status == "Pending") exit.DecisionVersion = Guid.NewGuid();
            if (exit?.DisputedAt != null)
            {
                var dispute = await db.LeaseDisputes.SingleOrDefaultAsync(d => d.DecisionId == exitId && d.ResolvedAt == null, ct);
                if (dispute != null)
                {
                    if (LeaseDecisionPolicy.Today <= exit.ProposedTerminationDate.Date)
                        dispute.HoldFrom = await LeaseDecisionPolicy.SupportedExitAsync(db, lease, exit, delivery)
                            ? exit.ProposedTerminationDate.Date.AddDays(1) : null;
                    ResetDisputeProposal(dispute);
                }
            }
        }

        RentIncreaseRequest? change = null;
        if (log.CommunicationType == "RentIncreaseNotice" && log.RentIncreaseRequestId.HasValue)
        {
            var request = await db.RentIncreaseRequests.SingleOrDefaultAsync(r =>
                r.Id == log.RentIncreaseRequestId && r.LeaseId == lease.Id, ct);
            if (request is { Applied: false, Contested: false, Status: "AwaitingDelivery" or "Scheduled" or "NeedsReview" })
            {
                change = request;
                var anchor = (await RentIncreasePolicy.LastAsync(db, lease.Id))?.EffectiveDate ?? lease.StartDate;
                request.DeliveryId = delivery.Id;
                request.ReviewReason = RentIncreasePolicy.Check(lease, request, delivery, log, anchor.Date, rates);
                request.Status = request.ReviewReason == null ? "Scheduled" : "NeedsReview";
                request.ContestationDeadline = RentIncreasePolicy.Deadline(delivery);
                request.EffectiveDate = RentIncreasePolicy.DueAfter(lease, delivery);
            }
        }
        db.NoticeDeliveries.Add(delivery);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return StaleDelivery(); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "UX_NoticeDelivery_Revision" })
        {
            return StaleDelivery();
        }
        if (log.CommunicationType is "NonRenewalResponse" or "EarlyTerminationNotice")
        {
            try
            {
                await notifications.SendNotificationAsync(log.RecipientId, "NoticeDelivery",
                    "O remetente declarou a entrega de uma comunicação. Consulta o registo no arrendamento e contesta se discordares.", leaseId);
            }
            catch (Exception ex) { loggerFactory.CreateLogger("LeaseDecision").LogWarning(ex, "Delivery notification failed for {Id}", logId); }
        }
        if (change != null)
        {
            var logger = loggerFactory.CreateLogger("RentIncrease");
            var message = change.Status == "Scheduled"
                ? $"O senhorio declarou a entrega da atualização para {change.ProposedRent:F2} €. Podes contestar até {change.ContestationDeadline:dd/MM/yyyy}. Vencimento previsto em {change.EffectiveDate:dd/MM/yyyy}."
                : "A atualização da renda requer análise. A renda mantém-se inalterada.";
            try { await notifications.SendNotificationAsync(lease.TenantId, "RentIncrease", message, lease.Id); }
            catch (Exception ex) { logger.LogWarning(ex, "Rent change notification failed for {Id}", change.Id); }

            if (change.Status == "Scheduled")
            {
                try
                {
                    var tenant = await identity.Users.FindAsync(lease.TenantId);
                    if (tenant?.Email != null)
                    {
                        var template = await templates.RenderEmailTemplateAsync(CommunicationEmailTemplateKeys.LeaseRentIncreaseNotice,
                            new Dictionary<string, string?>
                            {
                                ["LeaseReference"] = leaseId.ToString()[..8],
                                ["CurrentRent"] = $"{change.CurrentRent:F2}€",
                                ["NewRent"] = $"{change.ProposedRent:F2}€",
                                ["IncreasePercentage"] = $"{change.IncreasePercentage}%",
                                ["CoefficientApplied"] = $"{change.CoefficientApplied}",
                                ["EffectiveDate"] = change.EffectiveDate.ToString("dd/MM/yyyy"),
                                ["ContestationDeadline"] = change.ContestationDeadline.ToString("dd/MM/yyyy")
                            });
                        await email.SendEmailAsync(tenant.Email, template.Subject, template.BodyHtml);
                    }
                }
                catch (Exception ex) { logger.LogWarning(ex, "Rent change email failed for {Id}", change.Id); }
            }
        }
        return Results.Ok(new { delivery.Id, delivery.Revision, delivery.RecordedAt, Status = "SenderDeclared", RentStatus = change?.Status });
    }

    private static async Task<IResult> DisputeDecisionAsync(Guid leaseId, string kind, Guid id, LeasingDbContext db,
        ClaimsPrincipal user, INotificationService notifications, ILoggerFactory loggerFactory, CancellationToken ct)
    {
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        var lease = await db.Leases.AsNoTracking().SingleOrDefaultAsync(l => l.Id == leaseId, ct);
        if (lease == null) return Results.NotFound();
        if (actor != lease.LandlordId && actor != lease.TenantId) return Results.Forbid();
        if (lease.Status != LeaseStatus.Active) return Results.Conflict();
        var now = DateTime.UtcNow;
        var dispute = new LeaseDispute
        {
            LeaseId = leaseId, DecisionId = id, OpenedById = actor, OpenedAt = now, Kind = "Renewal"
        };
        if (kind == "renewal")
        {
            var renewal = await db.LeaseRenewalNotifications.SingleOrDefaultAsync(n => n.Id == id && n.LeaseId == leaseId, ct);
            if (renewal == null) return Results.NotFound();
            if (renewal.Processed || renewal.DisputedAt != null) return Results.Conflict();
            if (!await db.NoticeDeliveries.AnyAsync(d => d.Communication.RenewalNotificationId == id &&
                d.Communication.LeaseId == leaseId && d.Communication.CommunicationType == "NonRenewalResponse" &&
                d.RecipientId == actor, ct)) return Results.Forbid();
            if ((actor == lease.LandlordId ? renewal.TenantResponse : renewal.LandlordResponse) != "Cancel")
                return Results.Conflict();
            if (await db.LeaseDisputes.AnyAsync(d => d.DecisionId == id && d.Resolution == "Continue" &&
                    d.OpenedById == actor, ct)) return Results.Conflict();
            dispute.HoldFrom = lease.EndDate.Date;
            renewal.DisputedAt = now;
            renewal.DisputedById = actor;
            renewal.DecisionVersion = Guid.NewGuid();
        }
        else if (kind == "termination")
        {
            var exit = await db.LeaseTerminationRequests.SingleOrDefaultAsync(r => r.Id == id && r.LeaseId == leaseId, ct);
            if (exit == null) return Results.NotFound();
            if (exit.DisputedAt != null || exit.Status is not ("Pending" or "NeedsReview")) return Results.Conflict();
            if (actor != (exit.TerminationType == "EarlyTermination" ? lease.LandlordId : lease.TenantId))
                return Results.Forbid();
            dispute.Kind = exit.TerminationType;
            if (await LeaseDecisionPolicy.SupportedExitAsync(db, lease, exit))
                dispute.HoldFrom = exit.ProposedTerminationDate.Date.AddDays(1);
            exit.DisputedAt = now;
            exit.DisputedById = actor;
            exit.DecisionVersion = Guid.NewGuid();
        }
        else return Results.NotFound();
        db.LeaseDisputes.Add(dispute);
        db.LeaseHistories.Add(new LeaseHistory
        {
            LeaseId = leaseId, ActorId = actor, Action = "NoticeDisputed",
            Message = $"Comunicação contestada na plataforma. Referência {id}."
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return StaleDelivery(); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_LeaseDisputes_DecisionId" })
        { return StaleDelivery(); }
        var other = actor == lease.LandlordId ? lease.TenantId : lease.LandlordId;
        try
        {
            await notifications.SendNotificationAsync(other, "NoticeDisputed",
                "A outra parte contestou uma comunicação do arrendamento. A situação requer análise.", leaseId);
        }
        catch (Exception ex) { loggerFactory.CreateLogger("LeaseDecision").LogWarning(ex, "Dispute notification failed for {Id}", id); }
        return Results.Ok(new { disputedAt = now });
    }

    private static IResult StaleDelivery() => Results.Conflict(new
    {
        error = "O registo já foi atualizado. Volta a consultar o histórico antes de corrigir."
    });
}
