using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Catalog.Services;

public static class ApplicationReview
{
    // One definition for both the portfolio totals and the owner's filtered application list.
    public static IQueryable<Application> ForOwner(CatalogDbContext db, Guid actor) =>
        from a in db.Applications.AsNoTracking()
        join p in db.Properties on a.PropertyId equals p.Id
        where p.LandlordId == actor && a.DataPurgedAt == null &&
            (p.ListingCycleStartedAt == null || a.CreatedAt >= p.ListingCycleStartedAt) &&
            (a.Status == ApplicationStatus.Pending || a.Status == ApplicationStatus.InterestConfirmed ||
             a.Status == ApplicationStatus.GuarantorReview)
        select a;
}
