using TrustRent.Modules.Leasing.Models;
using static TrustRent.Modules.Leasing.Models.RepairStage;

namespace TrustRent.Modules.Leasing.Services;

public sealed class RepairRuleException(string message) : InvalidOperationException(message);

public static class RepairWorkflow
{
    public static bool Bidding(RepairStage stage) => stage is Suggested or Invited or Quoted;
    public static bool CanSeeContact(RepairInvitation job) =>
        job.IssueOpenedAt == null && job.ShareContact && job.Stage is Scheduling or Working or AwaitingVerification;

    public static void Check(bool allowed, string message = "O pedido mudou. Atualiza antes de continuar.")
    {
        if (!allowed) throw new RepairRuleException(message);
    }

    public static void CheckVersionCapacity(RepairInvitation job, RepairFileKind kind) =>
        Check(job.Files.Count(f => f.Kind == kind) < 30,
            "Atingiste o limite de versões deste documento. Contacta o apoio.");

    public static void Award(Ticket ticket, IReadOnlyList<RepairInvitation> bids, RepairInvitation chosen,
        Guid actor, Guid? quoteId, DateTime now)
    {
        if (actor != ticket.LandlordId) throw new UnauthorizedAccessException();
        Check(ticket.Status is TicketStatus.Open or TicketStatus.InProgress && ticket.AwardedInvitationId == null);
        Check(chosen.TicketId == ticket.Id && bids.Contains(chosen) && chosen.Stage == Quoted &&
              quoteId != null && chosen.QuoteId == quoteId, "Confirma a versão atual do orçamento.");
        ticket.AwardedInvitationId = chosen.Id;
        ticket.Status = TicketStatus.InProgress;
        chosen.AwardedAt = now;
        chosen.Stage = AwaitingContact;
        foreach (var other in bids.Where(i => i.TicketId == ticket.Id && i.Id != chosen.Id && Bidding(i.Stage)))
        {
            other.Stage = NotSelected;
            other.UpdatedAt = now;
        }
    }

    public static void ArrangeVisit(Ticket ticket, RepairInvitation job, Guid actor, string action,
        DateTimeOffset? visit, Guid? revision, DateTime now)
    {
        Check(job.IssueOpenedAt == null && ticket.AwardedInvitationId == job.Id && ticket.Id == job.TicketId &&
              ticket.Status == TicketStatus.InProgress && job.Stage is Scheduling or Working);
        var partner = job.PartnerId == actor;
        if (!partner && actor != ticket.TenantId) throw new UnauthorizedAccessException();
        Check(job.VisitRevision == revision, "O horário mudou. Confirma a proposta atual.");
        if (action == "proposeVisit")
        {
            Check(visit.HasValue && visit.Value.UtcDateTime > now && visit.Value.UtcDateTime <= now.AddDays(15),
                "Escolhe uma data futura nas próximas duas semanas.");
            job.ProposedAtUtc = visit!.Value.UtcDateTime;
            job.ProposedByPartner = partner;
        }
        else
        {
            Check(action == "acceptVisit" && job.ProposedAtUtc > now && partner != job.ProposedByPartner,
                "Só a outra pessoa pode confirmar uma proposta válida.");
            job.ScheduledAtUtc = job.ProposedAtUtc;
            job.ProposedAtUtc = null;
            job.Stage = Working;
        }
        job.VisitRevision = Guid.NewGuid();
    }

    public static void Proceed(Ticket ticket, RepairInvitation job, Guid actor, string action, Guid? fileId, DateTime now)
    {
        Check(job.IssueOpenedAt == null && ticket.AwardedInvitationId == job.Id && ticket.Id == job.TicketId && ticket.Status != TicketStatus.Closed);
        var owner = actor == ticket.LandlordId;
        var resident = actor == ticket.TenantId;
        var supplier = actor == job.PartnerId;
        switch (job.Stage, action)
        {
            case (AwaitingContact, "share" or "mediate") when resident:
                job.ShareContact = action == "share";
                job.Stage = Scheduling;
                break;
            case (Working, "done") when supplier:
                job.Stage = AwaitingVerification;
                break;
            case (AwaitingVerification, "rework") when owner || resident:
                job.Stage = Working;
                break;
            case (Working, "confirm") when resident:
            case (AwaitingVerification, "verify") when owner:
                job.ProposedAtUtc = null;
                job.ConfirmedBy = actor;
                job.ShareContact = false;
                job.Stage = Confirmed;
                ticket.Status = TicketStatus.Resolved;
                ticket.ResolvedAt = now;
                break;
            case (Invoiced, "correctInvoice") when owner && !job.TenantPays && fileId == job.InvoiceId:
                CheckVersionCapacity(job, RepairFileKind.Invoice);
                job.InvoiceId = null;
                job.Stage = Confirmed;
                break;
            case (PaymentReported, "received") when supplier && fileId == job.ProofId:
                job.Stage = Settled;
                ticket.Status = TicketStatus.Closed;
                break;
            case (PaymentReported, "checkProof") when supplier && fileId == job.ProofId:
                CheckVersionCapacity(job, RepairFileKind.Proof);
                job.ProofId = null;
                job.Stage = Invoiced;
                break;
            default:
                throw new RepairRuleException("Esta ação não está disponível nesta fase.");
        }
    }

    public static void Attach(Ticket ticket, RepairInvitation job, Guid actor, RepairFile file, Guid? expected)
    {
        Check(job.IssueOpenedAt == null && ticket.Id == job.TicketId && file.InvitationId == job.Id);
        // Keep separate limits so quote revisions cannot exhaust invoice and receipt capacity.
        CheckVersionCapacity(job, file.Kind);
        Check(file.Total > 0 && file.Total <= 9999999 && decimal.Round(file.Total, 2) == file.Total,
            "Indica o valor total com IVA, até duas casas decimais.");
        switch (job.Stage, file.Kind)
        {
            case (Invited, RepairFileKind.Quote) when job.PartnerId == actor && ticket.AwardedInvitationId == null:
                Check(ticket.Status is TicketStatus.Open or TicketStatus.InProgress);
                job.QuoteId = file.Id;
                job.Stage = Quoted;
                break;
            case (Confirmed, RepairFileKind.Invoice) when actor == job.PartnerId && ticket.AwardedInvitationId == job.Id:
                Check(file.Total <= job.Files.Single(f => f.Id == job.QuoteId).Total,
                    "A fatura excede o orçamento aprovado.");
                job.InvoiceId = file.Id;
                job.Stage = Invoiced;
                break;
            case (Invoiced, RepairFileKind.Proof) when actor == (job.TenantPays ? ticket.TenantId : ticket.LandlordId) &&
                ticket.AwardedInvitationId == job.Id:
                Check(expected == job.InvoiceId && file.Total == job.Files.Single(f => f.Id == job.InvoiceId).Total,
                    "Confirma o valor e a versão da fatura.");
                job.ProofId = file.Id;
                job.Stage = PaymentReported;
                break;
            default:
                throw new RepairRuleException("Não é possível enviar este documento nesta fase.");
        }
        job.Files.Add(file);
    }
}
