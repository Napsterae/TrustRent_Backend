using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Interfaces;

namespace TrustRent.Modules.Leasing.Services;

public sealed class DocuSealSigningProvider : ISigningProvider
{
    private readonly HttpClient _http;
    private readonly bool _qesEnabled;
    private readonly string _host;
    public string Name => "DocuSeal";

    public DocuSealSigningProvider(string baseUrl, string apiKey, bool qesEnabled, HttpClient httpClient,
        ILogger<DocuSealSigningProvider> logger)
    {
        _http = httpClient;
        _qesEnabled = qesEnabled;
        _http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        _http.DefaultRequestHeaders.Add("X-Auth-Token", apiKey);
        _host = _http.BaseAddress.Host.StartsWith("api.") ? _http.BaseAddress.Host[4..] : _http.BaseAddress.Host;
    }

    public async Task<InitiateSigningResult> InitiateSigningAsync(byte[] contractPdf, string documentName, List<SignerInfo> signers)
    {
        if (_qesEnabled)
            throw new InvalidOperationException("A assinatura qualificada requer validação prévia da configuração do prestador.");
        var areas = SignaturePlacement.Find(contractPdf, signers.Count);
        var payload = new
        {
            name = documentName, send_email = false, order = "preserved",
            submitters = signers.Select(s => new { name = s.Name, email = s.Email, role = s.Role.ToString(), order = s.SequenceOrder - 1 }),
            documents = new[] { new
            {
                name = documentName, file = Convert.ToBase64String(contractPdf),
                fields = signers.Select((s, index) =>
                {
                    var a = areas[index];
                    return new
                    {
                        name = $"Assinatura {s.SequenceOrder}", role = s.Role.ToString(), type = "signature", required = true,
                        areas = new[] { new { x = a.X, y = a.Y, w = a.Width, h = a.Height, page = a.Page } }
                    };
                })
            } }
        };
        using var created = await _http.PostAsJsonAsync("submissions/pdf", payload);
        var data = await created.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        var recipients = data.GetProperty("submitters").EnumerateArray().ToDictionary(
            r => r.GetProperty("email").GetString()!, r => r.GetProperty("id").ToString(), StringComparer.OrdinalIgnoreCase);
        return new(data.GetProperty("id").ToString(), DateTime.UtcNow.AddMinutes(30), recipients);
    }

    private async Task<JsonElement> ReadAsync(string id)
    {
        var data = await _http.GetFromJsonAsync<JsonElement>($"submissions/{Uri.EscapeDataString(id)}");
        if (data.GetProperty("id").ToString() != id || data.GetProperty("submitters_order").GetString() != "preserved")
            throw new InvalidOperationException("A ordem de assinatura não corresponde ao contrato.");
        return data;
    }

    public async Task<EmbeddedUrlResult> GetEmbeddedUrlAsync(string externalRequestId, string signerEmail)
    {
        var data = await ReadAsync(externalRequestId);
        var person = data.GetProperty("submitters").EnumerateArray().Single(
            r => StringComparer.OrdinalIgnoreCase.Equals(r.GetProperty("email").GetString(), signerEmail));
        if (data.GetProperty("status").GetString() is "completed" or "expired" or "declined" ||
            person.GetProperty("completed_at").ValueKind != JsonValueKind.Null)
            throw new InvalidOperationException("O pedido de assinatura já não está disponível.");
        var slug = person.GetProperty("slug").GetString()!;
        return new($"https://{_host}/s/{Uri.EscapeDataString(slug)}", DateTime.UtcNow.AddMinutes(30),
            person.GetProperty("id").ToString());
    }

    public async Task<byte[]> DownloadSignedDocumentAsync(string externalRequestId)
    {
        var response = await _http.GetFromJsonAsync<JsonElement>($"submissions/{Uri.EscapeDataString(externalRequestId)}/documents");
        var url = new Uri(response.GetProperty("documents").EnumerateArray().Single().GetProperty("url").GetString()!);
        if (url.Scheme != "https" || (url.Host != _host && !url.Host.EndsWith("." + _host, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("O endereço do documento não pertence ao prestador.");
        // Signed download URLs must never receive the API credential.
        using var download = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { MaxResponseContentBufferSize = 25 * 1024 * 1024 };
        return await download.GetByteArrayAsync(url);
    }

    public async Task<SigningSnapshot> InspectAsync(string externalRequestId)
    {
        var data = await ReadAsync(externalRequestId);
        var status = data.GetProperty("status").GetString() switch
        {
            "completed" => ProviderSigningStatus.Completed,
            "expired" => ProviderSigningStatus.Expired,
            "declined" or "rejected" => ProviderSigningStatus.Rejected,
            _ => ProviderSigningStatus.Pending
        };
        var evidence = data.GetProperty("submitters").EnumerateArray().Select((r, index) => new RecipientEvidence(
            r.GetProperty("id").ToString(), r.GetProperty("email").GetString()!,
            r.TryGetProperty("order", out var order) && order.ValueKind == JsonValueKind.Number ? order.GetInt32() + 1 : index + 1,
            r.GetProperty("completed_at").ValueKind == JsonValueKind.String
                ? r.GetProperty("completed_at").GetDateTime().ToUniversalTime() : null)).ToList();
        return new(externalRequestId, status, evidence);
    }

    public async Task<ProviderSigningStatus> GetStatusAsync(string externalRequestId)
        => (await InspectAsync(externalRequestId)).Status;

    public bool VerifyWebhookSignature(string requestBody, string signatureHeader, string secret)
    {
        var parts = signatureHeader.Split('.');
        if (string.IsNullOrWhiteSpace(secret) || parts.Length != 2 || parts[1].Length != 64 ||
            !long.TryParse(parts[0], out var timestamp) || Math.Abs((double)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp) > 300)
            return false;
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{parts[0]}.{requestBody}"));
        try { return CryptographicOperations.FixedTimeEquals(mac, Convert.FromHexString(parts[1])); }
        catch (FormatException) { return false; }
    }

    public WebhookEvent ParseWebhookEvent(string requestBody)
    {
        using var doc = JsonDocument.Parse(requestBody);
        var root = doc.RootElement;
        var name = root.GetProperty("event_type").GetString();
        var type = name switch
        {
            "form.completed" => WebhookEventType.SignerCompleted,
            "submission.completed" => WebhookEventType.AllCompleted,
            "form.declined" => WebhookEventType.Rejected,
            "submission.expired" => WebhookEventType.Expired,
            _ => WebhookEventType.Ignored
        };
        if (type == WebhookEventType.Ignored) return new("", "", type, null);
        var data = root.GetProperty("data");
        var id = data.TryGetProperty("submission_id", out var submissionId) ? submissionId :
            data.TryGetProperty("submission", out var submission) ? submission.GetProperty("id") : data.GetProperty("id");
        return new(id.ToString(), "", type, null);
    }
}
