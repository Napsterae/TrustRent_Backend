using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TrustRent.Shared.Configuration;
using TrustRent.Shared.Models.DocumentExtraction;
using TrustRent.Shared.Services;

namespace TrustRent.Tests.Shared;

public class GeminiDocumentServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _stateFilePath;

    public GeminiDocumentServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"gemini-doc-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _stateFilePath = Path.Combine(_tempDir, "gemini-model-state.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ExtractDocumentAsync_FallsBackToSecondModelOn404_AndAdvancesSelector()
    {
        var requestedUrls = new List<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            requestedUrls.Add(url);

            if (url.Contains("/models/gemini-2.5-flash-lite:generateContent"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent(
                        "{\"error\":{\"message\":\"models/gemini-2.5-flash-lite is not found for API version v1beta\"}}",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (url.Contains("/models/gemini-2.0-flash:generateContent"))
            {
                return Task.FromResult(BuildSuccessResponse(new CadernetaPredialResponse
                {
                    IsAuthentic = true,
                    ImageQuality = "good",
                    AllFieldsExtracted = true,
                    MatrixArticle = "1234",
                    PropertyFraction = "A",
                    ParishConcelho = "Lisboa"
                }));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        var selector = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");
        var service = CreateService(handler, selector, "gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("dummy-pdf"));
        var result = await service.ExtractDocumentAsync<CadernetaPredialResponse>(stream, "caderneta.pdf", "prompt");

        result.MatrixArticle.Should().Be("1234");
        result.PropertyFraction.Should().Be("A");
        selector.ActiveModel.Should().Be("gemini-2.0-flash");
        requestedUrls.Should().HaveCount(2);
        requestedUrls[0].Should().Contain("/models/gemini-2.5-flash-lite:generateContent");
        requestedUrls[1].Should().Contain("/models/gemini-2.0-flash:generateContent");
    }

    [Fact]
    public async Task ExtractDocumentAsync_FallsBackOnEmptyCandidates_AndAdvancesSelector()
    {
        var requestedUrls = new List<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            requestedUrls.Add(url);

            if (url.Contains("/models/m1:generateContent"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"candidates\":[]}", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(BuildSuccessResponse(new RegistoAtResponse
            {
                IsAuthentic = true,
                ImageQuality = "good",
                AllFieldsExtracted = true,
                AtRegistrationNumber = "AT-999"
            }));
        });

        var selector = CreateSelector("m1", "m2");
        var service = CreateService(handler, selector, "m1", "m2");

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("dummy-pdf"));
        var result = await service.ExtractDocumentAsync<RegistoAtResponse>(stream, "at.pdf", "prompt");

        result.AtRegistrationNumber.Should().Be("AT-999");
        selector.ActiveModel.Should().Be("m2");
        requestedUrls.Should().HaveCount(2);
    }

    [Fact]
    public async Task ExtractDocumentAsync_RetriesTransient429Twice_BeforeFallingThrough()
    {
        var m1Attempts = 0;
        var m2Attempts = 0;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/models/m1:generateContent"))
            {
                m1Attempts++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"rate limited\"}}", Encoding.UTF8, "application/json")
                });
            }

            m2Attempts++;
            return Task.FromResult(BuildSuccessResponse(new RegistoAtResponse
            {
                IsAuthentic = true,
                ImageQuality = "good",
                AllFieldsExtracted = true,
                AtRegistrationNumber = "AT-777"
            }));
        });

        var selector = CreateSelector("m1", "m2");
        var service = CreateService(handler, selector, "m1", "m2");

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("dummy-pdf"));
        var result = await service.ExtractDocumentAsync<RegistoAtResponse>(stream, "at.pdf", "prompt");

        result.AtRegistrationNumber.Should().Be("AT-777");
        m1Attempts.Should().Be(2);
        m2Attempts.Should().Be(1);
    }

    [Fact]
    public async Task ExtractDocumentAsync_SucceedsOnTransientRetry_WithoutChangingActiveModel()
    {
        var attempts = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"unavailable\"}}", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(BuildSuccessResponse(new RegistoAtResponse
            {
                IsAuthentic = true,
                ImageQuality = "good",
                AllFieldsExtracted = true,
                AtRegistrationNumber = "AT-555"
            }));
        });

        var selector = CreateSelector("m1", "m2");
        var service = CreateService(handler, selector, "m1", "m2");

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("dummy-pdf"));
        var result = await service.ExtractDocumentAsync<RegistoAtResponse>(stream, "at.pdf", "prompt");

        result.AtRegistrationNumber.Should().Be("AT-555");
        attempts.Should().Be(2);
        selector.ActiveModel.Should().Be("m1");
    }

    [Fact]
    public async Task ExtractDocumentAsync_UsesManualOverrideFirst_AndFallsBackToCandidatesOn404()
    {
        var requestedUrls = new List<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            requestedUrls.Add(url);

            if (url.Contains("/models/gemini-2.5-flash:generateContent"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent(
                        "{\"error\":{\"message\":\"models/gemini-2.5-flash is not found\"}}",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(BuildSuccessResponse(new RegistoAtResponse
            {
                IsAuthentic = true,
                ImageQuality = "good",
                AllFieldsExtracted = true,
                AtRegistrationNumber = "AT-888"
            }));
        });

        var selector = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");
        selector.Promote("gemini-2.5-flash", manualOverride: true);
        var service = CreateService(handler, selector, "gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("dummy-pdf"));
        var result = await service.ExtractDocumentAsync<RegistoAtResponse>(stream, "at.pdf", "prompt");

        result.AtRegistrationNumber.Should().Be("AT-888");
        requestedUrls.Should().HaveCount(2);
        requestedUrls[0].Should().Contain("/models/gemini-2.5-flash:generateContent");
        requestedUrls[1].Should().Contain("/models/gemini-2.5-flash-lite:generateContent");
        selector.ActiveModel.Should().Be("gemini-2.5-flash-lite");
        selector.IsManualOverride.Should().BeFalse();
    }

    private GeminiModelSelector CreateSelector(params string[] candidates)
    {
        var options = Options.Create(new GeminiOptions
        {
            ApiKey = "test-api-key",
            ModelCandidates = candidates.ToList(),
            StateFilePath = _stateFilePath
        });
        var store = new FileModelStateStore(options, NullLogger<FileModelStateStore>.Instance);
        return new GeminiModelSelector(options, store, NullLogger<GeminiModelSelector>.Instance);
    }

    private GeminiDocumentService CreateService(HttpMessageHandler handler, GeminiModelSelector selector, params string[] candidates)
    {
        var options = Options.Create(new GeminiOptions
        {
            ApiKey = "test-api-key",
            ModelCandidates = candidates.ToList(),
            StateFilePath = _stateFilePath
        });

        return new GeminiDocumentService(
            new HttpClient(handler),
            options,
            selector,
            NullLogger<GeminiDocumentService>.Instance);
    }

    private static HttpResponseMessage BuildSuccessResponse<T>(T payload)
    {
        var innerJson = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        var envelope = JsonSerializer.Serialize(new
        {
            candidates = new[]
            {
                new
                {
                    content = new
                    {
                        parts = new[]
                        {
                            new { text = innerJson }
                        }
                    }
                }
            }
        });

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }
}
