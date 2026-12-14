using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Repositories;
using TrustRent.Modules.Catalog.Seeds;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Identity.Seeds;

namespace TrustRent.Tests.Catalog;

public class CatalogDemoUpgradeTests
{
    private static Property Fixture()
    {
        var id = Guid.NewGuid();
        var created = DateTime.UtcNow.Date.AddDays(-20);
        return new Property
        {
            Id = id, LandlordId = Guid.NewGuid(), IsPublic = true, IsUnderMaintenance = false,
            CreatedAt = created, UpdatedAt = created.AddDays(1),
            Description = "Excelente apartamento com termos contratuais completos e pronto para candidatura.",
            MatrixArticle = $"M-{id.ToString()[..6].ToUpperInvariant()}",
            EnergyCertificateNumber = $"CERT-{id.ToString()[..8].ToUpperInvariant()}",
            PermanentCertNumber = $"PC-{id.ToString()[..8].ToUpperInvariant()}",
            EnergyClass = "A", EnergyCertificateExpiryDate = created.AddYears(7),
            UsageLicenseNumber = "LU-123", UsageLicenseDate = "2010-01-01", UsageLicenseIssuer = "Lisboa"
        };
    }

    [Fact]
    public async Task Upgrade_RestoresOnlyUnchangedEligibleDemoRows_Once()
    {
        await using var db = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var demo = Fixture();
        var edited = Fixture();
        edited.UpdatedAt = DateTime.UtcNow;
        var regular = Fixture();
        regular.MatrixArticle = "U-111";
        var hidden = Fixture();
        hidden.IsPublic = false;
        var expired = Fixture();
        expired.EnergyCertificateExpiryDate = DateTime.UtcNow.AddDays(-1);
        var blocked = Fixture();
        blocked.IsBlocked = true;
        var withdrawn = Fixture();
        var previous = DeclarationEvidence.Capture(withdrawn, null);
        db.RentDeclarations.Add(previous);
        db.Properties.AddRange(demo, edited, regular, hidden, expired, blocked, withdrawn);
        await db.SaveChangesAsync();
        Assert.Equal(0, await CatalogSeeder.UpgradeDemoListingsAsync(db));

        var core = Fixture();
        core.Id = CatalogSeeder.Property1Id;
        core.LandlordId = IdentitySeeder.LandlordId;
        core.MatrixArticle = "U-1234";
        core.EnergyCertificateNumber = "CERT-987654";
        core.PermanentCertNumber = "1234-5678-9012";
        db.Properties.Add(core);
        await db.SaveChangesAsync();
        var repository = new PropertyRepository(db);
        Assert.Empty((await repository.SearchAsync(new PropertySearchQuery())).Items);

        Assert.Equal(2, await CatalogSeeder.UpgradeDemoListingsAsync(db));
        db.ChangeTracker.Clear();
        Assert.Equal(0, await CatalogSeeder.UpgradeDemoListingsAsync(db));
        var visible = (await repository.SearchAsync(new PropertySearchQuery())).Items;
        Assert.Equal(new[] { core.Id, demo.Id }.Order(), visible.Select(p => p.Id).Order());
        var evidence = await db.RentDeclarations.Where(d => d.Id != previous.Id).ToListAsync();
        Assert.Equal(2, evidence.Count);
        Assert.All(evidence, record =>
        {
            Assert.True(DeclarationEvidence.IsIntact(record));
            Assert.Equal(DeclarationEvidence.DemoVersion, record.Version);
            Assert.DoesNotContain("Statement", record.Snapshot);
            Assert.Null(record.IpAddress);
        });
    }
}
