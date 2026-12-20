using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Services;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Services;

public sealed record ProfileReviews(int Count, decimal? Average);
public sealed record RentRecord(int VerifiedMonths, int WithinGrace, int AfterGrace, int UnknownTiming, int GraceDays);

public sealed record PrivateEvidence(DateOnly? IdentityThrough, DateOnly? TaxThrough, DateTime? AddressCheckedAt,
    DateTime? PhoneCheckedAt, ScoreBreakdown? Score);
public sealed record TrustSummary(string Role, int MemberSince, bool? Identity, bool? Phone, bool? Address,
    bool? TaxClearance, int Relationships, int Completed, int ManagedDays, RentRecord? Rent, ProfileReviews? Reviews);

public sealed record PropertyChecks(bool Ownership, bool TaxRecordSupplied, bool RegistrySupplied,
    string Licence, string Energy, DateOnly? EnergyExpiry)
{
    public static PropertyChecks From(Property property, DateTime today) => new(
        property.OwnershipVerificationStatus == OwnershipVerificationStatus.Verified && property.OwnershipVerifiedAt.HasValue,
        !string.IsNullOrWhiteSpace(property.MatrixArticle), !string.IsNullOrWhiteSpace(property.PermanentCertNumber),
        property.UsageLicensePre1951Exempt ? "declaredExemption" :
            string.IsNullOrWhiteSpace(property.UsageLicenseNumber) ? "unknown" : "supplied",
        property.EnergyCertificateExpiryDate is not DateTime expiry || string.IsNullOrWhiteSpace(property.EnergyClass) ||
            string.IsNullOrWhiteSpace(property.EnergyCertificateNumber) ? "unknown" :
            expiry.Date < today.Date ? "expired" : "supplied",
        property.EnergyCertificateExpiryDate is DateTime date ? DateOnly.FromDateTime(date) : null);
}

// Aggregate only. Never return counterparty, property, payment or review identifiers.
public sealed class TrustProfileService(IdentityDbContext identity, LeasingDbContext db, IConfiguration configuration)
{
    internal Task<bool> SharingRestrictedAsync(Guid owner, Guid applicant) =>
        identity.Users.AsNoTracking().AnyAsync(u => (u.Id == owner || u.Id == applicant) &&
            (u.IsSuspended || u.AnonymizedAt != null));

    // Never pass these account-only details to an exchange or its consent digest.
    public async Task<PrivateEvidence?> EvidenceAsync(Guid subject, TrustPolicy policy, DateTime now)
    {
        if (!policy.PrivateProfiles || subject == Guid.Empty) return null;
        var person = await identity.Users.AsNoTracking().Where(u => u.Id == subject && !u.IsSuspended && u.AnonymizedAt == null)
            .Select(u => new User
            {
                IsIdentityVerified = u.IsIdentityVerified, IdentityExpiryDate = u.IdentityExpiryDate,
                IsNoDebtVerified = u.IsNoDebtVerified, NoDebtExpiryDate = u.NoDebtExpiryDate,
                IsAddressVerified = u.IsAddressVerified, AddressVerifiedAt = u.AddressVerifiedAt,
                IsPhoneNumberVerified = u.IsPhoneNumberVerified, PhoneNumberVerifiedAt = u.PhoneNumberVerifiedAt
            }).SingleOrDefaultAsync();
        if (person == null) return null;
        ScoreBreakdown? score = null;
        if (policy.ShowReviews && policy.ShowTaxClearance && policy.ShowAddress && policy.ShowIdentity)
        {
            var ratings = await TrustScoreService.RatingsAsync(db, [subject]);
            score = TrustScorePolicy.Explain(person, DateOnly.FromDateTime(now), ratings[subject]);
        }
        return new(
            policy.ShowIdentity && person.IsIdentityVerified && person.IdentityExpiryDate is DateTime identityThrough
                ? DateOnly.FromDateTime(identityThrough) : null,
            policy.ShowTaxClearance && person.IsNoDebtVerified && person.NoDebtExpiryDate is DateTime taxThrough
                ? DateOnly.FromDateTime(taxThrough) : null,
            policy.ShowAddress && person.IsAddressVerified ? person.AddressVerifiedAt : null,
            policy.ShowPhone && person.IsPhoneNumberVerified ? person.PhoneNumberVerifiedAt : null,
            score);
    }

