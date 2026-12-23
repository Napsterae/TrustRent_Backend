using Microsoft.EntityFrameworkCore;
using TrustRent.Shared.Models;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using static TrustRent.Modules.Leasing.Models.RepairStage;
using static TrustRent.Modules.Leasing.Services.RepairWorkflow;

namespace TrustRent.Api.Services;

public sealed partial class RepairPartners
{
    private static bool TenantFile(RepairInvitation job, RepairFile file) =>
        (job.TenantPays || job.Stage == AwaitingTenantPayment) &&
        (file.Id == job.InvoiceId || job.TenantPays && file.Kind == RepairFileKind.Proof);

    private static bool HandleFollowUp(Ticket ticket, RepairInvitation job, Guid actor, RepairDecision input, DateTime now)
    {
        if (input.Action is not ("cancelAward" or "missed" or "dispute" or "resolve" or "warranty" or
            "rate" or "offerOffset" or "acceptOffset" or "declineOffset" or "withdrawOffset" or "returnOffset")) return false;
        Check(ticket.AwardedInvitationId == job.Id && ticket.RepairVersion.HasValue && input.Revision == ticket.RepairVersion);
        var owner = actor == ticket.LandlordId;
        var resident = actor == ticket.TenantId;
        var supplier = actor == job.PartnerId;
        Check(input.Note == null || input.Note.Length <= 600);
        var open = job.IssueOpenedAt.HasValue;
        var beforeConfirmation = job.Stage is AwaitingContact or Scheduling or Working or AwaitingVerification;
        var today = DateOnly.FromDateTime(LeaseDecisionPolicy.Today);
        switch (input.Action)
        {
            case "cancelAward" when owner && beforeConfirmation:
                Check(input.Note?.Trim().Length >= 5, "Regista o motivo da substituição.");
                job.Stage = Cancelled;
                job.CancelledAt = now;
                job.ShareContact = false;
                job.ProposedAtUtc = null;
                job.VisitRevision = Guid.NewGuid();
                ticket.AwardedInvitationId = null;
                ticket.Status = TicketStatus.Open;
                break;
            case "missed" when !open && (owner || resident) && job.Stage == Working:
                Check(job.ScheduledAtUtc <= now && input.VisitRevision == job.VisitRevision,
                    "Só podes registar uma falta após a hora combinada.");
                job.MissedVisits++;
                job.Stage = Scheduling;
                job.ProposedAtUtc = job.ScheduledAtUtc = null;
                job.VisitRevision = Guid.NewGuid();
                break;
            case "dispute" when !open && (owner || resident || supplier) && job.Stage != Settled:
                Check(input.Note?.Trim().Length >= 5, "Descreve o problema sem incluir dados pessoais.");
                job.Issue = input.Note!.Trim();
                job.IssueOpenedAt = now;
                job.IssueOpenedBy = actor;
                break;
            case "resolve" when open && job.IssueOpenedBy == actor:
                Check(input.Note?.Trim().Length >= 5, "Indica como ficou resolvido.");
                job.Issue = null;
                job.IssueOpenedAt = null;
                job.IssueOpenedBy = null;
                break;
            case "warranty" when supplier && !open && job.Stage is Confirmed or Invoiced:
                Check(input.WarrantyUntil >= today && input.WarrantyUntil <= today.AddYears(30) &&
                    (!job.WarrantyUntil.HasValue || input.WarrantyUntil > job.WarrantyUntil),
                    "Indica o fim da garantia. Só podes prolongar uma garantia registada.");
                job.WarrantyUntil = input.WarrantyUntil;
                break;
            case "rate" when job.Stage == Settled && (owner || resident):
                Check(input.Rating is >= 1 and <= 5 && (owner ? job.LandlordRating : job.TenantRating) == null,
                    "Escolhe uma classificação entre 1 e 5. Cada participante pode avaliar uma vez.");
                if (owner) job.LandlordRating = input.Rating;
                else job.TenantRating = input.Rating;
                break;
            case "offerOffset" when !open && owner && job.Stage == Invoiced && !job.TenantPays:
                Check(input.FileId == job.InvoiceId && job.InvoiceId.HasValue && !job.Files.Any(f => f.Kind == RepairFileKind.Proof));
                job.Stage = AwaitingTenantPayment;
                break;
            case "returnOffset" when !open && resident && job.Stage == Invoiced && job.TenantPays:
                Check(input.FileId == job.InvoiceId && job.InvoiceId.HasValue && !job.Files.Any(f => f.Kind == RepairFileKind.Proof));
                job.TenantPays = false;
                break;
            case "withdrawOffset" when !open && owner && job.Stage == AwaitingTenantPayment:
            case "acceptOffset" or "declineOffset" when !open && resident && job.Stage == AwaitingTenantPayment:
                Check(input.FileId == job.InvoiceId && job.InvoiceId.HasValue);
                job.TenantPays = input.Action == "acceptOffset";
                job.Stage = Invoiced;
                break;
            default:
                throw new RepairRuleException("Esta ação não está disponível nesta fase.");
        }
        return true;
    }

