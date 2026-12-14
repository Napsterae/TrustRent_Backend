using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Communications.Contracts.Database;
using TrustRent.Modules.Communications.Models;
using TrustRent.Modules.Communications.Seeds;
using TrustRent.Shared.Communications;
using TrustRent.Shared.Contracts.DTOs;

namespace TrustRent.Tests.Communications;

public class LegalDocumentRolloutTests : IDisposable
{
    private readonly CommunicationsDbContext _db = new(new DbContextOptionsBuilder<CommunicationsDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly AdminDbContext _admin = new(new DbContextOptionsBuilder<AdminDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private CommunicationContentService Content => new(_db, _admin, new ConfigurationBuilder().Build());
    private const string Terms = LegalDocumentTypes.TermsOfUse;

    [Fact]
    public async Task FreshSite_ReturnsSameTermsWithOrWithoutDemoSeeding()
    {
        var fallback = await Content.GetLegalDocumentAsync(Terms);
        Assert.NotNull(fallback);
        Assert.Equal("1.1.0", fallback.Version);
        Assert.True(fallback.IsCurrent);
        Assert.Contains(RentalDeclaration.PlatformTerms, fallback.BodyHtml);
        Assert.Null(await Content.GetLegalDocumentAsync(Terms, "9.9.9"));

        await CommunicationsSeeder.SeedAsync(_db);
        await CommunicationsSeeder.SeedAsync(_db);
        _db.ChangeTracker.Clear();
        var seeded = await Content.GetLegalDocumentAsync(Terms);
        Assert.NotNull(seeded);
        Assert.Equal(fallback.Version, seeded.Version);
        Assert.Equal(fallback.BodyHtml, seeded.BodyHtml);
        Assert.Single(await _db.LegalDocumentVersions.Where(v => v.DocumentType == Terms).ToListAsync());
    }

    [Fact]
    public async Task Upgrade_PreservesCurrentAndArchivedTermsAndCustomEmailWithoutPublishingNewDefault()
    {
        _db.LegalDocumentVersions.AddRange(
            new LegalDocumentVersion { DocumentType = Terms, Version = "0.9.0", BodyHtml = "Arquivo" },
            new LegalDocumentVersion { DocumentType = Terms, Version = "1.0.0", BodyHtml = "Em vigor", IsCurrent = true });
        var key = CommunicationCatalog.EmailTemplates.First().Key;
        _db.EmailTemplates.Add(new EmailTemplate
        {
            Key = key, Version = "4.0.0", IsActive = true, IsSystemDefault = false, Subject = "Personalizado"
        });
        await _db.SaveChangesAsync();
        Assert.Null(await Content.GetLegalDocumentAsync(Terms, "1.1.0"));

        await CommunicationsSeeder.SeedAsync(_db);
        _db.ChangeTracker.Clear();
        Assert.Null(await Content.GetLegalDocumentAsync(Terms, "1.1.0"));
        Assert.Equal("Em vigor", (await Content.GetLegalDocumentAsync(Terms))?.BodyHtml);
        var archived = await Content.GetLegalDocumentAsync(Terms, "0.9.0");
        Assert.NotNull(archived);
        Assert.False(archived.IsCurrent);
        Assert.Equal("Arquivo", archived.BodyHtml);
        Assert.Equal(2, await _db.LegalDocumentVersions.CountAsync(v => v.DocumentType == Terms));
        var active = await _db.EmailTemplates.SingleAsync(t => t.Key == key && t.IsActive);
        Assert.Equal("Personalizado", active.Subject);
    }

    public void Dispose()
    {
        _db.Dispose();
        _admin.Dispose();
    }
}
