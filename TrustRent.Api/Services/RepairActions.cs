using Microsoft.EntityFrameworkCore;
using TrustRent.Shared.Models;
using TrustRent.Shared.Communications;
using TrustRent.Modules.Leasing.Models;
using static TrustRent.Modules.Leasing.Models.RepairStage;
using static TrustRent.Modules.Leasing.Services.RepairWorkflow;

namespace TrustRent.Api.Services;

public sealed partial class RepairPartners
{
    private void Record(Ticket ticket, RepairInvitation job, Guid actor, string action, Guid? file = null, string? note = null)
    {
        ticket.RepairVersion = Guid.NewGuid();
        job.RemindedAt = null;
        job.UpdatedAt = DateTime.UtcNow;
        ticket.UpdatedAt = job.UpdatedAt;
        db.RepairEvents.Add(new RepairEvent { ActorId = actor, Action = action, FileId = file, Note = note,
            InvitationId = job.Id, CreatedAt = job.UpdatedAt });
    }

    public async Task InviteAsync(Guid ticketId, Guid user, RepairSelection input, CancellationToken ct)
    {
        var (ticket, lease, _, jobs) = await ResidentAsync(ticketId, user, ct);
        Check(ticket.Status is TicketStatus.Open or TicketStatus.InProgress && ticket.AwardedInvitationId == null);
        var landlord = user == ticket.LandlordId;
        var ids = input.Partners?.Distinct().ToArray() ?? [];
        Check(Trades.Contains(input.Trade) && ids.Length is > 0 and <= 10 &&
              !ids.Any(id => id == ticket.LandlordId || id == ticket.TenantId || id == lease.CoTenantId || id == lease.GuarantorUserId),
              "Escolhe até dez profissionais da especialidade.");
        var selected = await db.RepairPartners.Where(p => ids.Contains(p.Id) && !p.IsLawyer && p.Status == PartnerStatus.Approved)
            .Select(p => p.Trades).ToListAsync(ct);
        Check(selected.Count == ids.Length && selected.All(t => t.Contains(input.Trade)) &&
              (await EmailsAsync(ids, ct)).Count == ids.Length, "Um dos parceiros já não está disponível.");
        var photos = input.Photos?.Distinct().ToArray() ?? [];
        if (landlord)
            Check(input.Brief?.Trim().Length is >= 5 and <= 2400 &&
                  photos.All(photo => ticket.Attachments.Any(a => a.Id == photo)),
                  "Revê o texto e as fotografias a partilhar.");
        foreach (var partner in ids)
        {
            var job = jobs.SingleOrDefault(i => i.PartnerId == partner);
            if (job == null)
            {
                job = new RepairInvitation { TicketId = ticket.Id, PartnerId = partner };
                db.Add(job);
            }
            else
            {
                Check(landlord && job.Stage is Suggested or NotSelected, "Este parceiro já foi sugerido ou convidado.");
                CheckVersionCapacity(job, RepairFileKind.Quote);
                job.QuoteId = null;
            }
            job.Trade = input.Trade;
            job.Stage = landlord ? Invited : Suggested;
            if (landlord)
            {
                job.InvitedAt = DateTime.UtcNow;
                job.Brief = input.Brief!.Trim();
                job.PhotoIds = photos;
            }
            Record(ticket, job, user, landlord ? "invite" : "suggest");
        }
        await db.SaveChangesAsync(ct);
        if (landlord)
        {
            foreach (var job in db.RepairInvitations.Local.Where(i => i.TicketId == ticket.Id && ids.Contains(i.PartnerId)).ToArray())
                await mail.NotifyAsync([job.PartnerId], "Recebeste um pedido de orçamento. Consulta os detalhes e indica a tua disponibilidade.",
                    "/parceiros?pedido=" + job.Id, CommunicationEmailTemplateKeys.PartnerRequest, "partnerJob", job.Id);
        }
        else await mail.NotifyAsync([ticket.LandlordId], "Tens sugestões de profissionais para uma reparação.", "/reparacoes/" + ticket.Id);
    }

