using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;
using TrustRent.Modules.Leasing.Services;
using static TrustRent.Modules.Leasing.Services.RepairWorkflow;
using static TrustRent.Modules.Leasing.Models.RepairStage;

namespace TrustRent.Api.Services;

public sealed record PartnerApplication(string Name, string TaxNumber, string[] Trades, string District,
    string Municipality, double Latitude, double Longitude, int RadiusKm, string Terms, bool Accepted,
    string Phone, string CompanyName, string? Website = null, string? Logo = null,
    bool IsLawyer = false, string? Registration = null, Guid? Revision = null, bool ListInDirectory = false);
public sealed record RepairSelection(Guid[] Partners, string Trade, string? Brief, Guid[]? Photos);
public sealed record RepairDecision(string Action, Guid? FileId, DateTimeOffset? Visit = null, Guid? VisitRevision = null,
    Guid? Revision = null, string? Note = null, int? Rating = null, DateOnly? WarrantyUntil = null);
public sealed record RepairReview(Guid Revision, string Status, string? Note, bool RegistrationChecked = false);
public sealed record RepairContext(Ticket Ticket, Lease Lease, Property Home, List<RepairInvitation> Jobs);

public sealed partial class RepairPartners(LeasingDbContext db, CatalogDbContext catalog, IdentityDbContext identity,
    RepairMail mail, IConfiguration? config = null)
{
    private bool LegalEnabled => config?.GetValue<bool>("Partners:LegalEnabled") == true;
    public static readonly string[] LegalTopics = ["Rendas em atraso", "Renovação", "Cessação do contrato", "Obras e reparações", "Caução", "Outro assunto"];
    public static readonly string[] Trades = ["Canalização", "Eletricidade", "Pintura", "Carpintaria",
        "Eletrodomésticos", "Climatização", "Serralharia", "Construção civil", "Outra especialidade"];

    public async Task<string> EmailAsync(Guid user, CancellationToken ct) =>
        await identity.Users.Where(u => u.Id == user && !u.IsSuspended && u.AnonymizedAt == null)
            .Select(u => u.Email).SingleOrDefaultAsync(ct) ?? throw new UnauthorizedAccessException();

    public async Task ApplyAsync(Guid user, PartnerApplication input, CancellationToken ct)
    {
        await EmailAsync(user, ct);
        var partner = await db.RepairPartners.FindAsync([user], ct);
        var editing = partner?.Status == PartnerStatus.Approved;
        Check(partner == null || partner.Status is PartnerStatus.ChangesRequested or PartnerStatus.Approved,
            "Já existe uma candidatura em análise.");
        Check(partner == null || input.Revision == partner.Revision);
        var phone = input.Phone?.Replace(" ", "").TrimStart('+') ?? "";
        var url = input.Website?.Trim() ?? "";
        var registration = input.Registration?.Trim().ToUpperInvariant() ?? "";
        Check(phone.Length is >= 9 and <= 15 && phone.All(char.IsAsciiDigit) &&
              input.CompanyName?.Trim().Length is >= 2 and <= 140,
              "Confirma o nome da entidade e o telefone profissional.");
        Check(url.Length == 0 || (url.Length <= 250 && Uri.TryCreate(url, UriKind.Absolute, out var site) &&
            site.Scheme == "https" && site.UserInfo == "" && site.Host.Length > 0), "Indica um site que comece por https://.");
        Check(!input.IsLawyer || (LegalEnabled && registration.Length is >= 2 and <= 25), "Confirma a cédula profissional.");
        if (editing) Check(partner!.IsLawyer == input.IsLawyer && partner.TaxNumber == input.TaxNumber &&
            (partner.CompanyName.Length == 0 || partner.CompanyName == input.CompanyName?.Trim()) && partner.Registration == registration &&
            partner.Name == input.Name?.Trim(), "A alteração da identidade profissional exige nova validação.");
        Check(input.Accepted && input.Name?.Trim().Length is >= 2 and <= 100 && input.TaxNumber?.Length == 9 &&
              input.TaxNumber.All(char.IsAsciiDigit) && input.Terms?.Trim().Length is >= 5 and <= 500 &&
              input.Trades is { Length: > 0 } && input.Trades.All(t => (input.IsLawyer ? LegalTopics : Trades).Contains(t)) &&
              (input.IsLawyer || (input.RadiusKm is >= 1 and <= 1000 && ValidPin(input.Latitude, input.Longitude))),
              "Confirma os dados da candidatura e a base da equipa.");
        Check(await catalog.Municipalities.AnyAsync(m => m.Name == input.Municipality && m.IsActive &&
            m.District!.Name == input.District && m.District.IsActive, ct), "Escolhe um concelho válido.");
        if (partner == null)
        {
            partner = new RepairPartner { Id = user };
            db.Add(partner);
        }
        if (input.Logo != null && input.Logo != partner.Logo)
        {
            if (input.Logo.Length == 0) partner.Logo = "";
            else
            {
                const string prefix = "data:image/webp;base64,";
                Check(input.Logo.Length <= 250000 && input.Logo.StartsWith(prefix, StringComparison.Ordinal),
                    "Escolhe um logótipo mais pequeno.");
                try
                {
                    using var image = new MemoryStream(Convert.FromBase64String(input.Logo[prefix.Length..]));
                    await using var scaled = await TrustRent.Shared.Services.ImageOptimizer.OptimizeAsync(image, 256);
                    using var output = new MemoryStream();
                    await scaled.CopyToAsync(output, ct);
                    partner.Logo = prefix + Convert.ToBase64String(output.ToArray());
                }
                catch (Exception ex) when (ex is FormatException or InvalidDataException)
                { throw new RepairRuleException("Não foi possível ler o logótipo."); }
            }
        }
        partner.ListedAt = input.IsLawyer && input.ListInDirectory ? partner.ListedAt ?? DateTime.UtcNow : null;
        partner.IsLawyer = input.IsLawyer;
        partner.CompanyName = input.CompanyName!.Trim();
        partner.Phone = (input.Phone!.Trim().StartsWith('+') ? "+" : "") + phone;
        partner.Website = url;
        partner.Registration = input.IsLawyer ? registration : "";
        partner.Name = input.Name!.Trim();
        partner.TaxNumber = input.TaxNumber!;
        partner.Trades = input.Trades!.Distinct().ToArray();
        partner.RadiusKm = input.IsLawyer ? 0 : input.RadiusKm;
        partner.District = input.District;
        partner.Municipality = input.Municipality;
        partner.Latitude = input.IsLawyer ? 0 : input.Latitude;
        partner.Longitude = input.IsLawyer ? 0 : input.Longitude;
        partner.Terms = input.Terms!.Trim();
        if (!editing)
        {
            partner.Status = PartnerStatus.Pending;
            partner.ReviewNote = "";
            partner.AppliedAt = DateTime.UtcNow;
        }
        partner.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
    }

    public async Task<object> ProfileAsync(Guid user, CancellationToken ct)
    {
        var email = await EmailAsync(user, ct);
        var profile = await db.RepairPartners.AsNoTracking().SingleOrDefaultAsync(p => p.Id == user, ct);
        var jobs = await (from job in db.RepairInvitations
                          join ticket in db.Tickets on job.TicketId equals ticket.Id
                          join lease in db.Leases on ticket.LeaseId equals lease.Id
                          where job.PartnerId == user && job.InvitedAt != null &&
                              lease.Status == LeaseStatus.Active && lease.ManagementEndedAt == null
                          orderby job.UpdatedAt descending
                          select new { job.Id, job.Trade, job.Stage, job.UpdatedAt, job.ScheduledAtUtc, job.ProposedAtUtc, job.ProposedByPartner }).ToListAsync(ct);
        var performance = profile is { IsLawyer: false, Status: PartnerStatus.Approved }
            ? await PerformanceAsync([user], ct) : [];
        var legal = await (from r in db.LegalRequests.AsNoTracking()
                           join l in db.Leases on r.LeaseId equals l.Id
                           where LegalEnabled && r.LawyerId == user && r.ClosedAt == null && r.ExpiresAt > DateTime.UtcNow &&
                               (r.Historical ? l.Status == LeaseStatus.Expired || l.Status == LeaseStatus.TerminatedEarly :
                                   l.Status == LeaseStatus.Active && l.ManagementEndedAt == null)
                           orderby r.CreatedAt descending select r)
            .Select(r => new { r.Id, r.Status, r.CreatedAt, r.ExpiresAt }).ToListAsync(ct);
        return new { email, profile, performance = performance.GetValueOrDefault(user), trades = Trades, legalEnabled = LegalEnabled, topics = LegalTopics,
            legal = profile is { IsLawyer: true, Status: PartnerStatus.Approved } ? legal : [],
            jobs = profile?.Status == PartnerStatus.Approved ? jobs : [] };
    }

    public async Task<List<object>> ApplicationsAsync(CancellationToken ct)
    {
        var list = await db.RepairPartners.AsNoTracking().OrderByDescending(p => p.AppliedAt).ToListAsync(ct);
        var emails = await EmailsAsync(list.Select(p => p.Id).ToArray(), ct);
        return list.Select(p => (object)new { profile = p, email = emails.GetValueOrDefault(p.Id) }).ToList();
    }

    public async Task<(PartnerStatus Before, PartnerStatus After)> ReviewAsync(Guid id, RepairReview input, CancellationToken ct)
    {
        var p = await db.RepairPartners.FindAsync([id], ct) ?? throw new KeyNotFoundException();
        var before = p.Status;
        Check(input.Revision == p.Revision);
        var next = (before, input.Status) switch
        {
            (PartnerStatus.Pending or PartnerStatus.Suspended, "Approved") => PartnerStatus.Approved,
            (PartnerStatus.Pending, "ChangesRequested") => PartnerStatus.ChangesRequested,
            (PartnerStatus.Pending, "Rejected") => PartnerStatus.Rejected,
            (PartnerStatus.Approved, "Suspended") => PartnerStatus.Suspended,
            _ => throw new RepairRuleException("Decisão indisponível.")
        };
        Check(input.Note?.Length is not > 500 && (next == PartnerStatus.Approved || !string.IsNullOrWhiteSpace(input.Note)),
            "Indica o motivo da decisão.");
        if (next == PartnerStatus.Approved)
        {
            Check(!p.IsLawyer || (LegalEnabled && input.RegistrationChecked),
                "Confirma a inscrição ativa na Ordem dos Advogados.");
            await EmailAsync(id, ct);
        }
        p.Status = next;
        p.ReviewNote = input.Note?.Trim() ?? "";
        p.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await mail.NotifyAsync([id], "A candidatura à rede de reparações foi atualizada.", "/parceiros");
        return (before, next);
    }

    private async Task<Dictionary<Guid, string>> EmailsAsync(Guid[] ids, CancellationToken ct) =>
        await identity.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && !u.IsSuspended && u.AnonymizedAt == null)
            .Select(u => new { u.Id, u.Email }).ToDictionaryAsync(u => u.Id, u => u.Email, ct);

    private static bool ValidPin(double lat, double lng) =>
        lat is >= 36 and <= 43 && lng is >= -10 and <= -6 ||
        lat is >= 32 and <= 34 && lng is >= -18 and <= -16 ||
        lat is >= 36 and <= 40 && lng is >= -32 and <= -24;

    public static double? Distance(Property home, RepairPartner p)
    {
        if (!ValidPin(home.Latitude, home.Longitude) || !ValidPin(p.Latitude, p.Longitude) ||
            (home.Latitude == 38.7223 && home.Longitude == -9.1393 && home.Municipality != "Lisboa")) return null;
        const double rad = Math.PI / 180;
        var a = Math.Pow(Math.Sin((home.Latitude - p.Latitude) * rad / 2), 2) +
                Math.Cos(home.Latitude * rad) * Math.Cos(p.Latitude * rad) *
                Math.Pow(Math.Sin((home.Longitude - p.Longitude) * rad / 2), 2);
        return 12742 * Math.Asin(Math.Sqrt(Math.Clamp(a, 0, 1)));
    }

    private static string Land(string district) => district.StartsWith("Ilha ", StringComparison.OrdinalIgnoreCase)
        ? district : "Continente";

    private async Task<RepairContext> LoadAsync(Guid ticketId, CancellationToken ct)
    {
        var ticket = await db.Tickets.Include(t => t.Attachments).SingleOrDefaultAsync(t => t.Id == ticketId, ct)
            ?? throw new KeyNotFoundException();
        var lease = await db.Leases.AsNoTracking().SingleOrDefaultAsync(l => l.Id == ticket.LeaseId &&
            l.Status == LeaseStatus.Active && l.ManagementEndedAt == null &&
            l.TenantId == ticket.TenantId && l.LandlordId == ticket.LandlordId, ct) ?? throw new KeyNotFoundException();
        var home = await catalog.Properties.AsNoTracking().SingleOrDefaultAsync(p => p.Id == lease.PropertyId &&
            p.LandlordId == ticket.LandlordId, ct) ?? throw new KeyNotFoundException();
        var jobs = await db.RepairInvitations.Include(i => i.Files).Where(i => i.TicketId == ticketId).ToListAsync(ct);
        return new(ticket, lease, home, jobs);
    }

    private async Task<RepairContext> ResidentAsync(Guid ticketId, Guid user, CancellationToken ct)
    {
        await EmailAsync(user, ct);
        if (!await db.Tickets.AnyAsync(t => t.Id == ticketId && (t.TenantId == user || t.LandlordId == user), ct))
            throw new UnauthorizedAccessException();
        return await LoadAsync(ticketId, ct);
    }

    public async Task<object> BoardAsync(Guid ticketId, Guid user, CancellationToken ct)
    {
        var (ticket, lease, home, jobs) = await ResidentAsync(ticketId, user, ct);
        var landlord = user == ticket.LandlordId;
        var bidding = ticket.Status is TicketStatus.Open or TicketStatus.InProgress && ticket.AwardedInvitationId == null;
        var known = jobs.Select(j => j.PartnerId).ToArray();
        var profiles = await db.RepairPartners.AsNoTracking().Where(p => known.Contains(p.Id) ||
            (bidding && !p.IsLawyer && p.Status == PartnerStatus.Approved))
            .Select(p => new RepairPartner { Id = p.Id, Status = p.Status, Name = p.Name, Terms = p.Terms,
                Phone = p.Phone, Website = p.Website, CompanyName = p.CompanyName, Logo = p.Logo,
                District = p.District, Municipality = p.Municipality, Trades = p.Trades,
                Latitude = p.Latitude, Longitude = p.Longitude, RadiusKm = p.RadiusKm }).ToListAsync(ct);
        var emails = await EmailsAsync(profiles.Select(p => p.Id).ToArray(), ct);
        var performance = await PerformanceAsync(profiles.Select(p => p.Id).ToArray(), ct);
        var partners = profiles.Where(p => bidding && (landlord || !known.Contains(p.Id)) &&
            p.Status == PartnerStatus.Approved && emails.ContainsKey(p.Id) &&
            p.Id != user && p.Id != ticket.TenantId && p.Id != ticket.LandlordId && p.Id != lease.CoTenantId && p.Id != lease.GuarantorUserId)
            .Select(p => new { p.Id, p.Name, p.Phone, p.Website, p.CompanyName, p.Logo, p.Trades, p.Terms, p.Municipality, p.RadiusKm, email = emails[p.Id],
                crossing = Land(home.District) != Land(p.District), km = Distance(home, p),
                sameTown = p.Municipality == home.Municipality && p.District == home.District,
                nearDistrict = home.District == p.District })
            .OrderBy(p => p.crossing).ThenBy(p => p.km ?? (p.sameTown ? 0 : p.nearDistrict ? 1 : 2))
            .ThenBy(p => p.Name).ThenBy(p => p.Id)
            .Select(p => new { p.Id, p.Name, p.Phone, p.Website, p.CompanyName, p.Logo, p.Trades, p.Terms, p.Municipality, p.RadiusKm, p.email,
                rating = performance.GetValueOrDefault(p.Id)?.Rating, reviews = performance.GetValueOrDefault(p.Id)?.Reviews ?? 0,
                p.crossing, p.sameTown, km = p.km.HasValue ? Math.Round(p.km.Value, 1) : (double?)null }).ToList();
        var list = jobs.Where(i => landlord || i.Stage == Suggested || i.AwardedAt.HasValue)
            .Select(i => new { i.Id, i.PartnerId, i.Trade, i.Stage, i.UpdatedAt, i.ShareContact,
                revision = ticket.RepairVersion, i.CancelledAt, i.MissedVisits, i.Issue, i.IssueOpenedAt,
                canResolve = i.IssueOpenedBy == user, i.WarrantyUntil, i.TenantPays, i.RentCredit,
                myRating = landlord ? i.LandlordRating : i.TenantRating,
                i.ProposedAtUtc, i.ProposedByPartner, i.ScheduledAtUtc, i.VisitRevision,
                phone = i.AwardedAt.HasValue ? profiles.Single(p => p.Id == i.PartnerId).Phone : null,
                name = profiles.Single(p => p.Id == i.PartnerId).Name,
                email = i.AwardedAt.HasValue ? emails.GetValueOrDefault(i.PartnerId) : null, i.QuoteId, i.InvoiceId, i.ProofId,
                files = landlord ? i.Files.ToArray() : i.Files.Where(f => TenantFile(i, f)).ToArray() });
        return new { landlord, bidding, ticket.Status, trades = Trades, partners, invitations = list,
            ticket.AwardedInvitationId, ticket.RepairVersion };
    }

    private async Task<(RepairContext Room, RepairInvitation Job)> JobAsync(Guid id, Guid user, CancellationToken ct)
    {
        await EmailAsync(user, ct);
        var link = await db.RepairInvitations.AsNoTracking().Where(i => i.Id == id && i.InvitedAt != null)
            .Select(i => new { i.PartnerId, i.TicketId }).SingleOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException();
        if (user != link.PartnerId && !await db.Tickets.AnyAsync(t => t.Id == link.TicketId &&
            (t.LandlordId == user || t.TenantId == user), ct)) throw new UnauthorizedAccessException();
        var room = await LoadAsync(link.TicketId, ct);
        var job = room.Jobs.Single(i => i.Id == id);
        if (user == job.PartnerId)
        {
            if (job.Stage is Declined or NotSelected or Settled or Cancelled ||
                !await db.RepairPartners.AnyAsync(p => p.Id == user && p.Status == PartnerStatus.Approved, ct))
                throw new UnauthorizedAccessException();
            Check(room.Ticket.AwardedInvitationId == id || (room.Ticket.AwardedInvitationId == null &&
                room.Ticket.Status is TicketStatus.Open or TicketStatus.InProgress));
        }
        return (room, job);
    }

    public async Task<string> PhotoSourceAsync(Guid id, Guid photo, Guid user, CancellationToken ct)
    {
        var (room, job) = await JobAsync(id, user, ct);
        if (job.PartnerId != user || !job.PhotoIds.Contains(photo)) throw new UnauthorizedAccessException();
        await ConfirmFileAccessAsync(room, job, user, ct);
        return room.Ticket.Attachments.SingleOrDefault(a => a.Id == photo)?.StorageUrl ?? throw new KeyNotFoundException();
    }

    public async Task<object> PartnerViewAsync(Guid id, Guid user, CancellationToken ct)
    {
        var (room, job) = await JobAsync(id, user, ct);
        if (job.PartnerId != user) throw new UnauthorizedAccessException();
        var home = room.Home;
        var contact = CanSeeContact(job) ? new {
            email = await EmailAsync(room.Ticket.TenantId, ct),
            address = $"{home.Street}, {home.DoorNumber}, {home.PostalCode} {home.Municipality}"
        } : null;
        return new { job.Id, job.Stage, job.Trade, job.Brief, home.Municipality, room.Ticket.Priority,
            photos = room.Ticket.Attachments.Where(a => job.PhotoIds.Contains(a.Id)).Select(a => a.Id),
            job.ProposedAtUtc, job.ProposedByPartner, job.ScheduledAtUtc, job.VisitRevision,
            revision = room.Ticket.RepairVersion, job.Issue, job.IssueOpenedAt, job.MissedVisits,
            canResolve = job.IssueOpenedBy == user, job.WarrantyUntil, job.TenantPays,
            contact, job.QuoteId, job.InvoiceId, job.ProofId, job.Files };
    }
}
