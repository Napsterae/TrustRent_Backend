using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Npgsql;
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
        LeasingDbContext db, ClaimsPrincipal user, CancellationToken ct)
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
        db.NoticeDeliveries.Add(delivery);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "UX_NoticeDelivery_Revision" })
        {
            return StaleDelivery();
        }
        return Results.Ok(new { delivery.Id, delivery.Revision, delivery.RecordedAt, Status = "SenderDeclared" });
    }

    private static IResult StaleDelivery() => Results.Conflict(new
    {
        error = "O registo já foi atualizado. Volta a consultar o histórico antes de corrigir."
    });
}
