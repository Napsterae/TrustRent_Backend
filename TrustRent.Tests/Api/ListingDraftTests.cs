using System.Text;
using Amazon.S3.Model;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Moq;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Leasing.Storage;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Tests.Api;

public class ListingDraftTests
{
    private readonly Guid owner = Guid.NewGuid();
    private readonly EphemeralDataProtectionProvider provider = new();
    private readonly Mock<INotificationService> notifications = new();
    private readonly DbContextOptions<CatalogDbContext> options = new DbContextOptionsBuilder<CatalogDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static FormCollection Form(string fields = """{"title":"Secret title"}""", string assets = "[]", params byte[][] bytes)
    {
        var uploads = new FormFileCollection();
        for (var i = 0; i < bytes.Length; i++)
            uploads.Add(new FormFile(new MemoryStream(bytes[i]), 0, bytes[i].Length, "file" + i, "file"));
        return new FormCollection(new Dictionary<string, StringValues> { ["fields"] = fields, ["assets"] = assets }, uploads);
    }

    private ListingDrafts Service(CatalogDbContext db, ListingDraftFiles? files = null) =>
        new(db, provider, files ?? new(options, new(new ConfigurationBuilder().Build())), notifications.Object,
            NullLogger<ListingDrafts>.Instance);

    [Fact]
    public async Task PrivateAndVersionedWithNoResetOnReadOrIdenticalSave()
    {
        using var db = new CatalogDbContext(options);
        var service = Service(db);
        var now = DateTime.UtcNow;
        await service.SaveAsync(owner, null, null, Form(), new(), now, default);
        var saved = Assert.Single(db.ListingDrafts);
        Assert.Empty(db.Properties);
        Assert.DoesNotContain("Secret title", Encoding.UTF8.GetString(saved.ProtectedData));
        var revision = saved.Revision;
        var stranger = Guid.NewGuid();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.GetAsync(stranger, saved.Id, now, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.DeleteAsync(stranger, saved.Id, revision, now, default));
        Assert.Empty((Array)await service.ListAsync(stranger, now, default));
        await service.GetAsync(owner, saved.Id, now.AddDays(2), default);
        await service.SaveAsync(owner, saved.Id, revision, Form(), new(), now.AddDays(3), default);
        Assert.Equal(now, saved.SavedAt);
        Assert.Equal(revision, saved.Revision);
        await service.SaveAsync(owner, saved.Id, revision, Form("""{"price":"800"}"""), new(), now.AddDays(4), default);
        Assert.NotEqual(revision, saved.Revision);
        Assert.Equal(now.AddDays(4), saved.SavedAt);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            service.SaveAsync(owner, saved.Id, revision, Form(), new(), now, default));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => service.DeleteAsync(owner, saved.Id, revision, now, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.GetAsync(owner, saved.Id, saved.ExpiresAt, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.SaveAsync(owner, saved.Id, saved.Revision, Form(), new(), saved.ExpiresAt, default));
    }

    [Fact]
    public async Task WarnOnceResetOnEditAndPurgeExpired()
    {
        using var db = new CatalogDbContext(options);
        var service = Service(db);
        var now = DateTime.UtcNow;
        await service.SaveAsync(owner, null, null, Form(), new(), now.AddDays(-24), default);
        var saved = Assert.Single(db.ListingDrafts);
        await service.SweepAsync(default);
        await service.SweepAsync(default);
        notifications.Verify(n => n.SendNotificationAsync(owner, "ListingDraftExpiring", It.IsAny<string>(), saved.Id), Times.Once);
        Assert.NotNull(saved.WarnedAt);
        await service.SaveAsync(owner, saved.Id, saved.Revision, Form("""{"price":"800"}"""),
            new() { DraftInactivityDays = 10, DraftWarningDays = 2 }, now, default);
        Assert.Null(saved.WarnedAt);
        Assert.InRange(saved.WarnAt, now.AddDays(8).AddHours(-1), now.AddDays(8).AddHours(1));
        await service.SaveAsync(owner, null, null, Form(), new(), now.AddDays(-31), default);
        await service.SweepAsync(default);
        Assert.Same(saved, Assert.Single(db.ListingDrafts));
    }

