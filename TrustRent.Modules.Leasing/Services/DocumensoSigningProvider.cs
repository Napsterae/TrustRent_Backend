using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Interfaces;

namespace TrustRent.Modules.Leasing.Services;

public sealed class DocumensoSigningProvider : ISigningProvider, IDisposable
{
    private readonly HttpClient _http;
    private readonly string? _returnUrl;
    private readonly int _expiryDays;
    public string Name => "Documenso";
    internal bool IsLocal => _http.BaseAddress!.IsLoopback;

    public DocumensoSigningProvider(string baseUrl, string apiKey, ILogger<DocumensoSigningProvider> logger,
        HttpMessageHandler? handler = null, string? returnOrigin = null, int expiryDays = 7)
    {
        _expiryDays = expiryDays is >= 1 and <= 30 ? expiryDays : throw new ArgumentOutOfRangeException(nameof(expiryDays));
        var origin = new Uri(baseUrl.TrimEnd('/') + "/");
        if (!(origin.Scheme == "https" || origin.Scheme == "http" && origin.IsLoopback) ||
            origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new InvalidOperationException("O serviço de assinatura requer um endereço HTTPS.");
        if (!string.IsNullOrWhiteSpace(returnOrigin))
        {
            if (!Uri.TryCreate(returnOrigin, UriKind.Absolute, out var web) ||
                !(web.Scheme == "https" || web.IsLoopback && web.Scheme == "http") ||
                web.UserInfo.Length != 0 || web.PathAndQuery != "/" || web.Fragment.Length != 0)
                throw new InvalidOperationException("A origem de regresso à WeKaza é inválida.");
            // Shared by all recipients. Never send a guest token or participant identifiers.
            _returnUrl = new Uri(web, "/assinatura/regresso").AbsoluteUri;
        }
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = origin,
            MaxResponseContentBufferSize = 25 * 1024 * 1024,
            Timeout = TimeSpan.FromSeconds(30)
        };
        _http.DefaultRequestHeaders.Add("Authorization", apiKey);
    }

    public void Dispose() => _http.Dispose();

