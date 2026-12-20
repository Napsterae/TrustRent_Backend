using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using TrustRent.Api.Endpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Text.Json;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Storage;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

// Both fixtures migrate the same local storage database.
[Collection("Local storage database")]
public class DocumentRoomTests
{
    [Theory]
    [InlineData("Official")]
    [InlineData("Informal")]
    public async Task EachTenantMustOpenAndConfirmTheCurrentVersion(string mode)
    {
        using var catalog = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var admin = new AdminDbContext(new DbContextOptionsBuilder<AdminDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var second = Guid.NewGuid();
        var property = new Property { Id = Guid.NewGuid(), LandlordId = owner, EnergyClass = "B",
            EnergyCertificateNumber = "SCE123456789", EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(2) };
        var app = new Application { Id = Guid.NewGuid(), Property = property, TenantId = tenant, CoTenantUserId = second,
            CoTenantJoinedAt = DateTime.UtcNow, Status = ApplicationStatus.Accepted };
        catalog.Applications.Add(app);
        await catalog.SaveChangesAsync();

        var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var local = config["WK_STORAGE_TEST"] == "local" && config["Documents:ScannerHost"] == "127.0.0.1" &&
            config["WK_STORAGE_DB"] != null;
        var options = new DbContextOptionsBuilder<LeasingDbContext>();
        if (local)
        {
            var target = new Npgsql.NpgsqlConnectionStringBuilder(config["WK_STORAGE_DB"]);
            Assert.Equal("localhost", target.Host);
            Assert.StartsWith("wk_storage_", target.Database);
            foreach (var area in Enum.GetValues<Container>())
                Assert.Equal(area == Container.Recovery ? "http://127.0.0.1:19002" : "http://127.0.0.1:19000",
                    config[$"Storage:{area}:Endpoint"]);
            options.UseNpgsql(target.ConnectionString);
        }
        else
        {
            config["Storage:KeyId"] = "test";
            config["Storage:Keys:test"] = Convert.ToBase64String(new byte[32]);
            options.UseInMemoryDatabase(Guid.NewGuid().ToString());
        }
        using var storage = local ? new S3PrivateObjects(config) : null;
        IPrivateObjects store = storage ?? (IPrivateObjects)new TemporaryDocumentTests.FakeStore();
        IApplicationPdfScanner scanner = local ? new ApplicationPdfScanner(config) : Mock.Of<IApplicationPdfScanner>();
        using var db = new LeasingDbContext(options.Options);
        if (local) await db.Database.MigrateAsync();
        var lease = new Lease { Id = Guid.NewGuid(), ApplicationId = app.Id, LandlordId = owner,
            PropertyId = property.Id, TenantId = tenant, CoTenantId = second, ContractType = mode };
        db.Leases.Add(lease);
        await db.SaveChangesAsync();
        var archive = new DocumentArchive(options.Options, store, new DocumentKeys(config));
        var room = new ApplicationDocuments(catalog, db, admin, new TemporaryFiles(db, archive, store),
            Mock.Of<INotificationService>(), NullLogger<ApplicationDocuments>.Instance);
        var gate = new ApplicationDeliveryGate(admin, db, room);
        var bytes = ApplicationPdfTests.Pdf();
        async Task Require()
        {
            await using var tx = local ? await db.Database.BeginTransactionAsync() : null;
            await gate.RequireBeforeStartAsync(app.Id, lease.Id);
            await db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
        }
        Task<Guid> Publish(Guid? old) => room.PublishAsync(app.Id, owner, Purpose.Energy, bytes, old, scanner, default);
        Task Confirm(Guid file, Guid actor) => room.ConfirmAsync(app.Id, file, actor, ApplicationDocuments.StatementVersion, default);
        Task Preflight() => gate.RequireBeforeActivationAsync(app.Id, lease.Id);
        Task<string?> Dashboard(Guid user) => gate.DashboardRequirementAsync(app.Id, lease.Id, user, default);
        Assert.Null(await Dashboard(owner));
        await Preflight();
        await Require();
        Assert.Null(await room.DescribeAsync(app.Id, owner, default));
        var policy = new PlatformSetting { Key = TrustPolicy.Key,
            Value = JsonSerializer.Serialize(new TrustPolicy { ApplicationDocuments = true, MaxDocuments = 1 }) };
        admin.PlatformSettings.Add(policy);
        await admin.SaveChangesAsync();
        Assert.Equal("Share", await Dashboard(owner));
        await Assert.ThrowsAsync<RoomConflictException>(Preflight);
        await Assert.ThrowsAsync<RoomConflictException>(Require);
        Assert.Null(await room.DescribeAsync(app.Id, Guid.NewGuid(), default));
        await Assert.ThrowsAsync<RoomConflictException>(() =>
            room.PublishAsync(app.Id, owner, Purpose.Inventory, bytes, null, scanner, default));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(room);
        builder.Services.AddSingleton(scanner);
        await using var server = builder.Build();
        var actor = owner;
        server.Use(async (http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim(ClaimTypes.NameIdentifier, actor.ToString()) }, "test"));
            await next();
        });
        server.UseAuthorization();
        server.MapApplicationDocuments();
        await server.StartAsync();
        using var client = server.GetTestClient();
        var path = $"/api/applications/{app.Id}/documents";
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/pdf");
        form.Add(content, "file", "energy.pdf");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(path + "/Energy", form)).StatusCode);
        client.DefaultRequestHeaders.Add("X-WeKaza-Document", "1");
        var upload = await client.PostAsync(path + "/Energy", form);
        upload.EnsureSuccessStatusCode();
        var first = (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileId").GetGuid();
        actor = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path + "/" + first)).StatusCode);
        actor = tenant;
        Assert.Equal("Confirm", await Dashboard(tenant));
        Assert.Equal("Wait", await Dashboard(owner));
        var description = await client.GetAsync(path);
        description.EnsureSuccessStatusCode();
        Assert.True(description.Headers.CacheControl?.NoStore);
        Assert.True(description.Headers.CacheControl?.Private);
        await Assert.ThrowsAsync<RoomConflictException>(() => Confirm(first, tenant));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Confirm(first, owner));
        var pdf = await client.GetAsync(path + "/" + first);
        Assert.Equal(bytes, await pdf.Content.ReadAsByteArrayAsync());
        Assert.True(pdf.Headers.CacheControl?.NoStore);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        var receiptUrl = path + "/" + first + "/receipt";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(receiptUrl,
            new { version = ApplicationDocuments.StatementVersion, confirm = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync(receiptUrl,
            new { version = ApplicationDocuments.StatementVersion, confirm = true })).StatusCode);
        await Assert.ThrowsAsync<RoomConflictException>(Preflight);
        await Assert.ThrowsAsync<RoomConflictException>(Require);
        Assert.Equal("Wait", await Dashboard(tenant));
        Assert.Equal("Confirm", await Dashboard(second));
        var replacement = await Publish(first);
        await Assert.ThrowsAsync<FileNotFoundException>(() => room.OpenAsync(app.Id, first, tenant, false, default));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Confirm(first, second));
        await Assert.ThrowsAsync<RoomConflictException>(() => Publish(first));
        await Assert.ThrowsAsync<RoomConflictException>(() => Confirm(replacement, tenant));
        await room.OpenAsync(app.Id, replacement, second, true, default);
        await Confirm(replacement, second);
        policy.Value = "{}";
        await admin.SaveChangesAsync();
        await Assert.ThrowsAsync<RoomConflictException>(Preflight);
        await Assert.ThrowsAsync<RoomConflictException>(Require);
        await room.OpenAsync(app.Id, replacement, tenant, false, default);
        await Confirm(replacement, tenant);
        await Confirm(replacement, tenant);
        await Preflight();
        Assert.Null(await Dashboard(owner));
        Assert.Null((await db.Deliveries.SingleAsync(d => d.Id == replacement)).LockedAt);
        property.EnergyClass = "C";
        await catalog.SaveChangesAsync();
        await Assert.ThrowsAsync<RoomConflictException>(Preflight);
        await Assert.ThrowsAsync<RoomConflictException>(Require);
        property.EnergyClass = "B";
        await catalog.SaveChangesAsync();
        await Require();
        db.ChangeTracker.Clear();
        var evidence = await db.Deliveries.Include(d => d.Receipts).SingleAsync(d => d.Id == replacement);
        Assert.NotNull(evidence.LockedAt);
        Assert.Equal(lease.Id, evidence.LeaseId);
        Assert.Null(evidence.Receipts.Single(r => r.UserId == tenant).DownloadRequestedAt);
        Assert.NotNull(evidence.Receipts.Single(r => r.UserId == second).DownloadRequestedAt);
        await Assert.ThrowsAsync<RoomConflictException>(() => Publish(replacement));
    }
}