    [Fact]
    public void LisbonDaysAndPolicyBounds()
    {
        var record = new ListingDraft();
        record.Touch(new DateTime(2026, 3, 1, 13, 0, 0, DateTimeKind.Utc), 30, 7);
        Assert.Equal(12, record.ExpiresAt.Hour);
        Assert.Equal(13, record.WarnAt.Hour);
        Assert.NotNull(new TrustPolicy { DraftInactivityDays = 7 }.Validate());
        Assert.Null(new TrustPolicy().Validate());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"ownershipReceipt":"invalid"}""")]
    [InlineData("""{"isPublic":true}""")]
    [InlineData("""{"title":{"raw":"html"}}""")]
    public async Task RejectsUnsafeOrEmptyDrafts(string json)
    {
        using var db = new CatalogDbContext(options);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Service(db).SaveAsync(owner, null, null, Form(json), new(), DateTime.UtcNow, default));
        Assert.Empty(db.ListingDrafts);
    }

    [Fact]
    public async Task LocalScannedOriginalsRevalidateAndRemoveAfterConversion()
    {
        var cs = Environment.GetEnvironmentVariable("WK_DRAFT_DB");
        if (Environment.GetEnvironmentVariable("WK_STORAGE_TEST") != "local" || cs == null) return;
        var target = new Npgsql.NpgsqlConnectionStringBuilder(cs);
        Assert.Equal("127.0.0.1", target.Host);
        Assert.Equal("wk_storage_drafts", target.Database);
        var cfg = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        Assert.Equal("127.0.0.1", cfg["Documents:ScannerHost"]);
        Assert.Equal("http://127.0.0.1:19000", cfg["Storage:Temporary:Endpoint"]);
        Assert.Equal("wk-temporary", cfg["Storage:Temporary:Bucket"]);
        var pg = new DbContextOptionsBuilder<CatalogDbContext>().UseNpgsql(cs).Options;
        using var store = new S3PrivateObjects(cfg);
        var files = new ListingDraftFiles(pg, new(cfg), store, new(cfg));
        await using var db = new CatalogDbContext(pg);
        await db.Database.MigrateAsync();
        var service = Service(db, files);
        using var pdf = new MemoryStream();
        using (var doc = new iText.Kernel.Pdf.PdfDocument(new iText.Kernel.Pdf.PdfWriter(pdf))) doc.AddNewPage();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var form = Form("""{"matrixArticle":"19"}""", """[{"kind":"caderneta"},{"kind":"photo","main":true}]""", pdf.ToArray(), png);
        await service.SaveAsync(owner, null, null, form, new(), DateTime.UtcNow, default);
        db.ChangeTracker.Clear();
        var draft = db.ListingDrafts.Single(d => d.OwnerId == owner);
        var ids = db.DraftBlobs.Where(b => b.DraftId == draft.Id).Select(b => b.Id).ToList();
        Assert.Equal(2, ids.Count);
        foreach (var id in ids)
        {
            var bytes = await files.ReadAsync(owner, draft.Id, id, default);
            Assert.NotEqual(bytes, await store.GetAsync(Container.Temporary, id, default));
            await Assert.ThrowsAsync<KeyNotFoundException>(() => service.PhotoAsync(Guid.NewGuid(), draft.Id, id, default));
            if (bytes.SequenceEqual(png)) Assert.Equal(bytes, (await service.PhotoAsync(owner, draft.Id, id, default)).Bytes);
            else await Assert.ThrowsAsync<KeyNotFoundException>(() => service.PhotoAsync(owner, draft.Id, id, default));
        }
        var extraction = new Mock<IDocumentExtractionService>();
        extraction.Setup(e => e.ExtractDataAsync(It.IsAny<Stream>(), "document.pdf", "caderneta"))
            .ReturnsAsync(new DocumentExtractionResultDto(MatrixArticle: "19", Holders: [new("Owner", null), new("Other", null)]));
        var dto = new CreatePropertyDto { MatrixArticle = "20" };
        await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareConversionAsync(owner, draft.Id, draft.Revision,
            dto, extraction.Object, new(provider), default));
        Assert.True(db.ListingDrafts.Any(d => d.Id == draft.Id));
        dto.MatrixArticle = "19";
        await service.PrepareConversionAsync(owner, draft.Id, draft.Revision, dto, extraction.Object, new(provider), default);
        Assert.Equal(1, dto.AdditionalOwners);
        Assert.Equal("Tax", dto.OwnershipReadSource);
        await db.SaveChangesAsync();
        await service.SweepAsync(default);
        foreach (var id in ids)
            await Assert.ThrowsAsync<NoSuchKeyException>(() => store.GetAsync(Container.Temporary, id, default));
    }
}