    public async Task<InitiateSigningResult> InitiateSigningAsync(byte[] contractPdf, string documentName, List<SignerInfo> signers)
    {
        var areas = SignaturePlacement.Find(contractPdf, signers.Count);
        var payload = new
        {
            title = documentName, type = "DOCUMENT", externalId = ContractEvidence.Hash(contractPdf),
            meta = new { signingOrder = "SEQUENTIAL", distributionMethod = "NONE", language = "pt-BR", redirectUrl = _returnUrl,
                envelopeExpirationPeriod = new { unit = "day", amount = _expiryDays } },
            recipients = signers.Select((s, index) =>
            {
                var a = areas[index];
                return new
                {
                    email = s.Email, name = s.Name, role = "SIGNER", signingOrder = s.SequenceOrder,
                    accessAuth = new[] { "TWO_FACTOR_AUTH" },
                    fields = new[] { new
                    {
                        identifier = 0, type = "SIGNATURE", page = a.Page,
                        positionX = 100 * a.X / a.PageWidth, positionY = 100 * a.Y / a.PageHeight,
                        width = 100 * a.Width / a.PageWidth, height = 100 * a.Height / a.PageHeight
                    } }
                };
            })
        };
        using var form = new MultipartFormDataContent();
        var content = new StringContent(JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        }));
        content.Headers.ContentDisposition = new("form-data") { Name = "\"payload\"" };
        form.Add(content);
        // Browser multipart parsers expect a plain filename, without the filename* extension.
        var file = new ByteArrayContent(contractPdf);
        file.Headers.ContentType = new("application/pdf");
        file.Headers.ContentDisposition = new("form-data") { Name = "\"files\"", FileName = "\"contrato.pdf\"" };
        form.Add(file);
        using var response = await _http.PostAsync("api/v2/envelope/create", form);
        var created = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString()!;
        using var sent = await _http.PostAsJsonAsync("api/v2/envelope/distribute", new { envelopeId = id });
        sent.EnsureSuccessStatusCode();
        var envelope = await ReadAsync(id);
        var recipients = envelope.GetProperty("recipients").EnumerateArray().ToDictionary(
            r => r.GetProperty("email").GetString()!, r => r.GetProperty("id").ToString(), StringComparer.OrdinalIgnoreCase);
        return new(id, DateTime.UtcNow.AddMinutes(30), recipients);
    }

    private async Task<JsonElement> ReadAsync(string id)
    {
        var envelope = await _http.GetFromJsonAsync<JsonElement>($"api/v2/envelope/{Uri.EscapeDataString(id)}");
        if (envelope.GetProperty("id").GetString() != id ||
            envelope.GetProperty("documentMeta").GetProperty("signingOrder").GetString() != "SEQUENTIAL" ||
            envelope.GetProperty("envelopeItems").GetArrayLength() != 1)
            throw new InvalidOperationException("O pedido de assinatura não corresponde ao contrato.");
        foreach (var recipient in envelope.GetProperty("recipients").EnumerateArray())
        {
            if (!recipient.TryGetProperty("authOptions", out var options) || options.ValueKind != JsonValueKind.Object ||
                !options.TryGetProperty("accessAuth", out var methods) || methods.ValueKind != JsonValueKind.Array ||
                !methods.EnumerateArray().Any(v => v.GetString() == "TWO_FACTOR_AUTH"))
                throw new InvalidOperationException("Falta a verificação de acesso do signatário.");
        }
        return envelope;
    }

    public async Task<EmbeddedUrlResult> GetEmbeddedUrlAsync(string externalRequestId, string signerEmail)
    {
        var envelope = await ReadAsync(externalRequestId);
        var recipient = envelope.GetProperty("recipients").EnumerateArray()
            .Single(r => StringComparer.OrdinalIgnoreCase.Equals(r.GetProperty("email").GetString(), signerEmail));
        if (envelope.GetProperty("status").GetString() != "PENDING" ||
            recipient.GetProperty("signingStatus").GetString() != "NOT_SIGNED" || recipient.GetProperty("expired").ValueKind != JsonValueKind.Null)
            throw new InvalidOperationException("Este pedido já não está disponível para assinatura.");
        var expires = DateTime.UtcNow.AddMinutes(30);
        if (!recipient.TryGetProperty("expiresAt", out var value) || value.ValueKind != JsonValueKind.String ||
            !value.TryGetDateTimeOffset(out var expiry) || expiry.UtcDateTime <= DateTime.UtcNow ||
            expiry.UtcDateTime > DateTime.UtcNow.AddDays(_expiryDays).AddMinutes(5))
            throw new InvalidOperationException("O prazo de assinatura está ausente ou é inválido.");
        if (expiry.UtcDateTime < expires) expires = expiry.UtcDateTime;
        var token = recipient.GetProperty("token").GetString();
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("A sessão de assinatura está indisponível.");
        var originalHash = await CheckOriginalAsync(envelope);
        if (token is "." or ".." || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new InvalidOperationException("A ligação de assinatura é inválida.");
        var link = new Uri(_http.BaseAddress!, "sign/" + token);
        var metadata = envelope.GetProperty("documentMeta");
        var returnsHere = _returnUrl != null && metadata.TryGetProperty("redirectUrl", out var redirect) &&
            redirect.GetString() == _returnUrl;
        return new(link.AbsoluteUri, expires, recipient.GetProperty("id").ToString(), originalHash,
            returnsHere ? _returnUrl : null, recipient.GetProperty("name").GetString());
    }

    internal async Task<byte[]> ReadAuditAsync(string id, IReadOnlyList<RecipientEvidence> recipients)
    {
        // Keep the original API records in a restricted encrypted sidecar. Never send these to clients.
        var events = new Dictionary<string, JsonElement>();
        var completed = new HashSet<string>();
        var confirmed = new HashSet<string>();
        var count = -1;
        for (var page = 1; page <= 50; page++)
        {
            var result = await _http.GetFromJsonAsync<JsonElement>(
                $"api/v2/envelope/{Uri.EscapeDataString(id)}/audit-log?perPage=100&page={page}&orderByDirection=asc");
            if (page == 1) count = result.GetProperty("count").GetInt32();
            if (count != result.GetProperty("count").GetInt32()) break;
            foreach (var item in result.GetProperty("data").EnumerateArray())
            {
                if (item.GetProperty("envelopeId").GetString() != id ||
                    !events.TryAdd(item.GetProperty("id").GetString()!, item))
                    throw new InvalidOperationException("Registo de assinatura inconsistente.");
                if (item.GetProperty("type").GetString() == "DOCUMENT_ACCESS_AUTH_2FA_VALIDATED" &&
                    item.GetProperty("data").TryGetProperty("method", out var method) && method.GetString() == "email")
                    confirmed.Add(item.GetProperty("data").GetProperty("recipientId").ToString());
                if (item.GetProperty("type").GetString() == "DOCUMENT_RECIPIENT_COMPLETED")
                    completed.Add(item.GetProperty("data").GetProperty("recipientId").ToString());
            }
            if (events.Count == count) break;
        }
        if (events.Count != count || !events.Values.Any(e => e.GetProperty("type").GetString() == "DOCUMENT_COMPLETED") ||
            !completed.SetEquals(recipients.Select(r => r.Id)) || !confirmed.SetEquals(completed))
            throw new InvalidOperationException("Registo de assinatura incompleto.");
        return JsonSerializer.SerializeToUtf8Bytes(events.Values);
    }

    public async Task<byte[]> DownloadSignedDocumentAsync(string externalRequestId)
    {
        var envelope = await ReadAsync(externalRequestId);
        if (envelope.GetProperty("status").GetString() != "COMPLETED")
            throw new InvalidOperationException("O PDF final ainda não está disponível.");
        await CheckOriginalAsync(envelope);
        return await _http.GetByteArrayAsync(DownloadPath(envelope) + "signed");
    }

    private static string DownloadPath(JsonElement envelope)
    {
        var item = envelope.GetProperty("envelopeItems")[0].GetProperty("id").ToString();
        return $"api/v2/envelope/item/{Uri.EscapeDataString(item)}/download?version=";
    }

    private async Task<string> CheckOriginalAsync(JsonElement envelope)
    {
        var original = await _http.GetByteArrayAsync(DownloadPath(envelope) + "original");
        var hash = envelope.GetProperty("externalId").GetString();
        ContractEvidence.RequireHash(original, hash);
        return hash!;
    }

    public async Task<SigningSnapshot> InspectAsync(string externalRequestId)
    {
        var envelope = await ReadAsync(externalRequestId);
        var people = envelope.GetProperty("recipients").EnumerateArray().ToList();
        var status = envelope.GetProperty("status").GetString() switch
        {
            "COMPLETED" => ProviderSigningStatus.Completed,
            "REJECTED" or "CANCELLED" => ProviderSigningStatus.Rejected,
            _ when people.Any(r => r.GetProperty("expired").ValueKind != JsonValueKind.Null) => ProviderSigningStatus.Expired,
            _ => ProviderSigningStatus.Pending
        };
        var evidence = people.Select(r =>
        {
            if (r.GetProperty("role").GetString() != "SIGNER") throw new InvalidOperationException("Interveniente inválido.");
            return new RecipientEvidence(r.GetProperty("id").ToString(), r.GetProperty("email").GetString()!,
                r.GetProperty("signingOrder").GetInt32(), r.GetProperty("signingStatus").GetString() == "SIGNED"
                    ? r.GetProperty("signedAt").GetDateTime().ToUniversalTime() : null, r.GetProperty("name").GetString());
        }).ToList();
        return new(externalRequestId, status, evidence, envelope.GetProperty("externalId").GetString());
    }

    public async Task<ProviderSigningStatus> GetStatusAsync(string externalRequestId)
        => (await InspectAsync(externalRequestId)).Status;

    public bool VerifyWebhookSignature(string requestBody, string signatureHeader, string secret)
        => !string.IsNullOrWhiteSpace(secret) && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(signatureHeader));

    public WebhookEvent ParseWebhookEvent(string requestBody)
    {
        using var doc = JsonDocument.Parse(requestBody);
        var root = doc.RootElement;
        var type = root.GetProperty("event").GetString() switch
        {
            "DOCUMENT_SIGNED" or "DOCUMENT_RECIPIENT_COMPLETED" or "RECIPIENT_COMPLETED" => WebhookEventType.SignerCompleted,
            "DOCUMENT_COMPLETED" => WebhookEventType.AllCompleted,
            "DOCUMENT_REJECTED" or "DOCUMENT_CANCELLED" => WebhookEventType.Rejected,
            "DOCUMENT_RECIPIENT_EXPIRED" or "RECIPIENT_EXPIRED" or "DOCUMENT_EXPIRED" => WebhookEventType.Expired,
            _ => WebhookEventType.Ignored
        };
        var id = root.TryGetProperty("payload", out var data) && data.TryGetProperty("envelopeId", out var envelope)
            ? envelope.GetString() : null;
        return new(id ?? "", "", type, null);
    }
}
