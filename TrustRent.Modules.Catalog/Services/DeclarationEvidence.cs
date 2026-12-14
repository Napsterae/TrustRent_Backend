using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Shared.Contracts.DTOs;

namespace TrustRent.Modules.Catalog.Services;

public static class DeclarationEvidence
{
    private static object Terms(Property p) => new
    {
        PropertyId = p.Id, p.LandlordId, p.Price, p.HasOfficialContract, p.Deposit, p.AdvanceRentMonths,
        p.AllowsRenewal, p.LeaseRegime, p.NonPermanentReason, p.Typology, p.District, p.Municipality, p.Parish,
        p.Street, p.DoorNumber, p.PostalCode, p.Floor, p.MatrixArticle, p.PropertyFraction
    };

    public static string PropertyKey(Property p) => RentalDeclaration.Hash(JsonSerializer.Serialize(Terms(p)));

    public static bool IsIntact(PropertyRentDeclaration record)
        => RentalDeclaration.Hash(record.Snapshot) == record.ContentHash;

    public static async Task<PropertyRentDeclaration?> CurrentAsync(CatalogDbContext db, Guid propertyId, Guid? id)
    {
        if (id == null) return null;
        return await db.RentDeclarations.AsNoTracking().SingleOrDefaultAsync(d =>
            d.PropertyId == propertyId && d.Id == id);
    }

    public const string DemoVersion = "demo-fixture-v1";

    // A test fixture has no human signatory or acceptance of legal terms.
    internal static PropertyRentDeclaration ForDemo(Property p)
    {
        var id = Guid.NewGuid();
        var submittedAt = DateTime.UtcNow;
        var snapshot = JsonSerializer.Serialize(new
        {
            DeclarationId = id, submittedAt, version = DemoVersion, Property = Terms(p), Source = "CatalogSeeder"
        });
        return new PropertyRentDeclaration
        {
            Id = id, PropertyId = p.Id, LandlordId = p.LandlordId, SubmittedAt = submittedAt,
            Version = DemoVersion, Snapshot = snapshot, ContentHash = RentalDeclaration.Hash(snapshot)
        };
    }

    public static PropertyRentDeclaration Capture(Property p, string? ip)
    {
        var id = Guid.NewGuid();
        var submittedAt = DateTime.UtcNow;
        var version = RentalDeclaration.Version;
        var snapshot = JsonSerializer.Serialize(new
        {
            DeclarationId = id, submittedAt, version, ip, Property = Terms(p),
            RentalDeclaration.Statement, RentalDeclaration.PlatformTerms,
            Clause = p.HasOfficialContract ? RentalDeclaration.Clause : null
        });
        return new PropertyRentDeclaration
        {
            Id = id, PropertyId = p.Id, LandlordId = p.LandlordId, SubmittedAt = submittedAt, IpAddress = ip,
            Version = version, Snapshot = snapshot, ContentHash = RentalDeclaration.Hash(snapshot)
        };
    }
}