    public async Task DecideAsync(Guid id, Guid user, RepairDecision input, CancellationToken ct)
    {
        var (room, job) = await JobAsync(id, user, ct);
        var ticket = room.Ticket;
        var now = DateTime.UtcNow;
        Guid[] others = [];
        if (Bidding(job.Stage))
        {
            Check(ticket.AwardedInvitationId == null && ticket.Status is TicketStatus.Open or TicketStatus.InProgress);
            if (input.Action == "award")
            {
                Check(await db.RepairPartners.AnyAsync(p => p.Id == job.PartnerId && p.Status == PartnerStatus.Approved, ct),
                    "Este parceiro já não está disponível.");
                await EmailAsync(job.PartnerId, ct);
                var losing = room.Jobs.Where(i => i.Id != job.Id && Bidding(i.Stage)).ToArray();
                others = losing.Where(i => i.Stage != Suggested).Select(i => i.PartnerId).ToArray();
                Award(ticket, room.Jobs, job, user, input.FileId, now);
                foreach (var other in losing) Record(ticket, other, user, "notSelected");
            }
            else if (input.Action == "revision" && user == ticket.LandlordId && job.Stage == Quoted)
            {
                Check(input.FileId == job.QuoteId);
                CheckVersionCapacity(job, RepairFileKind.Quote);
                job.Stage = Invited;
                job.QuoteId = null;
            }
            else if (input.Action == "decline" && (user == job.PartnerId || user == ticket.LandlordId))
                job.Stage = Declined;
            else throw new UnauthorizedAccessException();
        }
        else if (HandleFollowUp(ticket, job, user, input, now))
        {
            Record(ticket, job, user, input.Action, input.FileId, input.Note?.Trim());
            await db.SaveChangesAsync(ct);
            if (input.Action != "rate") await NotifyChangeAsync(ticket, job, user);
            return;
        }
        else if (input.Action is "proposeVisit" or "acceptVisit")
            ArrangeVisit(ticket, job, user, input.Action, input.Visit, input.VisitRevision, now);
        else Proceed(ticket, job, user, input.Action, input.FileId, now);
        if (input.Action == "received" && job.TenantPays)
        {
            var lease = await db.Leases.SingleAsync(l => l.Id == ticket.LeaseId, ct);
            Check(lease.Status == LeaseStatus.Active && lease.ManagementEndedAt == null && lease.TenantId == ticket.TenantId);
            lease.BillingVersion = Guid.NewGuid();
            job.RentCredit = job.Files.Single(f => f.Id == job.InvoiceId).Total;
        }
        Record(ticket, job, user, input.Action, input.FileId);
        await db.SaveChangesAsync(ct);
        if (input.Action is "proposeVisit" or "acceptVisit")
        {
            var accepted = input.Action == "acceptVisit";
            var date = (accepted ? job.ScheduledAtUtc : job.ProposedAtUtc)!.Value;
            var azores = room.Home.Longitude < -23 || room.Home.District.StartsWith("Ilha ") &&
                !room.Home.District.Contains("Madeira") && !room.Home.District.Contains("Porto Santo");
            var local = TimeZoneInfo.ConvertTimeFromUtc(date, TimeZoneInfo.FindSystemTimeZoneById(azores ? "Atlantic/Azores" : "Europe/Lisbon"));
            var message = (accepted ? "Intervenção confirmada para " : "Nova proposta de horário para ") +
                local.ToString("dd/MM/yyyy 'às' HH:mm") + (azores ? " (Açores)." : " (hora de Lisboa).");
            var template = accepted ? CommunicationEmailTemplateKeys.PartnerScheduled : CommunicationEmailTemplateKeys.PartnerVisit;
            if (accepted || user != job.PartnerId)
                await mail.NotifyAsync([job.PartnerId], message, "/parceiros?pedido=" + job.Id, template, "partnerJob", job.Id);
            await mail.NotifyAsync(accepted ? [ticket.TenantId, ticket.LandlordId] : user == job.PartnerId ? [ticket.TenantId] : [],
                message, "/reparacoes/" + ticket.Id, template, "ticket", ticket.Id);
            return;
        }
        await mail.NotifyAsync(others, "O pedido de orçamento foi encerrado. Foi escolhido outro profissional.", "/parceiros");
        await NotifyChangeAsync(ticket, job, user);
    }