    public async Task<TrustSummary?> BuildAsync(Guid subject, bool landlord, TrustPolicy policy, DateTime now, DateTime? verificationTime = null)
    {
        if (!policy.PrivateProfiles || subject == Guid.Empty) return null;
        var person = await identity.Users.AsNoTracking().Where(u => u.Id == subject && !u.IsSuspended && u.AnonymizedAt == null)
            .Select(u => new { u.CreatedAt, u.IsPhoneNumberVerified, u.IsAddressVerified, u.IsIdentityVerified,
                u.IdentityExpiryDate, u.IsNoDebtVerified, u.NoDebtExpiryDate }).SingleOrDefaultAsync();
        if (person == null) return null;

        var graceDays = configuration.GetValue("Lease:RentGraceDays", 8);
        var leases = await db.Leases.AsNoTracking().Include(l => l.Disputes)
            .Where(l => (landlord ? l.LandlordId == subject : l.TenantId == subject || l.CoTenantId == subject)
                && l.StartDate <= now && (l.ContractType == "Official" || l.ContractType == "Informal")
                && (l.Status == LeaseStatus.Active || l.Status == LeaseStatus.Expired ||
                    l.Status == LeaseStatus.TerminatedEarly || l.Status == LeaseStatus.ManagementEnded)
                && db.LeaseHistories.Any(h => h.LeaseId == l.Id && h.Action == "LeaseActivatedAfterPayment" && h.CreatedAt <= now))
            .ToListAsync();
        var ids = leases.Select(l => l.Id).ToArray();
        var payments = (await db.Payments.AsNoTracking().Where(p => ids.Contains(p.LeaseId) &&
            (p.Type == PaymentType.InitialPayment || (!landlord && p.Type == PaymentType.MonthlyRent && p.TenantId == subject)))
            .ToListAsync()).ToLookup(p => p.LeaseId);
        var increases = (await db.RentIncreaseRequests.AsNoTracking().Where(r => ids.Contains(r.LeaseId) && r.Applied)
            .OrderBy(r => r.EffectiveDate).ToListAsync()).ToLookup(r => r.LeaseId);
        var endings = (await db.LeaseTerminationRequests.AsNoTracking().Where(t => ids.Contains(t.LeaseId)
            && t.Status == "Completed" && t.DisputedAt == null && t.ProcessedAt <= now)
            .Select(t => new { t.LeaseId, t.ProposedTerminationDate }).ToListAsync()).ToLookup(t => t.LeaseId);
        var included = new List<Guid>();
        var spans = new List<(DateTime Start, DateTime End)>();
        var timing = new List<RentPunctuality>();
        var completed = 0;
        foreach (var lease in leases)
        {
            var end = lease.EndDate.Date;
            if (lease.Status == LeaseStatus.TerminatedEarly)
            {
                if (endings[lease.Id].Count() != 1) continue;
                end = endings[lease.Id].Single().ProposedTerminationDate.Date;
                if (end > now.Date || end > lease.EndDate.Date) continue;
            }
            if (lease.Status == LeaseStatus.ManagementEnded && lease.ManagementEndedAt == null) continue;
            var until = new[] { now, end, lease.ManagementEndedAt ?? end }.Min();
            if (until < lease.StartDate) continue;
            var rows = payments[lease.Id].ToList();
            var initial = rows.Where(p => p.Type == PaymentType.InitialPayment && p.Status != PaymentStatus.Failed).ToList();
            decimal RentAt(DateTime due) => increases[lease.Id].FirstOrDefault(i =>
                i.EffectiveDate.Date > due.Date)?.CurrentRent ?? lease.MonthlyRent;
            if (initial.Count != 1 || !InitialConfirmed(initial[0], lease, RentAt(lease.StartDate), until)) continue;
            included.Add(lease.Id);
            spans.Add((lease.StartDate.Date, until.Date));
            if (lease.ManagementEndedAt == null && end <= now.Date && lease.Status is LeaseStatus.Expired or LeaseStatus.TerminatedEarly)
                completed++;
            if (landlord || !policy.ShowPunctuality) continue;

            foreach (var period in rows.Where(p => p.Type == PaymentType.MonthlyRent)
                         .GroupBy(RentSchedule.BillingPeriod))
            {
                if (period.Key is not DateTime month || !RentSchedule.IsBillable(lease, month)) continue;
                var due = RentSchedule.DueDate(lease, month);
                if (due >= end || due > until || RentDisputePolicy.Held(lease, due)) continue;
                var share = RentEvidence.Evaluate(lease, due, RentAt(due), period, until, due.AddDays(graceDays))
                    .SingleOrDefault(x => x.TenantId == subject);
                if (share?.State == RentShareState.Verified && share.ReceiptAt <= until &&
                    period.Any(p => p.Status == PaymentStatus.Succeeded && HasTransfer(p)))
                    timing.Add(share.Timing);
            }
        }

        ProfileReviews? reviews = null;
        if (policy.ShowReviews)
        {
            var ratings = await db.Reviews.AsNoTracking().Where(r => r.ReviewedUserId == subject &&
                r.ReviewerId != subject && r.LeaseId.HasValue && included.Contains(r.LeaseId.Value) &&
                r.Type == ReviewType.LeaseReview && r.Status == ReviewStatus.Published &&
                r.PublishedAt <= now && r.Rating >= 1 && r.Rating <= 5)
                .OrderByDescending(r => r.PublishedAt).ThenBy(r => r.Id)
                .Select(r => new { r.PairId, r.Id, r.Rating }).ToListAsync();
            var unique = ratings.DistinctBy(r => r.PairId == Guid.Empty ? r.Id : r.PairId).ToList();
            reviews = new(unique.Count, unique.Count == 0 ? null : Math.Round(unique.Average(x => (decimal)x.Rating), 1));
        }
        var days = 0;
        var previousEnd = DateTime.MinValue;
        foreach (var (start, end) in spans.OrderBy(s => s.Start))
        {
            if (end <= previousEnd) continue;
            days += (end - (start > previousEnd ? start : previousEnd)).Days;
            previousEnd = end;
        }
        var rents = landlord || !policy.ShowPunctuality || timing.Count < policy.MinimumRentMonths ? null :
            new RentRecord(timing.Count, timing.Count(x => x == RentPunctuality.WithinGrace),
                timing.Count(x => x == RentPunctuality.AfterGrace), timing.Count(x => x == RentPunctuality.Unknown), graceDays);
        var validity = (verificationTime ?? now).Date;
        return new(landlord ? "landlord" : "tenant", person.CreatedAt.Year,
            policy.ShowIdentity ? person.IsIdentityVerified && person.IdentityExpiryDate >= validity : null,
            policy.ShowPhone ? person.IsPhoneNumberVerified : null,
            policy.ShowAddress ? person.IsAddressVerified : null,
            landlord || !policy.ShowTaxClearance ? null : person.IsNoDebtVerified && person.NoDebtExpiryDate >= validity,
            included.Count, completed, days, rents, reviews);
    }

