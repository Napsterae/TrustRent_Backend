using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Models;

namespace TrustRent.Modules.Catalog.Contracts.Interfaces;

public interface IPropertyService
{
    Task<PropertyCreationResult> CreatePropertyAsync(Guid landlordId, CreatePropertyDto dto, IEnumerable<FileDto> images, IList<string> imageCategories, int mainImageIndex, IEnumerable<FileDto> documents, IList<Guid>? amenityIds = null, IList<int>? acceptedPeriodicities = null);
    Task<IEnumerable<PropertySummaryDto>> GetPropertiesByLandlordAsync(Guid landlordId);
    Task<Property?> GetPropertyByIdAsync(Guid propertyId);
    Task<PropertyTenantManagementDto> GetTenantManagementAsync(Guid propertyId, Guid landlordId);
    Task<string?> UpdatePropertyAsync(Guid propertyId, Guid landlordId, CreatePropertyDto dto, IEnumerable<FileDto> newImages, IList<string> imageCategories, IList<Guid> retainedImageIds, int mainImageIndex, Guid? mainRetainedImageId, IList<Guid>? amenityIds = null, IList<int>? acceptedPeriodicities = null);
    Task<PagedResult<PropertySearchDto>> SearchPropertiesAsync(PropertySearchQuery query, Guid? currentUserId = null);
    Task<IEnumerable<PropertySummaryDto>> GetPropertiesByTenantAsync(Guid tenantId);
    Task<IEnumerable<Amenity>> GetAllAmenitiesAsync();
}