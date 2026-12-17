using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Tests.Leasing;

public class ProviderProtocolTests
{
    private sealed class Sandbox(Func<HttpRequestMessage, Task<HttpContent>> send) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => new(HttpStatusCode.OK) { Content = await send(request) };
    }

    [Fact]
    public void SigningWindowUsesProviderTimeRatherThanCallbackTime()
    {
        var start = DateTime.UtcNow.AddHours(-2);
        var session = new LeaseHistory { CreatedAt = start, EventData = JsonSerializer.Serialize(new { ExpiresAt = start.AddMinutes(20) }) };
        Assert.True(SigningProviderService.InSigningWindow(session, start.AddMinutes(10)));
        Assert.False(SigningProviderService.InSigningWindow(session, start.AddSeconds(-1)));
        Assert.False(SigningProviderService.InSigningWindow(session, start.AddMinutes(20)));
        session.EventData = "{}";
        Assert.False(SigningProviderService.InSigningWindow(session, start));
    }

    internal static async Task ExerciseDocumensoAsync(byte[] pdf)
    {
        var hash = ContractEvidence.Hash(pdf);
        var signed = SigningEvidenceTests.Seal(pdf);
        var completed = false;
        var omitConfirmation = false;
        var distributed = false;
        var handler = new Sandbox(async request =>
        {
            Assert.Equal("test-key", request.Headers.GetValues("Authorization").Single());
            switch (request.RequestUri!.PathAndQuery)
            {
                case "/api/v2/envelope/create":
                    var upload = Assert.IsType<MultipartFormDataContent>(request.Content);
                    Assert.Equal(pdf, await upload.Last().ReadAsByteArrayAsync());
                    var payload = JsonSerializer.Deserialize<JsonElement>(await upload.First().ReadAsStringAsync());
                    Assert.Equal("https://web.example.test/assinatura/regresso", payload.GetProperty("meta").GetProperty("redirectUrl").GetString());
                    Assert.Equal(hash, payload.GetProperty("externalId").GetString());
                    Assert.Equal(7, payload.GetProperty("meta").GetProperty("envelopeExpirationPeriod").GetProperty("amount").GetInt32());
                    Assert.Equal("TWO_FACTOR_AUTH", payload.GetProperty("recipients")[0].GetProperty("accessAuth")[0].GetString());
                    Assert.Equal("SEQUENTIAL", payload.GetProperty("meta").GetProperty("signingOrder").GetString());
                    Assert.Equal(2, payload.GetProperty("recipients")[1].GetProperty("signingOrder").GetInt32());
                    Assert.Equal("SIGNATURE", payload.GetProperty("recipients")[0].GetProperty("fields")[0].GetProperty("type").GetString());
                    return JsonContent.Create(new { id = "envelope_test" });
                case "/api/v2/envelope/distribute":
                    distributed = true;
                    return JsonContent.Create(new { });
                case "/api/v2/envelope/envelope_test/audit-log?perPage=100&page=1&orderByDirection=asc":
                    return JsonContent.Create(new { count = 5, data = Enumerable.Range(1, 5).Select(i => new
                    {
                        envelopeId = "envelope_test", id = i.ToString(), data = new { recipientId = i > 3 ? i - 3 : i, method = "email" },
                        type = i < 3 ? "DOCUMENT_RECIPIENT_COMPLETED" :
                            i == 3 || (i == 4 && omitConfirmation) ? "DOCUMENT_COMPLETED" : "DOCUMENT_ACCESS_AUTH_2FA_VALIDATED"
                    }) });
                case "/api/v2/envelope/envelope_test":
                    Assert.True(distributed);
                    return JsonContent.Create(new
                    {
                        id = "envelope_test", externalId = hash, status = completed ? "COMPLETED" : "PENDING",
                        documentMeta = new { signingOrder = "SEQUENTIAL", redirectUrl = "https://web.example.test/assinatura/regresso" }, envelopeItems = new[] { new { id = "item" } },
                        recipients = Enumerable.Range(1, 2).Select(i => new
                        {
                            authOptions = new { accessAuth = new[] { "TWO_FACTOR_AUTH" } }, expiresAt = DateTime.UtcNow.AddDays(1),
                            id = i, role = "SIGNER", name = i == 1 ? "One" : "Two", email = $"{i}@example.test", token = $"token{i}", signingOrder = i,
                            signingStatus = completed ? "SIGNED" : "NOT_SIGNED", expired = (string?)null,
                            signedAt = completed ? DateTime.UtcNow.AddMinutes(i - 3) : (DateTime?)null
                        })
                    });
                case "/api/v2/envelope/item/item/download?version=original": return new ByteArrayContent(pdf);
                case "/api/v2/envelope/item/item/download?version=signed": return new ByteArrayContent(signed.Bytes);
                default: throw new InvalidOperationException();
            }
        });
        using var provider = new DocumensoSigningProvider("https://sign.example.test", "test-key",
            NullLogger<DocumensoSigningProvider>.Instance, handler, "https://web.example.test");
        var started = await provider.InitiateSigningAsync(pdf, "Teste", [
            new(Guid.NewGuid(), "1@example.test", "One", LeaseSignatoryRole.Landlord, 1),
            new(Guid.NewGuid(), "2@example.test", "Two", LeaseSignatoryRole.Tenant, 2)]);
        Assert.Equal("2", started.RecipientIds!["2@example.test"]);
        var link = await provider.GetEmbeddedUrlAsync(started.ExternalRequestId, "1@example.test");
        Assert.Equal("https://sign.example.test/sign/token1", link.EmbeddedUrl);
        Assert.Equal("https://web.example.test/assinatura/regresso", link.ReturnUrl);
        Assert.Equal("One", link.RecipientName);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.DownloadSignedDocumentAsync(started.ExternalRequestId));
        completed = true;
        var people = (await provider.InspectAsync("envelope_test")).Recipients;
        Assert.NotEmpty(await provider.ReadAuditAsync("envelope_test", people));
        omitConfirmation = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ReadAuditAsync("envelope_test", people));
        omitConfirmation = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ReadAuditAsync("envelope_test", people.Take(1).ToList()));
        const string body = """{"event":"DOCUMENT_COMPLETED","payload":{"id":12,"envelopeId":"envelope_test"}}""";
        Assert.False(provider.VerifyWebhookSignature(body, "invalid", "secret"));
        Assert.True(provider.VerifyWebhookSignature(body, "secret", "secret"));
        var evt = provider.ParseWebhookEvent(body);
        var status = await provider.InspectAsync(evt.ExternalRequestId);
        Assert.Equal(ProviderSigningStatus.Completed, status.Status);
        Assert.All(status.Recipients, r => Assert.NotNull(r.SignedAt));
        Assert.Equal(signed.Bytes, await provider.DownloadSignedDocumentAsync(evt.ExternalRequestId));
    }
}
