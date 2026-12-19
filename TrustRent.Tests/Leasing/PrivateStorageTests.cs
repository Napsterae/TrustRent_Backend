using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using TrustRent.Modules.Leasing.Storage;
using System.Security.Cryptography;

namespace TrustRent.Tests.Leasing;

public class PrivateStorageTests
{
    [Fact]
    public void KeyRotationBindsEachCopyToItsRecord()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var keys = new DocumentKeys(config);
        Assert.Throws<InvalidOperationException>(keys.Check);
        config["Storage:KeyId"] = "v1";
        config["Storage:Keys:v1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        byte[] source = [10, 11, 12];
        var bytes = keys.Seal(keys.Current, "contract-a", source);
        config["Storage:KeyId"] = "v2";
        config["Storage:Keys:v2"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        Assert.Equal(source, keys.Open("v1", "contract-a", bytes));
        Assert.ThrowsAny<CryptographicException>(() => keys.Open("v1", "other", bytes));
        bytes[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => keys.Open("v1", "contract-a", bytes));
    }

    [Fact]
    public async Task LocalMinio()
    {
        if (Environment.GetEnvironmentVariable("WK_STORAGE_TEST") != "local") return;
        var cfg = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        foreach (var area in Enum.GetValues<Container>())
        {
            var backup = area == Container.Recovery;
            var section = "Storage:" + (backup ? "Backup:" : "Primary:");
            var address = cfg[section + "Endpoint"];
            Assert.Equal(backup ? "http://127.0.0.1:19002" : "http://127.0.0.1:19000", address);
            var bucket = "wk-" + area.ToString().ToLowerInvariant();
            Assert.Equal(bucket, cfg["Storage:" + area]);
            using var s3 = new AmazonS3Client(cfg[section + "AccessKey"], cfg[section + "SecretKey"],
                new AmazonS3Config { ServiceURL = address, AuthenticationRegion = "us-east-1", ForcePathStyle = true });
            if ((await s3.ListBucketsAsync()).Buckets?.Any(b => b.BucketName == bucket) != true)
                await s3.PutBucketAsync(new PutBucketRequest { BucketName = bucket, UseClientRegion = false });
        }
        using var store = new S3PrivateObjects(cfg);
        await store.CheckAsync(default);
        var id = Guid.NewGuid();
        var encrypted = RandomNumberGenerator.GetBytes(48);
        await store.PutAsync(Container.Temporary, id, encrypted, default);
        Assert.Equal(encrypted, await store.GetAsync(Container.Temporary, id, default));
        await store.DeleteTemporaryAsync(id, default);
        await Assert.ThrowsAsync<NoSuchKeyException>(() => store.GetAsync(Container.Temporary, id, default));

        var connection = Environment.GetEnvironmentVariable("WK_STORAGE_DB");
        if (connection == null) return;
        var target = new Npgsql.NpgsqlConnectionStringBuilder(connection);
        Assert.Equal("localhost", target.Host);
        Assert.StartsWith("wk_storage_", target.Database);
        var options = new DbContextOptionsBuilder<LeasingDbContext>().UseNpgsql(connection).Options;
        await using var db = new LeasingDbContext(options);
        await db.Database.MigrateAsync();
        var archive = new DocumentArchive(options, store, new DocumentKeys(cfg));
        var lease = Guid.NewGuid();
        var pdf = "%PDF-synthetic-stage-1"u8.ToArray();
        var saved = await archive.SaveAsync(lease, Purpose.Signed, pdf);
        var audit = await archive.SaveAsync(lease, Purpose.SigningAudit, "[]"u8.ToArray(), saved.Id);
        await Assert.ThrowsAsync<FileNotFoundException>(() => archive.ReadContractAsync(lease, audit.Locator));
        await Assert.ThrowsAsync<FileNotFoundException>(() => archive.ReadContractAsync(Guid.NewGuid(), saved.Locator));
        using var freshStore = new S3PrivateObjects(cfg);
        var fresh = new DocumentArchive(options, freshStore, new DocumentKeys(cfg));
        Assert.Equal(pdf, await fresh.ReadContractAsync(lease, saved.Locator));
        await fresh.VerifyAsync(audit.Id);
        await store.PutAsync(Container.Contracts, saved.Id, encrypted, default);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => fresh.VerifyAsync(saved.Id));
        Assert.NotNull((await db.Documents.AsNoTracking().SingleAsync(d => d.Id == saved.Id)).FailedAt);
        await fresh.VerifyAsync(saved.Id, restore: true);
        Assert.Null(Environment.GetEnvironmentVariable("WEKAZA_LOCAL_DOCUMENSO"));
        Assert.Null(Environment.GetEnvironmentVariable("WEKAZA_SIGNING_TEST_URL"));
        var folder = Directory.CreateTempSubdirectory("wk-storage-flow-");
        try { await RentalActivationFlowTests.RunAsync(folder.FullName, true, true, fresh); }
        finally { folder.Delete(true); }
        Assert.Equal(pdf, await fresh.ReadContractAsync(lease, saved.Locator));
    }
}