    private static bool HasTransfer(Payment p) => !string.IsNullOrWhiteSpace(p.StripeTransferId)
        && p.StripePaymentIntentId.StartsWith("pi_", StringComparison.Ordinal)
        && !p.StripePaymentIntentId.StartsWith("pi_seed_", StringComparison.Ordinal);

    private static bool InitialConfirmed(Payment p, Lease lease, decimal rent, DateTime until) =>
        p.TenantId == lease.TenantId && p.LandlordId == lease.LandlordId && HasTransfer(p) &&
        p.Currency == "eur" && p.AmountReceived == p.Amount && rent > 0 && p.RentAmount == rent &&
        p.AdvanceRentAmount == rent * lease.AdvanceRentMonths && p.DepositAmount == (lease.Deposit ?? 0) &&
        p.Amount == p.RentAmount + p.DepositAmount + p.AdvanceRentAmount && RentTiming.ReceiptAt(p) <= until &&
        p.RentDueOn == DateOnly.FromDateTime(lease.StartDate) && !p.RequiresReconciliation &&
        p.DisputedAmount == 0 && p.DisputeDebits == 0 && p.DisputeStatus is null or "won" or "warning_closed" &&
        ((p.Status == PaymentStatus.Succeeded && p.RefundedAmount == 0 && p.TransferReversed == 0) ||
         (p.Status == PaymentStatus.PartiallyRefunded && p.RefundedAmount > 0 && p.RefundedAmount <= p.DepositAmount &&
          p.TransferReversed == p.RefundedAmount));
}