    private async Task NotifyChangeAsync(Ticket ticket, RepairInvitation job, Guid actor)
    {
        if (actor != ticket.LandlordId)
            await mail.NotifyAsync([ticket.LandlordId], "Há uma atualização no pedido de reparação.", "/reparacoes/" + ticket.Id);
        if (actor != job.PartnerId)
            await mail.NotifyAsync([job.PartnerId], "Há uma atualização na tua intervenção.",
                job.Stage is Declined or Cancelled or Settled ? "/parceiros" : "/parceiros?pedido=" + job.Id);
        if (actor != ticket.TenantId && job.AwardedAt.HasValue)
            await mail.NotifyAsync([ticket.TenantId], "Há uma atualização na reparação do teu imóvel.", "/reparacoes/" + ticket.Id);
    }

    // The scan or remote image fetch may outlive the permission checked at the start of the request.
    private async Task ConfirmFileAccessAsync(RepairContext room, RepairInvitation job, Guid user, CancellationToken ct)
    {
        await EmailAsync(user, ct);
        if (!await (from t in db.Tickets.AsNoTracking()
                    join lease in db.Leases on t.LeaseId equals lease.Id
                    where t.Id == room.Ticket.Id && t.RepairVersion == room.Ticket.RepairVersion &&
                        t.LandlordId == room.Ticket.LandlordId && t.TenantId == room.Ticket.TenantId &&
                        lease.Id == room.Lease.Id && lease.Status == LeaseStatus.Active && lease.ManagementEndedAt == null &&
                        lease.LandlordId == t.LandlordId && lease.TenantId == t.TenantId &&
                        (user == t.LandlordId || user == t.TenantId || user == job.PartnerId &&
                            db.RepairPartners.Any(p => p.Id == user && p.Status == PartnerStatus.Approved))
                    select t.Id).AnyAsync(ct))
            throw new UnauthorizedAccessException();
    }

    public async Task UploadAsync(Guid id, Guid user, RepairFileKind kind, decimal total, string? note, Guid? expected,
        Func<Task<byte[]>> read, IApplicationPdfScanner scanner, CancellationToken ct)
    {
        var (room, job) = await JobAsync(id, user, ct);
        Check(note?.Trim().Length is >= 2 and <= 600, "Indica os detalhes do documento.");
        var file = new RepairFile { InvitationId = id, Total = total, Kind = kind, Note = note!.Trim(), CreatedAt = DateTime.UtcNow };
        Attach(room.Ticket, job, user, file, expected);
        var bytes = await read();
        await scanner.InspectAsync(bytes, null, ct);
        await ConfirmFileAccessAsync(room, job, user, ct);
        db.Add(file);
        db.RepairPdfs.Add(new RepairPdf { Id = file.Id, Content = Convert.ToBase64String(bytes) });
        Record(room.Ticket, job, user, kind.ToString(), file.Id);
        await db.SaveChangesAsync(ct);
        await NotifyChangeAsync(room.Ticket, job, user);
    }

    public async Task<byte[]> DownloadAsync(Guid id, Guid file, Guid user, CancellationToken ct)
    {
        var (room, job) = await JobAsync(id, user, ct);
        var info = job.Files.SingleOrDefault(f => f.Id == file);
        if (info == null || user != job.PartnerId && user != room.Ticket.LandlordId &&
            !(user == room.Ticket.TenantId && TenantFile(job, info)))
            throw new UnauthorizedAccessException();
        var content = await db.RepairPdfs.AsNoTracking().Where(p => p.Id == file).Select(p => p.Content)
            .SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException();
        var bytes = Convert.FromBase64String(content);
        await ConfirmFileAccessAsync(room, job, user, ct);
        return bytes;
    }
}
