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
    }
}
