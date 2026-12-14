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
                CorrectionReason = d.ActorId == actor ? d.CorrectionReason : null
            }).ToListAsync(ct);
        var byLog = history.ToLookup(d => d.CommunicationId);
        return Results.Ok(new
        {
            NoticeDeliveryRules.Methods,
            Declaration = NoticeDeliveryRules.Statement,
            Today = NoticeDeliveryRules.LocalDate(DateTime.UtcNow),
            Records = logs.Where(l => NoticeDeliveryRules.IsEligible(lease, l) &&
                    (l.SenderId == actor || byLog.Contains(l.Id)))
                .Select(l => new
                {
                    l.Id, l.CommunicationType, l.SenderId, l.RecipientId,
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
        var latest = await db.NoticeDeliveries.AsNoTracking().Where(d => d.CommunicationId == logId)
            .OrderByDescending(d => d.Revision).FirstOrDefaultAsync(ct);
        if ((latest?.Revision ?? 0) != input.ExpectedRevision) return StaleDelivery();
        var reference = input.Reference!.Trim();
        var content = input.DeliveredContent!;
        if (latest != null && latest.ServedOn == input.ServedOn && latest.Method == input.Method &&
            string.Equals(latest.Reference, reference, StringComparison.OrdinalIgnoreCase) &&
            latest.DeliveredContent.Trim() == content.Trim())
            return Results.Conflict(new { error = "Esta entrega já está registada." });

        var delivery = new NoticeDelivery
        {
            CommunicationId = logId, ActorId = actor, RecipientId = log.RecipientId,
            Revision = input.ExpectedRevision + 1, RecordedAt = now, ServedOn = input.ServedOn,
            Method = input.Method!, Reference = reference, DeliveredContent = content,
            ContentHash = NoticeDeliveryRules.Hash(content), Declaration = NoticeDeliveryRules.Statement,
            CorrectionReason = latest is null ? null : input.CorrectionReason!.Trim()
        };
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

    private static IResult StaleDelivery() => Results.Conflict(new
    {
        error = "O registo já foi atualizado. Volta a consultar o histórico antes de corrigir."
    });
}
