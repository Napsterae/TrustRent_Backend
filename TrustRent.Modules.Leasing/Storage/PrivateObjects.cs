using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TrustRent.Modules.Leasing.Storage;

public enum Container { Contracts, Evidence, Temporary, Recovery }

public interface IPrivateObjects
{
    Task PutAsync(Container area, Guid id, byte[] bytes, CancellationToken ct);
    Task<byte[]> GetAsync(Container area, Guid id, CancellationToken ct);
    Task DeleteTemporaryAsync(Guid id, CancellationToken ct);
    Task CheckAsync(CancellationToken ct);
}

public sealed class S3PrivateObjects : IPrivateObjects, IDisposable
{
    private readonly Dictionary<Container, string> _buckets;
    private readonly Dictionary<Container, AmazonS3Client> _clients = new();
    public const int Limit = 64 * 1024 * 1024;

    public S3PrivateObjects(IConfiguration configuration)
    {
        string Required(string name) => configuration["Storage:" + name]?.Trim() is { Length: > 0 } v
            ? v : throw new InvalidOperationException($"Missing Storage:{name}");
        _buckets = Enum.GetValues<Container>().ToDictionary(x => x, x => Required(x + ":Bucket"));
        if (_buckets.Values.Distinct().Count() != 4 ||
            _buckets.Values.Any(x => !Regex.IsMatch(x, "^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$")))
            throw new InvalidOperationException("Four distinct private storage buckets are required.");
        foreach (var area in _buckets.Keys.Where(a => a != Container.Recovery))
            if (Required(area + ":AccessKey") == Required("Recovery:AccessKey") ||
                Required(area + ":SecretKey") == Required("Recovery:SecretKey"))
                throw new InvalidOperationException("Use separate recovery credentials.");

        AmazonS3Client Connect(string prefix)
        {
            var url = new Uri(Required(prefix + ":Endpoint"), UriKind.Absolute);
            if ((url.Scheme != "https" && !(url.IsLoopback && url.Scheme == "http")) ||
                url.UserInfo != "" || url.Query != "" || url.AbsolutePath != "/" || url.Fragment != "")
                throw new InvalidOperationException("Invalid private storage endpoint.");
            return new AmazonS3Client(Required(prefix + ":AccessKey"), Required(prefix + ":SecretKey"),
                new AmazonS3Config
                {
                    ServiceURL = url.GetLeftPart(UriPartial.Authority),
                    AuthenticationRegion = Required(prefix + ":Region"),
                    ForcePathStyle = string.Equals(configuration["Storage:" + prefix + ":PathStyle"], "true", StringComparison.OrdinalIgnoreCase),
                    MaxErrorRetry = 2,
                    Timeout = TimeSpan.FromSeconds(30)
                });
        }

        try
        {
            foreach (var area in _buckets.Keys)
                _clients.Add(area, Connect(area.ToString()));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private AmazonS3Client Client(Container area) => _clients[area];
    private static string Key(Guid id) => $"v1/{id:N}";

    public async Task PutAsync(Container area, Guid id, byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        await Client(area).PutObjectAsync(new PutObjectRequest
        {
            BucketName = _buckets[area], Key = Key(id), InputStream = stream,
            ContentType = "application/octet-stream", UseChunkEncoding = false
        }, ct);
    }

    public async Task<byte[]> GetAsync(Container area, Guid id, CancellationToken ct)
    {
        using var response = await Client(area).GetObjectAsync(_buckets[area], Key(id), ct);
        if (response.ContentLength is < 29 or > Limit + 28) throw new InvalidDataException("Invalid document size.");
        var bytes = new byte[checked((int)response.ContentLength)];
        await response.ResponseStream.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    public async Task DeleteTemporaryAsync(Guid id, CancellationToken ct) =>
        await Client(Container.Temporary).DeleteObjectAsync(_buckets[Container.Temporary], Key(id), ct);

    public async Task CheckAsync(CancellationToken ct)
    {
        foreach (var area in _buckets.Keys)
            await Client(area).ListObjectsV2Async(new ListObjectsV2Request
                { BucketName = _buckets[area], Prefix = "health/", MaxKeys = 1 }, ct);
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values) client.Dispose();
    }
}

public sealed class DocumentKeys(IConfiguration config)
{
    public string Current => config["Storage:KeyId"] ?? throw new InvalidOperationException("Missing Storage:KeyId");

    private AesGcm Cipher(string version)
    {
        if (!Regex.IsMatch(version, "^[a-zA-Z0-9_-]{1,48}$")) throw new InvalidOperationException("Invalid document key ID.");
        var key = Convert.FromBase64String(config["Storage:Keys:" + version] ?? "");
        if (key.Length != 32) throw new InvalidOperationException("Missing 32-byte document key.");
        try { return new AesGcm(key, 16); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public void Check() { using var cipher = Cipher(Current); }

    // AES-GCM envelope v1: random nonce, authentication tag, ciphertext.
    public byte[] Seal(string version, string context, byte[] data)
    {
        using var cipher = Cipher(version);
        var result = new byte[28 + data.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        cipher.Encrypt(result.AsSpan(0, 12), data, result.AsSpan(28), result.AsSpan(12, 16), Encoding.UTF8.GetBytes(context));
        return result;
    }

    public byte[] Open(string version, string context, byte[] envelope)
    {
        using var cipher = Cipher(version);
        if (envelope.Length < 29) throw new InvalidDataException("Missing document content.");
        var result = new byte[envelope.Length - 28];
        cipher.Decrypt(envelope.AsSpan(0, 12), envelope.AsSpan(28), envelope.AsSpan(12, 16), result, Encoding.UTF8.GetBytes(context));
        return result;
    }
}
