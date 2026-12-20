using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Admin.Endpoints;

public static partial class AdminUsersPublicEndpoints
{
    // Project fields explicitly. Shared leases, guest invitations and private moderation history
    // are not permission to export the other person's identifiers, documents or statements.
    private static async Task<object> RentalEvidenceAsync(Guid id, CatalogDbContext catalog,
        LeasingDbContext db, CancellationToken ct)
    {
        var rentals = db.Leases.AsNoTracking().Where(l => l.LandlordId == id || l.TenantId == id || l.CoTenantId == id);
        var leaseIds = rentals.Select(l => l.Id);
        var events = await (from e in catalog.TrustExchangeEvents.AsNoTracking()
                               join a in catalog.Applications on e.ApplicationId equals a.Id
                               join p in catalog.Properties on a.PropertyId equals p.Id
                               join grant in catalog.TrustExchanges on new { e.ApplicationId, e.CoTenant }
                                   equals new { grant.ApplicationId, grant.CoTenant }
                               where e.ByOwner ? p.LandlordId == id : (e.CoTenant ? a.CoTenantUserId == id : a.TenantId == id)
                               orderby e.RecordedAt
                               select new { e.ApplicationId, e.ByOwner, e.Action, e.RecordedAt, e.CoTenant,
                                   grant.Participants, a.PropertyId, p.LandlordId, a.TenantId, a.CoTenantUserId }).ToListAsync(ct);
        var exchanges = events.Where(e => e.Participants == TrustExchange.Audience(e.ApplicationId, e.PropertyId,
                e.LandlordId, e.CoTenant ? e.CoTenantUserId.GetValueOrDefault() : e.TenantId, e.CoTenant))
            .Select(e => new { e.ApplicationId, e.ByOwner, e.Action, e.RecordedAt }).ToArray();
        var exits = await db.MutualExits.AsNoTracking().Where(x => leaseIds.Contains(x.LeaseId))
            .Select(x => new { x.LeaseId, x.Through, x.State, x.ProposedBy, x.CreatedAt, x.AgreedAt, x.PartiesJson })
            .ToListAsync(ct);
        var mutualExits = exits.Select(x =>
        {
            var me = System.Text.Json.JsonSerializer.Deserialize<ExitParty[]>(x.PartiesJson)?.FirstOrDefault(p => p.UserId == id);
            return new { x.LeaseId, x.Through, x.State, ProposedByMe = x.ProposedBy == id, x.CreatedAt, x.AgreedAt,
                AcceptedAt = me?.AcceptedAt, SignedAt = me?.SignedAt };
        }).ToArray();

        return new
        {
            exchanges,
            mutualExits,
            guarantees = await catalog.Guarantors.AsNoTracking().Where(g => g.UserId == id)
                .Select(g => new { g.ApplicationId, Status = g.InviteStatus.ToString(), g.CreatedAt, g.RespondedAt,
                    g.ExpiresAt, g.IdentityVerifiedAt, g.AddressVerifiedAt, g.IncomeValidatedAt }).ToListAsync(ct),
            issuedDocuments = await db.Deliveries.AsNoTracking().Where(d => d.IssuerId == id)
                .Select(d => new { d.Id, d.ApplicationId, Kind = d.Purpose.ToString(), d.SharedAt, d.SupersededAt }).ToListAsync(ct),
            receipts = await db.DocumentReceipts.AsNoTracking().Where(r => r.UserId == id)
                .Select(r => new { r.DeliveryId, r.NotifiedAt, r.OpenedAt, r.DownloadRequestedAt, r.ConfirmedAt, r.StatementVersion })
                .ToListAsync(ct),
            signatures = await db.LeaseSignatures.AsNoTracking().Where(s => s.UserId == id)
                .Select(s => new { s.LeaseId, Role = s.Role.ToString(), s.Signed, s.SignedAt, s.SigningIp, s.SigningUserAgent })
                .ToListAsync(ct),
            confirmations = await db.LeaseTermAcceptances.AsNoTracking().Where(s => s.UserId == id)
                .Select(s => new { s.LeaseId, Role = s.Role.ToString(), s.AcceptedAt, s.AcceptedDocumentHash, s.IpAddress, s.UserAgent })
                .ToListAsync(ct),
            service = await rentals.Where(l => l.LandlordId == id && l.RequiresServiceActivation)
                .Select(l => new { l.Id, l.ServiceTermsVersion, l.ServiceAcceptedAt, l.ServicePaidAt, l.ActivationCreditCents })
                .ToListAsync(ct),
            credits = await db.ActivationCredits.AsNoTracking().Where(c => c.LandlordId == id)
                .Select(c => new { c.LeaseId, c.Cents, State = c.State.ToString(), c.CreatedAt, c.ExpiresAt, c.RefundStartedAt })
                .ToListAsync(ct),
            deposits = await db.DepositSettlements.AsNoTracking().Where(d => leaseIds.Contains(d.LeaseId))
                .Select(d => new { d.LeaseId, d.Opening, d.Deductions, d.ProposedAt, d.SupersededAt, d.RetentionConfirmedAt,
                    AcceptedAt = d.TenantId == id ? d.TenantAcceptedAt : d.CoTenantId == id ? d.CoTenantAcceptedAt : null })
                .ToListAsync(ct),
            disputes = await db.LeaseDisputes.AsNoTracking().Where(d => leaseIds.Contains(d.LeaseId))
                .Select(d => new { d.LeaseId, d.Kind, d.OpenedAt, d.ResolvedAt, d.HoldFrom, d.DisputedAmount,
                    OpenedByMe = d.OpenedById == id, Reason = d.OpenedById == id ? d.IssueReason : null }).ToListAsync(ct),
            reviews = await db.Reviews.AsNoTracking().Where(r => r.ReviewerId == id ||
                    r.ReviewedUserId == id && (r.Status == ReviewStatus.Published || r.Reply != null))
                .Select(r => new { r.Id, r.LeaseId, Authored = r.ReviewerId == id,
                    Rating = r.ReviewerId == id || r.Status == ReviewStatus.Published ? (int?)r.Rating : null,
                    Comment = r.ReviewerId == id || r.Status == ReviewStatus.Published ? r.Comment : null,
                    Reply = r.ReviewedUserId == id ? r.Reply : null, r.CreatedAt, r.PublishedAt }).ToListAsync(ct),
            reviewActions = await db.Set<ReviewAction>().AsNoTracking().Where(a => a.ActorId == id)
                .Select(a => new { a.ReviewId, a.Kind, a.OnReply, a.Text, a.At }).ToListAsync(ct)
        };
    }
}
