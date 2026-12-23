using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Communications;
using TrustRent.Shared.Models;
using static TrustRent.Modules.Leasing.Services.RepairWorkflow;
using static TrustRent.Modules.Leasing.Models.LegalStatus;

namespace TrustRent.Api.Services;

public sealed record LegalInvitation(Guid ListingId, string Topic, string Brief, bool Confirmed, bool Historical = false);
public sealed record LegalDecision(string Action, Guid Revision, bool Contract = false, bool Payments = false);

public sealed partial class RepairPartners
{
    private static Guid[] Parties(Lease l) => new Guid?[] { l.LandlordId, l.TenantId, l.CoTenantId, l.GuarantorUserId }
        .Concat(l.Signatures.Select(x => (Guid?)x.UserId)).OfType<Guid>().Distinct().ToArray();

    private async Task<Lease> LegalLeaseAsync(Guid id, Guid requester, CancellationToken ct, bool? historical = null)
    {
        if (!LegalEnabled) throw new KeyNotFoundException();
        await EmailAsync(requester, ct);
        var lease = await db.Leases.AsNoTracking().Include(l => l.Signatures).SingleOrDefaultAsync(l =>
            l.Id == id && (l.LandlordId == requester || l.TenantId == requester) &&
            (l.Status == LeaseStatus.Active && l.ManagementEndedAt == null ||
             l.Status == LeaseStatus.Expired || l.Status == LeaseStatus.TerminatedEarly), ct) ?? throw new KeyNotFoundException();
        if (historical.HasValue && historical.Value != (lease.Status != LeaseStatus.Active))
            throw new KeyNotFoundException();
        return lease;
    }

    private static bool Signed(Lease lease) => lease.ContractSignedAt != null && !string.IsNullOrEmpty(lease.ContractFilePath);

    // A profile revision identifies the exact listing the client reviewed, never the sign-in account.
    private IQueryable<RepairPartner> DirectoryFor(Lease lease)
    {
        var excluded = Parties(lease);
        return db.RepairPartners.AsNoTracking().Where(p => p.Status == PartnerStatus.Approved &&
            p.IsLawyer && !p.LegalIntakePaused && p.ListedAt != null && p.Registration != "" && !excluded.Contains(p.Id));
    }

