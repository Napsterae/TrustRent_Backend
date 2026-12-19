using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using System.Text.Json;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Storage;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public class TemporaryDocumentTests
{
    [Theory]
    [InlineData("Official")]
    [InlineData("Informal")]
    public async Task AudienceCompletionReminderHoldAndCancellation(string mode)
    {
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        var app = new Application { Id = Guid.NewGuid(), Property = new Property { Id = Guid.NewGuid(), LandlordId = owner, EnergyClass = "A", EnergyCertificateNumber = "SCE123456", EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1) },
            TenantId = tenant, CoTenantUserId = other, CoTenantJoinedAt = DateTime.UtcNow, Status = ApplicationStatus.Accepted };
        using var catalog = new CatalogDbContext(Options<CatalogDbContext>());
        using var admin = new AdminDbContext(Options<AdminDbContext>());
        admin.PlatformSettings.Add(new PlatformSetting { Key = TrustPolicy.Key,
            Value = JsonSerializer.Serialize(new TrustPolicy { ApplicationDocuments = true, MaxDocuments = 1 }) });
        await admin.SaveChangesAsync();
        var options = Options<LeasingDbContext>();
        using var db = new LeasingDbContext(options);
        catalog.Applications.Add(app);
        await catalog.SaveChangesAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Storage:KeyId"] = "v1";
        config["Storage:Keys:v1"] = Convert.ToBase64String(new byte[32]);
        var objects = new FakeStore();
        var archive = new DocumentArchive(options, objects, new DocumentKeys(config));
        var files = new TemporaryFiles(db, archive, objects);
        var notifications = new Mock<INotificationService>();
        var service = new ApplicationDocuments(catalog, db, admin, files, notifications.Object,
            NullLogger<ApplicationDocuments>.Instance);
        var bytes = "%PDF-sample"u8.ToArray();
        Task<Guid> Save(Guid who, Purpose purpose) => service.PublishAsync(app.Id, who, purpose, bytes, null, Mock.Of<IApplicationPdfScanner>(), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Save(tenant, Purpose.Energy));
        await Assert.ThrowsAsync<InvalidDataException>(() => Save(owner, Purpose.Signed));
        await Assert.ThrowsAsync<InvalidDataException>(() => Save(owner, Purpose.Instructions));
        var id = await Save(owner, Purpose.Energy);
        notifications.Invocations.Clear();
        Assert.Single(objects.Data);
        Assert.Equal(bytes, await service.OpenAsync(app.Id, id, tenant, false, default));
        Assert.Equal(bytes, await service.OpenAsync(app.Id, id, other, false, default));
        await Assert.ThrowsAsync<FileNotFoundException>(() => service.OpenAsync(app.Id, id, Guid.NewGuid(), false, default));
        var before = await db.Documents.AsNoTracking().SingleAsync();
        Assert.Equal(30, before.InactivityDays);
        Assert.Equal(48, (before.ExpiresAt!.Value - before.WarnAt!.Value).TotalHours);

        var completed = DateTime.UtcNow.AddDays(-6);
        var lease = new Lease { Id = Guid.NewGuid(), TenantId = tenant, LandlordId = owner,
            CoTenantId = other, ApplicationId = app.Id, ContractType = mode };
        db.Leases.Add(lease);
        if (mode == "Official") lease.ContractSignedAt = completed;
        else
        {
            foreach (var actor in new[] { owner, tenant, other })
                lease.TermAcceptances.Add(new LeaseTermAcceptance { Id = Guid.NewGuid(), UserId = actor, AcceptedAt = completed });
        }
        await db.SaveChangesAsync();
        await service.SweepAsync(default);
        await service.SweepAsync(default);
        var file = await db.Documents.SingleAsync();
        Assert.Equal(completed, file.CompletedAt);
        Assert.InRange((file.ExpiresAt!.Value - completed).TotalHours, 167, 169);
        notifications.Verify(n => n.SendNotificationAsync(It.IsAny<Guid>(), "application", It.IsAny<string>(), app.Id), Times.Exactly(3));
        file.Hold = true;
        await db.SaveChangesAsync();
        app.Status = ApplicationStatus.Rejected;
        await catalog.SaveChangesAsync();
        await Assert.ThrowsAsync<FileNotFoundException>(() => service.OpenAsync(app.Id, id, tenant, false, default));
        await service.SweepAsync(default);
        Assert.Single(objects.Data);
        file = await db.Documents.SingleAsync();
        Assert.NotNull(file.RevokedAt);
        file.Hold = false;
        await db.SaveChangesAsync();
        objects.FailDeletion = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SweepAsync(default));
        Assert.Single(objects.Data);
        objects.FailDeletion = false;
        await service.SweepAsync(default);
        Assert.Empty(objects.Data);
        Assert.Equal(DocumentState.Removed, (await db.Documents.SingleAsync()).State);
    }

    [Fact]
    public async Task MissingRecoveryPreventsPublicationAndRecordsAFailure()
    {
        var options = Options<LeasingDbContext>();
        var objects = new FakeStore { FailRecovery = true };
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Storage:KeyId"] = "primary";
        config["Storage:Keys:primary"] = Convert.ToBase64String(new byte[32]);
        var archive = new DocumentArchive(options, objects, new DocumentKeys(config));
        var lease = Guid.NewGuid();
        await Assert.ThrowsAsync<IOException>(() => archive.SaveAsync(lease, Purpose.Original, "%PDF-test"u8.ToArray()));
        await using var db = new LeasingDbContext(options);
        var record = await db.Documents.SingleAsync();
        Assert.Equal(DocumentState.Failed, record.State);
        Assert.NotNull(record.FailedAt);
        Assert.Null(record.VerifiedAt);
        await Assert.ThrowsAsync<FileNotFoundException>(() => archive.ReadContractAsync(lease, record.Locator));
        objects.FailRecovery = false;
        var retry = await archive.SaveAsync(lease, Purpose.Original, "%PDF-test"u8.ToArray());
        Assert.NotEqual(record.Id, retry.Id);
        Assert.Equal(DocumentState.Ready, retry.State);
    }

    [Fact]
    public void ExpiryNeverReopensAndDurableDocumentsAreExcluded()
    {
        var now = DateTime.UtcNow;
        var file = new DocumentRecord { Purpose = Purpose.Inventory, State = DocumentState.Ready, ExpiresAt = now };
        Assert.False(TemporaryFiles.Available(file, now));
        Assert.False(TemporaryFiles.Update(file, now, now, false));
        file.Purpose = Purpose.Signed;
        Assert.False(TemporaryFiles.Update(file, now, null, true));
    }

    private static DbContextOptions<T> Options<T>() where T : DbContext =>
        new DbContextOptionsBuilder<T>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    internal sealed class FakeStore : IPrivateObjects
    {
        public readonly Dictionary<(Container, Guid), byte[]> Data = new();
        public bool FailDeletion;
        public bool FailRecovery;
        public Task CheckAsync(CancellationToken ct) => Task.CompletedTask;
        public Task PutAsync(Container area, Guid id, byte[] bytes, CancellationToken ct)
        {
            if (area == Container.Recovery && FailRecovery) throw new IOException();
            Data.Add((area, id), bytes);
            return Task.CompletedTask;
        }
        public Task<byte[]> GetAsync(Container area, Guid id, CancellationToken ct) => Task.FromResult(Data[(area, id)]);
        public Task DeleteTemporaryAsync(Guid id, CancellationToken ct)
        {
            if (FailDeletion) throw new IOException();
            Data.Remove((Container.Temporary, id));
            return Task.CompletedTask;
        }
    }
}
