using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

public class ProviderProtocolTests
{
    private sealed class Sandbox(Func<HttpRequestMessage, Task<HttpContent>> send) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => new(HttpStatusCode.OK) { Content = await send(request) };
    }

    internal static async Task ExerciseDocumensoAsync(byte[] pdf)
    {
        var hash = ContractEvidence.Hash(pdf);
        var signed = SigningEvidenceTests.Seal(pdf);
        var completed = false;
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
                    Assert.Equal(hash, payload.GetProperty("externalId").GetString());
                    Assert.Equal("SEQUENTIAL", payload.GetProperty("meta").GetProperty("signingOrder").GetString());
                    Assert.Equal(2, payload.GetProperty("recipients")[1].GetProperty("signingOrder").GetInt32());
                    Assert.Equal("SIGNATURE", payload.GetProperty("recipients")[0].GetProperty("fields")[0].GetProperty("type").GetString());
                    return JsonContent.Create(new { id = "envelope_test" });
                case "/api/v2/envelope/distribute":
                    distributed = true;
                    return JsonContent.Create(new { });
                case "/api/v2/envelope/envelope_test":
                    Assert.True(distributed);
                    return JsonContent.Create(new
                    {
                        id = "envelope_test", externalId = hash, status = completed ? "COMPLETED" : "PENDING",
                        documentMeta = new { signingOrder = "SEQUENTIAL" }, envelopeItems = new[] { new { id = "item" } },
                        recipients = Enumerable.Range(1, 2).Select(i => new
                        {
                            id = i, role = "SIGNER", email = $"{i}@example.test", token = $"token{i}", signingOrder = i,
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
            NullLogger<DocumensoSigningProvider>.Instance, handler);
        var started = await provider.InitiateSigningAsync(pdf, "Teste", [
            new(Guid.NewGuid(), "1@example.test", "One", LeaseSignatoryRole.Landlord, 1),
            new(Guid.NewGuid(), "2@example.test", "Two", LeaseSignatoryRole.Tenant, 2)]);
        Assert.Equal("2", started.RecipientIds!["2@example.test"]);
        var link = await provider.GetEmbeddedUrlAsync(started.ExternalRequestId, "1@example.test");
        var parts = link.EmbeddedUrl.Split('#');
        Assert.Equal("https://sign.example.test/embed/sign/token1", parts[0]);
        var options = JsonSerializer.Deserialize<JsonElement>(Uri.UnescapeDataString(
            System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(parts[1]))));
        Assert.Equal("pt-BR", options.GetProperty("language").GetString());
        Assert.True(options.GetProperty("lockName").GetBoolean());
        Assert.True(options.GetProperty("lockEmail").GetBoolean());
        Assert.True(options.GetProperty("allowDocumentRejection").GetBoolean());
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.DownloadSignedDocumentAsync(started.ExternalRequestId));
        completed = true;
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
