using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Services;

/// <summary>
/// Cross-module bridge: implements ICatalogAccessService so the Leasing module
/// can read and update Application/Property data in the Catalog module.
/// </summary>
public class CatalogAccessService : ICatalogAccessService
{
    private readonly CatalogDbContext _catalogDb;
    private readonly INotificationService? _notificationService;
    private readonly ILogger<CatalogAccessService>? _logger;

    public CatalogAccessService(
        CatalogDbContext catalogDb,
        INotificationService? notificationService = null,
        ILogger<CatalogAccessService>? logger = null)
    {
        _catalogDb = catalogDb;
        _notificationService = notificationService;
        _logger = logger;
    }

    public async Task<ApplicationContext?> GetApplicationContextAsync(Guid applicationId)
    {
        var result = await _catalogDb.Applications
            .Include(a => a.Property)
            .Where(a => a.Id == applicationId)
            .Select(a => new ApplicationContext
            {
                Id = a.Id,
                PropertyId = a.PropertyId,
                TenantId = a.TenantId,
                TenantNif = a.TenantNif,
                DurationMonths = a.DurationMonths,
                Status = (int)a.Status,
                ReservedTenantId = a.Property!.TenantId,
                SelectedLeaseId = a.LeaseId,
                LandlordId = a.Property!.LandlordId,
                AuthorityRevision = a.Property.AdditionalOwners > 0 ? a.Property.AuthorityRevision : null,
                AuthorityPending = a.Property.AdditionalOwners > 0 && (!a.Property.AuthorityComplete ||
                    !a.Property.AcceptedPeriodicities.Any(period => period.DurationMonths == a.DurationMonths)),
                OwnershipStatus = a.Property.OwnershipVerificationStatus,
                OwnershipReviewedAt = a.Property.OwnershipVerifiedByAdminId != null ? a.Property.OwnershipVerifiedAt : null,
                OwnershipReadAt = a.Property.OwnershipReadAt,
                OwnershipReadSource = a.Property.OwnershipReadSource,
                OwnershipReadConfidence = a.Property.OwnershipReadConfidence,
                RentDeclarationId = a.Property.IsBlocked || a.Property.ModerationStatus == "flagged" || a.Property.ModerationStatus == "rejected"
                    ? null : a.Property.RentDeclarationId,
                Price = a.Property.Price,
                Deposit = a.Property.Deposit,
                AdvanceRentMonths = a.Property.AdvanceRentMonths,
                LeaseRegime = a.Property.LeaseRegime,
                HasOfficialContract = a.Property.HasOfficialContract,
                AllowsRenewal = a.Property.AllowsRenewal,
                CondominiumFeesPaidBy = a.Property.CondominiumFeesPaidBy,
                WaterPaidBy = a.Property.WaterPaidBy,
                ElectricityPaidBy = a.Property.ElectricityPaidBy,
                GasPaidBy = a.Property.GasPaidBy,
                Street = a.Property.Street,
                DoorNumber = a.Property.DoorNumber,
                PostalCode = a.Property.PostalCode,
                Parish = a.Property.Parish,
                Municipality = a.Property.Municipality,
                District = a.Property.District,
                Typology = a.Property.Typology,
                MatrixArticle = a.Property.MatrixArticle,
                PropertyFraction = a.Property.PropertyFraction,
                UsageLicenseNumber = a.Property.UsageLicenseNumber,
                UsageLicenseDate = a.Property.UsageLicenseDate,
                UsageLicenseIssuer = a.Property.UsageLicenseIssuer,
                UsageLicensePre1951Exempt = a.Property.UsageLicensePre1951Exempt,
                NonPermanentReason = a.Property.NonPermanentReason,
                EnergyCertificateExpiryDate = a.Property.EnergyCertificateExpiryDate,
                EnergyCertificateNumber = a.Property.EnergyCertificateNumber,
                EnergyClass = a.Property.EnergyClass,
                PropertyTitle = a.Property.Title,
                CoTenantUserId = a.CoTenantUserId,
                GuarantorRecordId = a.GuarantorRequirementStatus == GuarantorRequirementStatus.Approved
                    ? a.GuarantorId : null,
                GuarantorGuestAddress = a.Guarantors
                    .Where(g => g.Id == a.GuarantorId && g.InviteStatus == GuarantorInviteStatus.Accepted)
                    .Select(g => g.GuestAddress == null ? null : g.GuestAddress + " " + g.GuestPostalCode)
                    .FirstOrDefault(),
                GuarantorUserId = a.GuarantorRequirementStatus != GuarantorRequirementStatus.Approved ? null : a.Guarantors
                    .Where(g => g.Id == a.GuarantorId && g.InviteStatus == TrustRent.Shared.Models.GuarantorInviteStatus.Accepted)
                    .Select(g => (Guid?)g.UserId)
                    .FirstOrDefault(),
                GuarantorGuestEmail = a.GuarantorRequirementStatus != GuarantorRequirementStatus.Approved ? null : a.Guarantors
                    .Where(g => g.Id == a.GuarantorId && g.InviteStatus == TrustRent.Shared.Models.GuarantorInviteStatus.Accepted)
                    .Select(g => g.GuestEmail)
                    .FirstOrDefault(),
                GuarantorGuestName = a.Guarantors
                    .Where(g => g.Id == a.GuarantorId && g.InviteStatus == TrustRent.Shared.Models.GuarantorInviteStatus.Accepted)
                    .Select(g => g.GuestName)
                    .FirstOrDefault(),
                GuarantorGuestAccessToken = a.GuarantorRequirementStatus != GuarantorRequirementStatus.Approved ? null : a.Guarantors
                    .Where(g => g.Id == a.GuarantorId && g.InviteStatus == TrustRent.Shared.Models.GuarantorInviteStatus.Accepted)
                    .Select(g => g.GuestAccessToken)
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync();
        if (result?.RentDeclarationId != null)
        {
            var record = await DeclarationEvidence.CurrentAsync(_catalogDb, result.PropertyId, result.RentDeclarationId);
            if (record == null || record.LandlordId != result.LandlordId || !DeclarationEvidence.IsIntact(record))
                result.RentDeclarationId = null;
        }
        return result;
    }

    public async Task<PropertyContext?> GetPropertyContextAsync(Guid propertyId)
    {
        return await _catalogDb.Properties
            .Where(p => p.Id == propertyId)
            .Select(p => new PropertyContext
            {
                Id = p.Id,
                LandlordId = p.LandlordId,
                Title = p.Title,
                Price = p.Price,
                Deposit = p.Deposit,
                AdvanceRentMonths = p.AdvanceRentMonths
            })
            .FirstOrDefaultAsync();
    }

    public async Task UpdateApplicationStatusAsync(Guid applicationId, int newStatus, Guid actorId, string action, string? message = null)
    {
        var application = await _catalogDb.Applications
            .Include(a => a.History)
            .FirstOrDefaultAsync(a => a.Id == applicationId);

        if (application == null) return;

        // A redelivery can repair a missed transition, but must never rewind a terminal application.
        if (application.Status == ApplicationStatus.Rejected) return;
        if (newStatus == (int)ApplicationStatus.AwaitingPayment &&
            application.Status != ApplicationStatus.ContractPendingSignature)
            return;
        application.Status = (ApplicationStatus)newStatus;
        application.UpdatedAt = DateTime.UtcNow;
        application.History.Add(new ApplicationHistory
        {
            ApplicationId = applicationId,
            ActorId = actorId,
            Action = action,
            Message = message
        });

        // A cancelled/rejected application that previously "rented" the property (its tenant was
        // assigned on approval, which also delisted it) must release it again. Without this, a
        // lease cancelled after acceptance would leave the property delisted forever (orphan
        // delisted property). Only release when this application's tenant is the one currently
        // assigned to the property, so we never free a property that belongs to another tenant.
        // Re-run the legal publication gate before re-listing so expired energy certificates or
        // missing documents never leak back into public listings.
        string? relistBlockedReason = null;
        Guid? relistBlockedLandlordId = null;
        Guid? relistBlockedPropertyId = null;
        string? relistBlockedPropertyTitle = null;

        if (newStatus == (int)ApplicationStatus.Rejected)
        {
            var property = await _catalogDb.Properties
                .FirstOrDefaultAsync(p => p.Id == application.PropertyId);

            if (property != null && property.TenantId == application.TenantId)
            {
                property.TenantId = null;
                property.UpdatedAt = DateTime.UtcNow;

                try
                {
                    if (property.AdditionalOwners > 0 && !property.AuthorityComplete)
                        throw new InvalidOperationException("Recolhe as autorizações em falta antes de republicar.");
                    PropertyPublicationValidator.ValidatePublication(property);
                    var declaration = await DeclarationEvidence.CurrentAsync(_catalogDb, property.Id, property.RentDeclarationId);
                    if (property.IsBlocked || property.ModerationStatus is "flagged" or "rejected"
                        || declaration == null || !DeclarationEvidence.IsIntact(declaration))
                        throw new InvalidOperationException("Revê o estado do anúncio e confirma a declaração do senhorio.");
                    property.IsPublic = true;
                }
                catch (InvalidOperationException ex)
                {
                    property.IsPublic = false;
                    relistBlockedReason = ex.Message;
                    relistBlockedLandlordId = property.LandlordId;
                    relistBlockedPropertyId = property.Id;
                    relistBlockedPropertyTitle = property.Title;

                    application.History.Add(new ApplicationHistory
                    {
                        ApplicationId = applicationId,
                        ActorId = actorId,
                        Action = "Republicação Bloqueada",
                        Message = ex.Message
                    });

                    _logger?.LogWarning(
                        "Property {PropertyId} kept private after application {ApplicationId} rejection: {Reason}",
                        property.Id, applicationId, ex.Message);
                }
            }
        }

        await _catalogDb.SaveChangesAsync();

        if (relistBlockedReason != null && relistBlockedLandlordId.HasValue && relistBlockedPropertyId.HasValue && _notificationService != null)
        {
            await _notificationService.SendNotificationAsync(
                relistBlockedLandlordId.Value,
                "property",
                $"O imóvel \"{relistBlockedPropertyTitle}\" permaneceu privado após o cancelamento: {relistBlockedReason}",
                relistBlockedPropertyId.Value);
        }
    }

    public async Task<bool> ReleaseAfterHandoverAsync(Guid applicationId, Guid leaseId, Guid propertyId, Guid landlordId, Guid tenantId)
    {
        var application = await _catalogDb.Applications.Include(a => a.Property).Include(a => a.History)
            .SingleOrDefaultAsync(a => a.Id == applicationId && a.TenantId == tenantId &&
                a.PropertyId == propertyId && a.Property != null && a.Property.LandlordId == landlordId &&
                a.Status == ApplicationStatus.LeaseActive && (a.LeaseId == null || a.LeaseId == leaseId));
        if (application?.Property == null) return false;

        // The catalog commit can succeed before the leasing acknowledgement. A replay must
        // never clear a later occupancy, even when the new tenant is the same person.
        var receipt = application.History.FirstOrDefault(h => h.Action == "PropertyReturned");
        if (receipt != null) return receipt.EventData == leaseId.ToString();
        var property = application.Property;
        if (property.TenantId != tenantId || await _catalogDb.Applications.AnyAsync(a =>
                a.Id != applicationId && a.PropertyId == propertyId &&
                (a.Status == ApplicationStatus.Accepted || a.Status == ApplicationStatus.LeaseStartDateProposed ||
                 a.Status == ApplicationStatus.LeaseStartDateConfirmed || a.Status == ApplicationStatus.GeneratingContract ||
                 a.Status == ApplicationStatus.ContractPendingSignature || a.Status == ApplicationStatus.AwaitingPayment ||
                 a.Status == ApplicationStatus.LeaseActive && a.CreatedAt >= application.CreatedAt)))
            return false;

        property.TenantId = null;
        property.IsPublic = false;
        property.ListingCycleStartedAt = DateTime.UtcNow;
        property.PublishedInCycleAt = null;
        property.RentDeclarationId = null;
        property.UpdatedAt = DateTime.UtcNow;
        application.History.Add(new ApplicationHistory
        {
            ApplicationId = applicationId, ActorId = landlordId, Action = "PropertyReturned",
            EventData = leaseId.ToString(), Message = "Entrega confirmada. O anúncio permanece privado até nova publicação."
        });
        await _catalogDb.SaveChangesAsync();
        return true;
    }

    public async Task SetPropertyTenantAsync(Guid propertyId, Guid tenantId)
    {
        var property = await _catalogDb.Properties.FindAsync(propertyId);
        if (property == null || property.TenantId.HasValue && property.TenantId != tenantId)
            throw new InvalidOperationException("O imóvel já não está disponível para este arrendamento.");
        if (property.TenantId == tenantId && !property.IsPublic) return;

        property.TenantId = tenantId;
        property.IsPublic = false;
        property.UpdatedAt = DateTime.UtcNow;

        await _catalogDb.SaveChangesAsync();
    }

    public async Task RejectOtherApplicationsAsync(Guid propertyId, Guid excludeApplicationId, INotificationService notificationService)
    {
        var otherApplications = await _catalogDb.Applications
            .Where(a => a.PropertyId == propertyId
                     && a.Id != excludeApplicationId
                     && a.LeaseId == null
                     && (a.Status == ApplicationStatus.Pending || a.Status == ApplicationStatus.VisitAccepted ||
                         a.Status == ApplicationStatus.VisitCounterProposed || a.Status == ApplicationStatus.InterestConfirmed ||
                         a.Status == ApplicationStatus.IncomeValidationRequested || a.Status == ApplicationStatus.GuarantorRequested ||
                         a.Status == ApplicationStatus.GuarantorReview || a.Status == ApplicationStatus.GuarantorRejected))
            .ToListAsync();

        foreach (var other in otherApplications)
        {
            other.Status = ApplicationStatus.Rejected;
            other.UpdatedAt = DateTime.UtcNow;
            _catalogDb.ApplicationHistories.Add(new ApplicationHistory
            {
                ApplicationId = other.Id,
                ActorId = Guid.Empty,
                Action = "Candidatura Rejeitada Automaticamente",
                Message = "O imóvel foi arrendado a outro candidato."
            });
            await notificationService.SendNotificationAsync(other.TenantId, "application",
                "A tua candidatura foi encerrada — o imóvel foi arrendado.", other.Id);
        }

        await _catalogDb.SaveChangesAsync();
    }
}