    private sealed record Performance(int Invited, int QuotedCount, int Awarded, int Completed, int Missed,
        int Reviews, decimal? Rating);

    private async Task<Dictionary<Guid, Performance>> PerformanceAsync(Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var totals = await db.RepairInvitations.AsNoTracking().Where(j => ids.Contains(j.PartnerId) && j.InvitedAt != null)
            .GroupBy(j => j.PartnerId).Select(g => new
            {
                Id = g.Key, Invited = g.Count(), Quotes = g.Count(j => j.QuoteId != null),
                Awarded = g.Count(j => j.AwardedAt != null), Completed = g.Count(j => j.Stage == Settled),
                Missed = g.Sum(j => j.MissedVisits),
                Reviews = g.Count(j => j.TenantRating != null) + g.Count(j => j.LandlordRating != null),
                Stars = g.Sum(j => (j.LandlordRating ?? 0) + (j.TenantRating ?? 0))
            }).ToArrayAsync(ct);
        return totals.ToDictionary(x => x.Id, x => new Performance(x.Invited, x.Quotes, x.Awarded,
            x.Completed, x.Missed, x.Reviews, x.Reviews > 0 ? Math.Round((decimal)x.Stars / x.Reviews, 1) : null));
    }

    // One reminder per unchanged request. A new participant action resets the timer.
    [Hangfire.DisableConcurrentExecution(90)]
    public async Task RemindAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var cut = now.AddHours(-48);
        var pending = await (from job in db.RepairInvitations
            join ticket in db.Tickets on job.TicketId equals ticket.Id
            join lease in db.Leases on ticket.LeaseId equals lease.Id
            join partner in db.RepairPartners on job.PartnerId equals partner.Id
            where lease.Status == LeaseStatus.Active && lease.ManagementEndedAt == null &&
                  partner.Status == PartnerStatus.Approved && job.RemindedAt == null && job.UpdatedAt <= cut &&
                  job.Stage != Cancelled && job.Stage != Settled && job.Stage != Declined && job.Stage != NotSelected &&
                  ticket.Status != TicketStatus.Closed && (job.Stage != Working || job.IssueOpenedAt != null ||
                      job.ProposedAtUtc != null || job.ScheduledAtUtc <= cut)
            orderby job.UpdatedAt
            select new { Job = job, Ticket = ticket }).Take(100).ToListAsync(ct);
        foreach (var row in pending)
        {
            var j = row.Job;
            var t = row.Ticket;
            var target = j.IssueOpenedBy ?? (j.Stage switch
            {
                Invited or Confirmed or PaymentReported => j.PartnerId,
                Scheduling or Working when j.ProposedAtUtc.HasValue => j.ProposedByPartner ? t.TenantId : j.PartnerId,
                AwaitingContact or AwaitingTenantPayment or Working => t.TenantId,
                Invoiced when j.TenantPays => t.TenantId,
                Scheduling => j.PartnerId,
                _ => t.LandlordId
            });
            var updated = await db.RepairInvitations.Where(i => i.Id == j.Id && i.RemindedAt == null &&
                i.UpdatedAt == j.UpdatedAt && i.Stage == j.Stage)
                .ExecuteUpdateAsync(set => set.SetProperty(i => i.RemindedAt, now), ct);
            if (updated == 1)
                await mail.NotifyAsync([target], "Há um pedido de reparação a aguardar resposta. Consulta os próximos passos.",
                    target == j.PartnerId ? "/parceiros?pedido=" + j.Id : "/reparacoes/" + t.Id);
        }
    }
}
