using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TrustRent.Shared.Configuration;
using TrustRent.Shared.Models.DocumentExtraction;
using TrustRent.Shared.Models.Gemini;
using TrustRent.Shared.Services;

namespace TrustRent.Tests.Shared;

public class GeminiModelEvaluationServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _goldenSetDir;
    private readonly string _stateFilePath;

    public GeminiModelEvaluationServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"gemini-eval-tests-{Guid.NewGuid():N}");
        _goldenSetDir = Path.Combine(_tempDir, "golden-set");
        Directory.CreateDirectory(_goldenSetDir);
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
    public async Task EvaluateAndPromoteAsync_PromotesCheapestPassingCandidate_AndPersistsScorecard()
    {
        await WriteGoldenSetAsync();

        // Candidate order: cheapest-bad -> mid-pass -> pricey-pass
        // cheapest-bad fails accuracy (wrong parishConcelho & matrixArticle); mid-pass & pricey-pass both pass.
        // Expected: mid-pass is promoted because it is cheaper (rank 1) than pricey-pass (rank 2).
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/models/cheapest-bad:generateContent"))
            {
                return Task.FromResult(BuildGeminiEnvelope(new CadernetaPredialResponse
                {
                    IsAuthentic = true,
                    ImageQuality = "good",
                    AllFieldsExtracted = true,
                    MatrixArticle = "9999",
                    PropertyFraction = "Z",
                    ParishConcelho = "Porto"
                }));
            }

            if (url.Contains("/models/mid-pass:generateContent") || url.Contains("/models/pricey-pass:generateContent"))
            {
                return Task.FromResult(BuildGeminiEnvelope(new CadernetaPredialResponse
                {
                    IsAuthentic = true,
                    ImageQuality = "good",
                    AllFieldsExtracted = true,
                    MatrixArticle = "1234",
                    PropertyFraction = "a", // verify case-insensitive field comparison
                    ParishConcelho = "lisboa"
                }));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var options = CreateOptions("cheapest-bad", "mid-pass", "pricey-pass");
        var selector = CreateSelector(options);
        var evaluator = new GeminiModelEvaluationService(
            new HttpClient(handler),
            options,
            selector,
            NullLogger<GeminiModelEvaluationService>.Instance);

        var scorecard = await evaluator.EvaluateAndPromoteAsync();

        scorecard.Should().NotBeNull();
        scorecard!.SelectedModel.Should().Be("mid-pass");
        scorecard.TotalCases.Should().Be(1);
        scorecard.Candidates.Should().HaveCount(3);

        scorecard.Candidates[0].Model.Should().Be("cheapest-bad");
        scorecard.Candidates[0].Passed.Should().BeFalse();
        scorecard.Candidates[0].FieldAccuracy.Should().Be(0);

        scorecard.Candidates[1].Model.Should().Be("mid-pass");
        scorecard.Candidates[1].Passed.Should().BeTrue();
        scorecard.Candidates[1].FieldAccuracy.Should().Be(1.0);

        scorecard.Candidates[2].Model.Should().Be("pricey-pass");
        scorecard.Candidates[2].Passed.Should().BeTrue();

        selector.ActiveModel.Should().Be("mid-pass");
        selector.GetStatus().LastEvaluation.Should().NotBeNull();
        selector.GetStatus().LastEvaluation!.SelectedModel.Should().Be("mid-pass");
    }

    [Fact]
    public async Task EvaluateAndPromoteAsync_RejectsCandidateWhenNotAuthenticOrIncomplete()
    {
        await WriteGoldenSetAsync();

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/models/m1:generateContent"))
            {
                return Task.FromResult(BuildGeminiEnvelope(new CadernetaPredialResponse
                {
                    IsAuthentic = true,
                    ImageQuality = "good",
                    AllFieldsExtracted = false, // fails requirement (c)
                    MatrixArticle = "1234",
                    PropertyFraction = "A",
                    ParishConcelho = "Lisboa"
                }));
            }

            return Task.FromResult(BuildGeminiEnvelope(new CadernetaPredialResponse
            {
                IsAuthentic = true,
                ImageQuality = "good",
                AllFieldsExtracted = true,
                MatrixArticle = "1234",
                PropertyFraction = "A",
                ParishConcelho = "Lisboa"
            }));
        });

        var options = CreateOptions("m1", "m2");
        var selector = CreateSelector(options);
        var evaluator = new GeminiModelEvaluationService(
            new HttpClient(handler),
            options,
            selector,
            NullLogger<GeminiModelEvaluationService>.Instance);

        var scorecard = await evaluator.EvaluateAndPromoteAsync();

        scorecard.Should().NotBeNull();
        scorecard!.Candidates[0].Passed.Should().BeFalse();
        scorecard.Candidates[0].AllAuthenticAndExtracted.Should().BeFalse();
        scorecard.SelectedModel.Should().Be("m2");
        selector.ActiveModel.Should().Be("m2");
    }

    [Fact]
    public async Task EvaluateAndPromoteAsync_WhenManifestMissing_SkipsGracefullyAndReturnsNull()
    {
        var missingDir = Path.Combine(_tempDir, "does-not-exist");
        var options = Options.Create(new GeminiOptions
        {
            ApiKey = "test-api-key",
            ModelCandidates = new List<string> { "m1", "m2" },
            StateFilePath = _stateFilePath,
            GoldenSet = new GeminiGoldenSetOptions { FolderPath = missingDir }
        });
        var selector = CreateSelector(options);
        var evaluator = new GeminiModelEvaluationService(
            new HttpClient(new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("Should not call API"))),
            options,
            selector,
            NullLogger<GeminiModelEvaluationService>.Instance);

        var scorecard = await evaluator.EvaluateAndPromoteAsync();

        scorecard.Should().BeNull();
        selector.ActiveModel.Should().Be("m1");
    }

    [Fact]
    public async Task EvaluateAndPromoteAsync_WhenManualOverrideActive_RecordsScorecardWithoutOverwritingActiveModel()
    {
        await WriteGoldenSetAsync();

        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(BuildGeminiEnvelope(new CadernetaPredialResponse
            {
                IsAuthentic = true,
                ImageQuality = "good",
                AllFieldsExtracted = true,
                MatrixArticle = "1234",
                PropertyFraction = "A",
                ParishConcelho = "Lisboa"
            })));

        var options = CreateOptions("cheapest-pass", "manual-choice");
        var selector = CreateSelector(options);
        selector.Promote("manual-choice", manualOverride: true);

        var evaluator = new GeminiModelEvaluationService(
            new HttpClient(handler),
            options,
            selector,
            NullLogger<GeminiModelEvaluationService>.Instance);

        var scorecard = await evaluator.EvaluateAndPromoteAsync();

        scorecard.Should().NotBeNull();
        scorecard!.SelectedModel.Should().Be("cheapest-pass");
        selector.ActiveModel.Should().Be("manual-choice");
        selector.IsManualOverride.Should().BeTrue();
        selector.GetStatus().LastEvaluation.Should().NotBeNull();
    }

    [Fact]
    public async Task EvaluateAndPromoteAsync_CartaoCidadaoWithSubpaths_ResolvesPromptAndDtoWithoutError()
    {
        var ccDir = Path.Combine(_goldenSetDir, "cc-2024");
        Directory.CreateDirectory(ccDir);
        await File.WriteAllBytesAsync(Path.Combine(ccDir, "cc-2024-front.jpg"), new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        await File.WriteAllBytesAsync(Path.Combine(ccDir, "cc-2024-back.jpg"), new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });

        var manifest = new
        {
            cases = new[]
            {
                new
                {
                    id = "cc-2024-test",
                    docType = "cartao-cidadao",
                    files = new[] { "cc-2024/cc-2024-front.jpg", "cc-2024/cc-2024-back.jpg" },
                    expectedFields = new
                    {
                        fullName = "Maria Silva",
                        citizenCardNumber = "12345678",
                        nif = "200000349"
                    }
                }
            }
        };
        await File.WriteAllTextAsync(Path.Combine(_goldenSetDir, "manifest.json"), JsonSerializer.Serialize(manifest));

        string? capturedRequestBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedRequestBody = await req.Content!.ReadAsStringAsync(ct);
            return BuildGeminiEnvelope(new CartaoCidadaoResponse
            {
                IsAuthentic = true,
                ImageQuality = "good",
                AllFieldsExtracted = true,
                FirstNames = "Maria",
                LastNames = "Silva",
                FullName = "Maria Silva",
                CitizenCardNumber = "12345678",
                Nif = "200000349",
                ExpiryDate = "01/01/2030"
            });
        });

        var options = CreateOptions("m1");
        var selector = CreateSelector(options);
        var evaluator = new GeminiModelEvaluationService(
            new HttpClient(handler),
            options,
            selector,
            NullLogger<GeminiModelEvaluationService>.Instance);

        var scorecard = await evaluator.EvaluateAndPromoteAsync();

        scorecard.Should().NotBeNull();
        scorecard!.SelectedModel.Should().Be("m1");
        scorecard.Candidates[0].Passed.Should().BeTrue();
        scorecard.Candidates[0].AllSchemaValid.Should().BeTrue();
        scorecard.Candidates[0].AllAuthenticAndExtracted.Should().BeTrue();
        scorecard.Candidates[0].FieldAccuracy.Should().Be(1.0);
        scorecard.Candidates[0].Cases[0].Error.Should().BeNull();
        scorecard.Candidates[0].Cases[0].DocType.Should().Be("cartao-cidadao");

        using var reqDoc = JsonDocument.Parse(capturedRequestBody!);
        var parts = reqDoc.RootElement.GetProperty("contents")[0].GetProperty("parts");
        parts.GetArrayLength().Should().Be(3); // 2 images (front + back) + prompt text
        parts[2].GetProperty("text").GetString().Should().Be(DocumentPrompts.CartaoCidadao);
    }

    [Fact]
    public async Task EvaluateAndPromoteAsync_SkipAuthenticityCheckTrue_AllowsIsAuthenticFalseWhenAllFieldsExtracted()
    {
        var ccDir = Path.Combine(_goldenSetDir, "cc-2024");
        Directory.CreateDirectory(ccDir);
        await File.WriteAllBytesAsync(Path.Combine(ccDir, "cc-2024-front.jpg"), new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        await File.WriteAllBytesAsync(Path.Combine(ccDir, "cc-2024-back.jpg"), new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });

        var manifestJson = """
        {
          "cases": [
            {
              "id": "cc-2024-specimen",
              "docType": "cartao-cidadao",
              "files": ["cc-2024/cc-2024-front.jpg", "cc-2024/cc-2024-back.jpg"],
              "skipAuthenticityCheck": true,
              "expectedFields": {}
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(Path.Combine(_goldenSetDir, "manifest.json"), manifestJson);

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            var allExtracted = url.Contains("/models/m2:generateContent");
            return Task.FromResult(BuildGeminiEnvelope(new CartaoCidadaoResponse
            {
                IsAuthentic = false,
                FraudReason = "Documento marcado como SPECIMEN",
                ImageQuality = "good",
                AllFieldsExtracted = allExtracted
            }));
        });

        var options = CreateOptions("m1", "m2");
        var selector = CreateSelector(options);
        var evaluator = new GeminiModelEvaluationService(
            new HttpClient(handler),
            options,
            selector,
            NullLogger<GeminiModelEvaluationService>.Instance);

        var scorecard = await evaluator.EvaluateAndPromoteAsync();

        scorecard.Should().NotBeNull();
        scorecard!.SelectedModel.Should().Be("m2");

        // m1 has AllFieldsExtracted = false -> must still fail even with SkipAuthenticityCheck = true
        scorecard.Candidates[0].AllAuthenticAndExtracted.Should().BeFalse();
        scorecard.Candidates[0].Passed.Should().BeFalse();

        // m2 has IsAuthentic = false, AllFieldsExtracted = true -> passes gate, while preserving raw IsAuthentic = false
        scorecard.Candidates[1].Cases[0].IsAuthentic.Should().BeFalse();
        scorecard.Candidates[1].Cases[0].AllFieldsExtracted.Should().BeTrue();
        scorecard.Candidates[1].AllAuthenticAndExtracted.Should().BeTrue();
        scorecard.Candidates[1].FieldAccuracy.Should().Be(1.0);
        scorecard.Candidates[1].Passed.Should().BeTrue();
    }

    [Fact]
    public async Task EvaluateAndPromoteAsync_WithoutSkipAuthenticityCheck_FailsWhenIsAuthenticFalse()
    {
        await WriteGoldenSetAsync();

        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(BuildGeminiEnvelope(new CadernetaPredialResponse
            {
                IsAuthentic = false,
                ImageQuality = "good",
                AllFieldsExtracted = true,
                MatrixArticle = "1234",
                PropertyFraction = "A",
                ParishConcelho = "Lisboa"
            })));

        var options = CreateOptions("m1");
        var selector = CreateSelector(options);
        var evaluator = new GeminiModelEvaluationService(
            new HttpClient(handler),
            options,
            selector,
            NullLogger<GeminiModelEvaluationService>.Instance);

        var scorecard = await evaluator.EvaluateAndPromoteAsync();

        scorecard.Should().NotBeNull();
        scorecard!.SelectedModel.Should().BeNull();
        scorecard.Candidates[0].AllAuthenticAndExtracted.Should().BeFalse();
        scorecard.Candidates[0].Passed.Should().BeFalse();
    }

    [Fact]
    public void GoldenSetManifest_DeserializesOptionalSkipAuthenticityCheck_WithFalseDefault()
    {
        var json = """
        {
          "cases": [
            {
              "id": "default-case",
              "docType": "recibo",
              "files": ["payslip.pdf"],
              "expectedFields": {}
            },
            {
              "id": "specimen-case",
              "docType": "cartao-cidadao",
              "files": ["cc-2024/cc-2024-front.jpg", "cc-2024/cc-2024-back.jpg"],
              "skipAuthenticityCheck": true,
              "expectedFields": {}
            }
          ]
        }
        """;

        var manifest = JsonSerializer.Deserialize<GoldenSetManifest>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        manifest.Should().NotBeNull();
        manifest!.Cases.Should().HaveCount(2);
        manifest.Cases[0].SkipAuthenticityCheck.Should().BeFalse();
        manifest.Cases[1].SkipAuthenticityCheck.Should().BeTrue();
    }

    private async Task WriteGoldenSetAsync()
    {
        var samplePath = Path.Combine(_goldenSetDir, "caderneta-01.pdf");
        await File.WriteAllBytesAsync(samplePath, Encoding.UTF8.GetBytes("%PDF-1.4 dummy"));

        var manifest = new
        {
            cases = new[]
            {
                new
                {
                    id = "caderneta-01",
                    docType = "caderneta",
                    files = new[] { "caderneta-01.pdf" },
                    expectedFields = new
                    {
                        matrixArticle = "1234",
                        propertyFraction = "A",
                        parishConcelho = "Lisboa"
                    }
                }
            }
        };

        await File.WriteAllTextAsync(
            Path.Combine(_goldenSetDir, "manifest.json"),
            JsonSerializer.Serialize(manifest));
    }

    private IOptions<GeminiOptions> CreateOptions(params string[] candidates)
        => Options.Create(new GeminiOptions
        {
            ApiKey = "test-api-key",
            ModelCandidates = candidates.ToList(),
            StateFilePath = _stateFilePath,
            GoldenSet = new GeminiGoldenSetOptions
            {
                FolderPath = _goldenSetDir,
                MinFieldAccuracy = 0.9,
                RequireAllSchemaValid = true
            }
        });

    private static GeminiModelSelector CreateSelector(IOptions<GeminiOptions> options)
    {
        var store = new FileModelStateStore(options, NullLogger<FileModelStateStore>.Instance);
        return new GeminiModelSelector(options, store, NullLogger<GeminiModelSelector>.Instance);
    }

    private static HttpResponseMessage BuildGeminiEnvelope<T>(T payload)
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