    public async Task<object> CasesAsync(Guid leaseId, Guid requester, CancellationToken ct)
    {
        var lease = await LegalLeaseAsync(leaseId, requester, ct);
        var historical = lease.Status != LeaseStatus.Active;
        var listings = await DirectoryFor(lease).Select(p => new
        {
            p.Id, p.Revision, p.Name, p.CompanyName, p.Registration, p.Trades, p.Terms, p.District,
            p.Municipality, p.Website, p.Phone, p.Logo
        }).ToListAsync(ct);
        var requests = await (from r in db.LegalRequests.AsNoTracking()
                              join p in db.RepairPartners on r.LawyerId equals p.Id
                              where r.LeaseId == leaseId && r.RequesterId == requester
                              orderby r.CreatedAt descending
                              select new { r.Id, r.LawyerId, r.Revision, r.Topic, r.Brief, r.Status, r.ExpiresAt, r.CreatedAt,
                                  r.IncludeContract, r.IncludePayments, r.Historical, r.Progress, p.Name, p.CompanyName, p.Registration,
                                  available = p.Status == PartnerStatus.Approved }).ToListAsync(ct);
        var emails = await EmailsAsync(listings.Select(p => p.Id).Concat(requests.Select(r => r.LawyerId)).Distinct().ToArray(), ct);
        var now = DateTime.UtcNow;
        var active = requests.Where(r => r.Status != Closed && r.ExpiresAt > now && r.Historical == historical)
            .Select(r => r.LawyerId).ToHashSet();
        var lawyers = listings.Where(p => emails.ContainsKey(p.Id))
            .OrderBy(p => p.Name, StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("pt-PT"), true))
            .ThenBy(p => p.Registration)
            .Select(p => new
            {
                listingId = p.Revision, p.Name, p.CompanyName, p.Registration, p.Trades, p.Terms,
                p.Municipality, p.District, p.Phone, p.Website, p.Logo, email = emails[p.Id],
                hasRequest = active.Contains(p.Id)
            });
        return new { topics = LegalTopics, signed = Signed(lease), historical, lawyers,
            requests = requests.Select(r => new
            {
                r.Id, r.Revision, r.Topic, r.Brief, r.Progress,
                status = r.ExpiresAt <= now || r.Historical != historical ? Closed : r.Status, r.ExpiresAt, r.CreatedAt,
                r.IncludeContract, r.IncludePayments, r.Name, r.CompanyName, r.Registration,
                available = r.available && emails.ContainsKey(r.LawyerId)
            }) };
    }

    private void Audit(LegalRequest row, Guid user, string action) =>
        db.LegalAccesses.Add(new LegalAccess { RequestId = row.Id, ActorId = user, Action = action });

    public async Task InviteLawyerAsync(Guid leaseId, Guid user, LegalInvitation input, CancellationToken ct)
    {
        var lease = await LegalLeaseAsync(leaseId, user, ct, input.Historical);
        Check(input.Confirmed && LegalTopics.Contains(input.Topic) && input.Brief?.Trim().Length is >= 5 and <= 2000 &&
              input.ListingId != Guid.Empty, "Revê o pedido e confirma a partilha dos nomes.");
        const string unavailable = "Não é possível enviar o pedido a este profissional. Atualiza a lista ou escolhe outro advogado.";
        var lawyer = await DirectoryFor(lease).Where(p => p.Revision == input.ListingId)
            .Select(p => new { p.Id, p.Trades }).SingleOrDefaultAsync(ct);
        if (lawyer == null || !lawyer.Trades.Contains(input.Topic) || !(await EmailsAsync([lawyer.Id], ct)).ContainsKey(lawyer.Id))
            throw new RepairRuleException(unavailable);
        var now = DateTime.UtcNow;
        var existing = await db.LegalRequests.Where(r => r.LeaseId == leaseId && r.LawyerId == lawyer.Id &&
            r.ClosedAt == null).ToListAsync(ct);
        foreach (var old in existing)
        {
            Check(old.ExpiresAt <= now || old.Historical != input.Historical, unavailable);
            old.ClosedAt = now;
            old.Status = Closed;
            old.Revision = Guid.NewGuid();
        }
        var row = new LegalRequest { LeaseId = leaseId, RequesterId = user, LawyerId = lawyer.Id,
            Topic = input.Topic, Brief = input.Brief!.Trim(), ExpiresAt = now.AddDays(30), Historical = input.Historical };
        db.LegalRequests.Add(row);
        Audit(row, user, "invite");
        await db.SaveChangesAsync(ct);
        await mail.NotifyAsync([row.LawyerId], "Recebeste um pedido privado. Verifica primeiro se há conflito de interesses.",
            "/parceiros?apoio=" + row.Id, CommunicationEmailTemplateKeys.LegalRequest, "partnerLegal", row.Id);
    }

    private async Task<LegalRequest> CaseAsync(Guid id, Guid user, CancellationToken ct)
    {
        if (!LegalEnabled) throw new KeyNotFoundException();
        await EmailAsync(user, ct);
        var row = await db.LegalRequests.SingleOrDefaultAsync(r => r.Id == id &&
            (r.RequesterId == user || r.LawyerId == user) && r.ClosedAt == null && r.ExpiresAt > DateTime.UtcNow, ct)
            ?? throw new KeyNotFoundException();
        if (row.LawyerId == user && !await db.RepairPartners.AnyAsync(p => p.Id == user && p.IsLawyer &&
            p.Status == PartnerStatus.Approved, ct)) throw new UnauthorizedAccessException();
        return row;
    }

    // Reads can span several queries or object storage. Do not rely on the request
    // already tracked by EF if consent or participant eligibility changed meanwhile.
    private async Task ConfirmLegalAccessAsync(LegalRequest row, CancellationToken ct)
    {
        await EmailAsync(row.LawyerId, ct);
        var current = await LegalLeaseAsync(row.LeaseId, row.RequesterId, ct, row.Historical);
        if (Parties(current).Contains(row.LawyerId) ||
            !await (from r in db.LegalRequests.AsNoTracking()
                    join p in db.RepairPartners on r.LawyerId equals p.Id
                    where r.Id == row.Id && r.Revision == row.Revision && r.ClosedAt == null &&
                        r.ExpiresAt > DateTime.UtcNow && p.IsLawyer && p.Status == PartnerStatus.Approved
                    select r.Id).AnyAsync(ct))
            throw new KeyNotFoundException();
    }

    public async Task DecideLegalAsync(Guid id, Guid user, LegalDecision input, CancellationToken ct)
    {
        var row = await CaseAsync(id, user, ct);
        Check(row.Revision == input.Revision);
        var requester = row.RequesterId == user;
        if (input.Action == "close")
        {
            row.Status = Closed;
            row.ClosedAt = DateTime.UtcNow;
        }
        else
        {
            var lease = await LegalLeaseAsync(row.LeaseId, row.RequesterId, ct, row.Historical);
            Check(!Parties(lease).Contains(row.LawyerId));
            if (!requester && row.Status == ConflictCheck && input.Action == "clear") row.Status = AwaitingRelease;
            else if (requester && row.Status == AwaitingRelease && input.Action == "release")
            {
                Check(!input.Contract || Signed(lease), "O contrato assinado não está disponível.");
                Check(await db.RepairPartners.AnyAsync(p => p.Id == row.LawyerId && p.IsLawyer &&
                    p.Status == PartnerStatus.Approved, ct));
                await EmailAsync(row.LawyerId, ct);
                row.IncludeContract = input.Contract;
                row.IncludePayments = input.Payments;
                row.Status = LegalStatus.Shared;
            }
            else throw new UnauthorizedAccessException();
        }
        row.Revision = Guid.NewGuid();
        Audit(row, user, input.Action);
        await db.SaveChangesAsync(ct);
        var url = requester ? row.Status == Closed ? "/parceiros" : "/parceiros?apoio=" + id : "/apoio-juridico/" + row.LeaseId;
        await mail.NotifyAsync([requester ? row.LawyerId : row.RequesterId], "O teu pedido privado foi atualizado.",
            url, CommunicationEmailTemplateKeys.LegalUpdate, requester ? "partnerLegal" : "legal", requester ? id : row.LeaseId);
    }

    public async Task<object> LegalViewAsync(Guid id, Guid user, CancellationToken ct)
    {
        var row = await CaseAsync(id, user, ct);
        if (row.LawyerId != user) throw new UnauthorizedAccessException();
        var lease = await LegalLeaseAsync(row.LeaseId, row.RequesterId, ct, row.Historical);
        var ids = Parties(lease);
        Check(!ids.Contains(user));
        var names = await identity.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Name, client = u.Id == row.RequesterId,
                role = u.Id == lease.LandlordId ? "Senhorio" : u.Id == lease.TenantId ? "Inquilino" :
                    u.Id == lease.GuarantorUserId ? "Fiador" : u.Id == lease.CoTenantId ? "Co-inquilino" : "Signatário" })
            .ToListAsync(ct);
        var shared = row.Status == LegalStatus.Shared;
        var payments = shared && row.IncludePayments ? await db.Payments.AsNoTracking().Where(p =>
            p.LeaseId == lease.Id && (p.Type == PaymentType.MonthlyRent || p.Type == PaymentType.InitialPayment))
            .OrderByDescending(p => p.CreatedAt).Select(p => new { p.RentDueOn, p.RentAmount, p.AdvanceRentAmount, p.FirstAdvanceMonth, p.AdvanceMonths,
                p.RepairOffset, p.RefundedAmount, p.Status, p.PaidAt, p.CreatedAt })
            .ToListAsync(ct) : null;
        DateTime? endDate = lease.MutualThrough?.ToDateTime(TimeOnly.MinValue);
        if (shared && endDate == null && lease.Status == LeaseStatus.TerminatedEarly)
            endDate = await db.LeaseTerminationRequests.Where(r => r.LeaseId == lease.Id && r.Status == "Completed")
                .MaxAsync(r => (DateTime?)r.ProposedTerminationDate, ct);
        if (endDate == null && !lease.IsOpenEnded && lease.Status != LeaseStatus.TerminatedEarly)
            endDate = lease.EndDate;
        var email = shared ? await EmailAsync(row.RequesterId, ct) : null;
        await ConfirmLegalAccessAsync(row, ct);
        Audit(row, user, shared ? "openShared" : "openNames");
        await db.SaveChangesAsync(ct);
        return new { row.Id, row.Revision, row.Status, row.ExpiresAt, names,
            details = shared ? new { row.Topic, row.Brief, email,
                row.Historical, lease.StartDate, endDate,
                lease.MonthlyRent, lease.Status, lease.ContractType, payments, contract = row.IncludeContract && Signed(lease) } : null };
    }

    public async Task<byte[]> LegalContractAsync(Guid id, Guid user, ILeaseService leases, CancellationToken ct)
    {
        var row = await CaseAsync(id, user, ct);
        if (row.LawyerId != user || !row.IncludeContract || row.Status != LegalStatus.Shared) throw new UnauthorizedAccessException();
        var lease = await LegalLeaseAsync(row.LeaseId, row.RequesterId, ct, row.Historical);
        Check(Signed(lease) && !Parties(lease).Contains(user));
        var bytes = await leases.GenerateContractAsync(lease.Id, row.RequesterId);
        await ConfirmLegalAccessAsync(row, ct);
        Audit(row, user, "downloadContract");
        await db.SaveChangesAsync(ct);
        return bytes;
    }
}
