using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class LeaseDecisionPolicy
{
    public static DateTime Today => NoticeDeliveryRules.LocalDate(DateTime.UtcNow).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    public static (int Landlord, int Tenant) NoticeDays(Lease lease)
    {
        var months = lease.RenewalDate.HasValue ? LeaseValidator.RenewalMonths(lease) : lease.DurationMonths;
        if (months >= 6)
            return (DailyMaintenanceJob.GetLandlordNoticeDays(months), DailyMaintenanceJob.GetTenantNoticeDays(months));
        var days = (int)Math.Ceiling((lease.EndDate.Date - (lease.RenewalDate ?? lease.StartDate).Date).Days / 3m);
        return (days, days);
    }

    public static string OppositionText(Lease lease) =>
        $"Comunico a minha oposição à renovação do arrendamento com termo em {lease.EndDate:dd/MM/yyyy}.";

    public static string ExitText(Lease lease, DateTime end) =>
        $"Comunico a denúncia do arrendamento com efeitos no final do dia {end:dd/MM/yyyy} (artigo {(lease.IsOpenEnded ? "1100.º" : "1098.º")} do Código Civil).";

    private static bool Supported(Lease lease, NoticeDelivery d, string expected)
    {
        var log = d.Communication;
        return !lease.CoTenantId.HasValue && NoticeDeliveryRules.IsEligible(lease, log)
            && d.ActorId == log.SenderId && d.RecipientId == log.RecipientId
            && d.Method == "RegisteredPost" && d.Declaration == NoticeDeliveryRules.Statement
            && d.RecipientDeclaration == NoticeDeliveryRules.SingleRecipient
            && !string.IsNullOrWhiteSpace(d.Reference) && d.RecordedAt >= log.SentAt
            && d.ServedOn >= NoticeDeliveryRules.LocalDate(log.SentAt)
            && d.ServedOn <= NoticeDeliveryRules.LocalDate(d.RecordedAt)
            && d.ContentHash == NoticeDeliveryRules.Hash(d.DeliveredContent)
            && log.Content == expected && d.DeliveredContent.Contains(expected, StringComparison.Ordinal);
    }

    public static async Task<NoticeDelivery?> OppositionAsync(LeasingDbContext db, Guid renewalId, Guid sender) =>
        await db.NoticeDeliveries.AsNoTracking().Include(d => d.Communication)
            .Where(d => d.Communication.RenewalNotificationId == renewalId &&
                d.Communication.CommunicationType == "NonRenewalResponse" && d.Communication.SenderId == sender &&
                !db.LeaseDisputes.Any(c => c.DecisionId == renewalId && c.Resolution == "Continue" &&
                    c.OpenedById == d.RecipientId))
            .OrderByDescending(d => d.Revision).FirstOrDefaultAsync();

    public static bool Timely(Lease lease, LeaseRenewalNotification renewal, NoticeDelivery delivery, bool landlord)
    {
        if (lease.IsOpenEnded || !lease.AllowsRenewal || renewal.DisputedAt.HasValue ||
            renewal.LeaseId != lease.Id || renewal.TermEnd?.Date != lease.EndDate.Date ||
            delivery.Communication.RenewalNotificationId != renewal.Id ||
            delivery.ActorId != (landlord ? lease.LandlordId : lease.TenantId) ||
            (landlord ? renewal.LandlordResponse : renewal.TenantResponse) != "Cancel" ||
            (landlord && LeaseValidator.IsFirstRenewalProtected(lease)) ||
            NoticeDeliveryRules.LocalDate(delivery.RecordedAt) >= DateOnly.FromDateTime(lease.EndDate) ||
            !Supported(lease, delivery, OppositionText(lease))) return false;

        var days = NoticeDays(lease);
        var deadline = lease.EndDate.Date.AddDays(-(landlord ? days.Landlord : days.Tenant));
        var served = delivery.ServedOn.ToDateTime(TimeOnly.MinValue);
        return served <= deadline && served <= LeaseValidator.ResponseDeadline(renewal, landlord)
            && served >= (lease.RenewalDate ?? lease.StartDate).Date;
    }

    public static async Task<bool> LandlordOpposedAsync(LeasingDbContext db, Lease lease, DateTime asOf)
    {
        if (lease.IsOpenEnded || !lease.AllowsRenewal) return false;
        var renewal = await db.LeaseRenewalNotifications.AsNoTracking().FirstOrDefaultAsync(n =>
            n.LeaseId == lease.Id && !n.Processed && n.TermEnd == lease.EndDate && n.LandlordResponse == "Cancel");
        if (renewal == null) return false;
        var delivery = await OppositionAsync(db, renewal.Id, lease.LandlordId);
        return delivery != null && delivery.ServedOn <= DateOnly.FromDateTime(asOf)
            && Timely(lease, renewal, delivery, true);
    }

    public static async Task<bool> EligibleExitAsync(LeasingDbContext db, Lease lease, LeaseTerminationRequest request) =>
        !request.DisputedAt.HasValue && await SupportedExitAsync(db, lease, request);

    public static async Task<bool> SupportedExitAsync(LeasingDbContext db, Lease lease, LeaseTerminationRequest request,
        NoticeDelivery? incoming = null)
    {
        if (request.TerminationType != "EarlyTermination" ||
            request.RequestedById != lease.TenantId || request.LeaseId != lease.Id ||
            request.ProposedTerminationDate.Date != LeaseValidator.MonthEnd(request.ProposedTerminationDate) ||
            (!lease.IsOpenEnded && request.ProposedTerminationDate.Date >= lease.EndDate.Date)) return false;
        var delivery = incoming ?? await db.NoticeDeliveries.AsNoTracking().Include(d => d.Communication)
            .Where(d => d.Communication.TerminationRequestId == request.Id &&
                        d.Communication.CommunicationType == "EarlyTerminationNotice")
            .OrderByDescending(d => d.Revision).FirstOrDefaultAsync();
        if (delivery == null || delivery.Communication.TerminationRequestId != request.Id ||
            delivery.Communication.CommunicationType != "EarlyTerminationNotice" ||
            !Supported(lease, delivery, ExitText(lease, request.ProposedTerminationDate))
            || NoticeDeliveryRules.LocalDate(delivery.RecordedAt) > DateOnly.FromDateTime(request.ProposedTerminationDate)
            || delivery.Communication.SentAt < request.RequestedAt) return false;
        var served = delivery.ServedOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var opposed = await LandlordOpposedAsync(db, lease, served);
        var eligible = LeaseValidator.GetTenantDenunciaEarliestEligibilityDate(lease, opposed, served);
        var days = LeaseValidator.GetTenantDenunciaNoticeDays(lease, served, opposed);
        return served >= eligible && served.AddDays(days) <= request.ProposedTerminationDate.Date;
    }
}
