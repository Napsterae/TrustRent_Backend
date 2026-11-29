using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustRent.Shared.Configuration;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models.DocumentExtraction;
using TrustRent.Shared.Models.Gemini;

namespace TrustRent.Shared.Services;

public sealed class GeminiModelEvaluationService : IGeminiModelEvaluationService
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions CamelCaseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _httpClient;
    private readonly GeminiOptions _options;
    private readonly IGeminiModelSelector _modelSelector;
    private readonly ILogger<GeminiModelEvaluationService> _logger;

    public GeminiModelEvaluationService(
        HttpClient httpClient,
        IOptions<GeminiOptions> options,
        IGeminiModelSelector modelSelector,
        ILogger<GeminiModelEvaluationService> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _modelSelector = modelSelector;
        _logger = logger;
    }

    public async Task<GeminiEvaluationScorecard?> EvaluateAndPromoteAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            _logger.LogWarning("Gemini:ApiKey não configurada; avaliação golden-set ignorada.");
            return null;
        }

        var folderConfig = string.IsNullOrWhiteSpace(_options.GoldenSet.FolderPath)
            ? "./golden-set"
            : _options.GoldenSet.FolderPath;
        var folderPath = Path.GetFullPath(folderConfig);

        if (!Directory.Exists(folderPath))
        {
            _logger.LogWarning("Pasta de golden-set não encontrada em {FolderPath}. Avaliação ignorada.", folderPath);
            return null;
        }

        var manifestPath = Path.Combine(folderPath, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            _logger.LogWarning("Manifesto de golden-set não encontrado em {ManifestPath}. Avaliação ignorada.", manifestPath);
            return null;
        }

        var cases = await LoadManifestCasesAsync(manifestPath, cancellationToken);
        if (cases is null || cases.Count == 0)
        {
            _logger.LogWarning("Manifesto de golden-set vazio ou inválido em {ManifestPath}. Avaliação ignorada.", manifestPath);
            return null;
        }

        var preparedCases = await PrepareCasesAsync(folderPath, cases, cancellationToken);
        var candidates = _modelSelector.Candidates;
        var candidateResults = new List<GeminiCandidateEvaluationResult>(candidates.Count);

        for (var rank = 0; rank < candidates.Count; rank++)
        {
            var model = candidates[rank];
            var caseResults = new List<GeminiCaseEvaluationResult>(preparedCases.Count);
            var allSchemaValid = true;
            var allAuthenticAndExtracted = true;
            var totalExpected = 0;
            var totalMatched = 0;

            foreach (var prepared in preparedCases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var caseResult = await EvaluateCaseAsync(model, prepared, cancellationToken);
                caseResults.Add(caseResult);

                allSchemaValid &= caseResult.SchemaValid;
                allAuthenticAndExtracted &= (prepared.SkipAuthenticityCheck || caseResult.IsAuthentic)
                                            && caseResult.AllFieldsExtracted;
                totalExpected += caseResult.TotalExpectedFields;
                totalMatched += caseResult.MatchedFields;
            }

            var fieldAccuracy = totalExpected > 0
                ? (double)totalMatched / totalExpected
                : (allSchemaValid && allAuthenticAndExtracted ? 1.0 : 0.0);

            var passed = (!_options.GoldenSet.RequireAllSchemaValid || allSchemaValid)
                         && allAuthenticAndExtracted
                         && fieldAccuracy >= _options.GoldenSet.MinFieldAccuracy;

            candidateResults.Add(new GeminiCandidateEvaluationResult
            {
                Model = model,
                CostRank = rank,
                Passed = passed,
                AllSchemaValid = allSchemaValid,
                AllAuthenticAndExtracted = allAuthenticAndExtracted,
                FieldAccuracy = Math.Round(fieldAccuracy, 4),
                MatchedFields = totalMatched,
                TotalExpectedFields = totalExpected,
                Cases = caseResults
            });
        }

        var selectedModel = candidateResults.FirstOrDefault(c => c.Passed)?.Model;

        var scorecard = new GeminiEvaluationScorecard
        {
            EvaluatedAtUtc = DateTimeOffset.UtcNow,
            SelectedModel = selectedModel,
            MinFieldAccuracyThreshold = _options.GoldenSet.MinFieldAccuracy,
            RequireAllSchemaValid = _options.GoldenSet.RequireAllSchemaValid,
            TotalCases = preparedCases.Count,
            Candidates = candidateResults
        };

        LogScorecard(scorecard);
        _modelSelector.RecordEvaluation(scorecard);

        if (!string.IsNullOrWhiteSpace(selectedModel))
        {
            _modelSelector.Promote(selectedModel);
        }
        else
        {
            _logger.LogWarning(
                "Nenhum modelo candidato passou os critérios da avaliação golden-set (MinFieldAccuracy={Threshold}, RequireAllSchemaValid={RequireSchema}). Modelo ativo mantém-se em '{ActiveModel}'.",
                _options.GoldenSet.MinFieldAccuracy,
                _options.GoldenSet.RequireAllSchemaValid,
                _modelSelector.ActiveModel);
        }

        return scorecard;
    }

    private async Task<List<GoldenSetCase>?> LoadManifestCasesAsync(string manifestPath, CancellationToken cancellationToken)
    {
        try
        {
            var json = await File.ReadAllTextAsync(manifestPath, cancellationToken);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                return JsonSerializer.Deserialize<List<GoldenSetCase>>(json, ManifestJsonOptions);
            }

            var manifest = JsonSerializer.Deserialize<GoldenSetManifest>(json, ManifestJsonOptions);
            return manifest?.Cases;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Erro ao ler manifesto de golden-set em {ManifestPath}.", manifestPath);
            return null;
        }
    }

    private static async Task<List<PreparedGoldenCase>> PrepareCasesAsync(
        string folderFullPath,
        IReadOnlyList<GoldenSetCase> rawCases,
        CancellationToken cancellationToken)
    {
        var prepared = new List<PreparedGoldenCase>(rawCases.Count);
        var normalizedFolder = folderFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                               + Path.DirectorySeparatorChar;

        for (var i = 0; i < rawCases.Count; i++)
        {
            var raw = rawCases[i];
            var caseId = string.IsNullOrWhiteSpace(raw.Id) ? $"case-{i + 1}" : raw.Id.Trim();
            var expectedFields = raw.ExpectedFields ?? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

            Type dtoType;
            string prompt;
            try
            {
                prompt = DocumentPrompts.GetPromptForDocType(raw.DocType);
                dtoType = ResolveDtoType(raw.DocType);
            }
            catch (Exception ex)
            {
                prepared.Add(new PreparedGoldenCase(caseId, raw.DocType, null, null, null, expectedFields, ex.Message, raw.SkipAuthenticityCheck));
                continue;
            }

            var relFiles = raw.GetRelativeFiles();
            if (relFiles.Count == 0)
            {
                prepared.Add(new PreparedGoldenCase(caseId, raw.DocType, dtoType, prompt, null, expectedFields, "Caso sem ficheiros definidos.", raw.SkipAuthenticityCheck));
                continue;
            }

            var loadedFiles = new List<(byte[] Bytes, string FileName)>(relFiles.Count);
            string? fileError = null;

            foreach (var relFile in relFiles)
            {
                var combined = Path.GetFullPath(Path.Combine(folderFullPath, relFile));
                if (!combined.StartsWith(normalizedFolder, StringComparison.OrdinalIgnoreCase))
                {
                    fileError = $"Caminho inválido fora da pasta golden-set: {relFile}";
                    break;
                }

                if (!File.Exists(combined))
                {
                    fileError = $"Ficheiro não encontrado: {relFile}";
                    break;
                }

                var bytes = await File.ReadAllBytesAsync(combined, cancellationToken);
                loadedFiles.Add((bytes, Path.GetFileName(combined)));
            }

            prepared.Add(new PreparedGoldenCase(caseId, raw.DocType, dtoType, prompt, loadedFiles, expectedFields, fileError, raw.SkipAuthenticityCheck));
        }

        return prepared;
    }

    private async Task<GeminiCaseEvaluationResult> EvaluateCaseAsync(
        string model,
        PreparedGoldenCase prepared,
        CancellationToken cancellationToken)
    {
        var expectedCount = prepared.ExpectedFields.Count;
        if (prepared.PrepError is not null || prepared.DtoType is null || prepared.Prompt is null || prepared.Files is null)
        {
            return new GeminiCaseEvaluationResult
            {
                CaseId = prepared.CaseId,
                DocType = prepared.DocType,
                SchemaValid = false,
                IsAuthentic = false,
                AllFieldsExtracted = false,
                MatchedFields = 0,
                TotalExpectedFields = expectedCount,
                Error = prepared.PrepError ?? "Caso inválido."
            };
        }

        var streamFiles = new List<(Stream Stream, string FileName)>(prepared.Files.Count);
        foreach (var (bytes, fileName) in prepared.Files)
        {
            streamFiles.Add((new MemoryStream(bytes, writable: false), fileName));
        }

        string requestJson;
        try
        {
            requestJson = await GeminiApiHelper.BuildRequestJsonAsync(streamFiles, prepared.Prompt, cancellationToken);
        }
        finally
        {
            foreach (var (stream, _) in streamFiles)
                await stream.DisposeAsync();
        }

        var url = GeminiApiHelper.BuildGenerateContentUrl(_options.BaseUrl, model, _options.ApiKey);

        try
        {
            using var content = GeminiApiHelper.CreateJsonContent(requestJson);
            using var response = await _httpClient.PostAsync(url, content, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                var msg = GeminiApiHelper.TryExtractErrorMessage(errorBody);
                return FailedCase(prepared, $"HTTP {(int)response.StatusCode}: {msg ?? response.ReasonPhrase}");
            }

            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
            var (hasCandidates, textContent) = GeminiApiHelper.ExtractCandidateText(responseJson);
            if (!hasCandidates || string.IsNullOrWhiteSpace(textContent))
            {
                return FailedCase(prepared, "Resposta vazia ou sem candidatos.");
            }

            var deserialized = JsonSerializer.Deserialize(textContent, prepared.DtoType, GeminiApiHelper.ResponseJsonOptions);
            if (deserialized is not GeminiDocumentResponse docResponse)
            {
                return FailedCase(prepared, "Falha ao desserializar resposta para o DTO esperado.");
            }

            var serializedActual = JsonSerializer.SerializeToElement(deserialized, prepared.DtoType, CamelCaseJsonOptions);
            var matched = CountMatchedFields(serializedActual, prepared.ExpectedFields);

            return new GeminiCaseEvaluationResult
            {
                CaseId = prepared.CaseId,
                DocType = prepared.DocType,
                SchemaValid = true,
                IsAuthentic = docResponse.IsAuthentic,
                AllFieldsExtracted = docResponse.AllFieldsExtracted,
                MatchedFields = matched,
                TotalExpectedFields = expectedCount
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return FailedCase(prepared, ex.Message);
        }
    }

    private static GeminiCaseEvaluationResult FailedCase(PreparedGoldenCase prepared, string error) => new()
    {
        CaseId = prepared.CaseId,
        DocType = prepared.DocType,
        SchemaValid = false,
        IsAuthentic = false,
        AllFieldsExtracted = false,
        MatchedFields = 0,
        TotalExpectedFields = prepared.ExpectedFields.Count,
        Error = error
    };

    private static int CountMatchedFields(
        JsonElement actualObject,
        IReadOnlyDictionary<string, JsonElement> expectedFields)
    {
        if (actualObject.ValueKind != JsonValueKind.Object)
            return 0;

        var actualProps = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in actualObject.EnumerateObject())
        {
            actualProps[prop.Name] = prop.Value;
        }

        var matched = 0;
        foreach (var (key, expectedValue) in expectedFields)
        {
            if (actualProps.TryGetValue(key, out var actualValue) && JsonValuesMatch(actualValue, expectedValue))
                matched++;
        }

        return matched;
    }

    private static bool JsonValuesMatch(JsonElement actual, JsonElement expected)
    {
        if (actual.ValueKind == JsonValueKind.Null && expected.ValueKind == JsonValueKind.Null)
            return true;

        if (actual.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
            expected.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return false;

        if (actual.ValueKind == JsonValueKind.Array && expected.ValueKind == JsonValueKind.Array)
        {
            var actualItems = actual.EnumerateArray().ToList();
            var expectedItems = expected.EnumerateArray().ToList();
            if (actualItems.Count != expectedItems.Count)
                return false;

            for (var i = 0; i < actualItems.Count; i++)
            {
                if (!JsonValuesMatch(actualItems[i], expectedItems[i]))
                    return false;
            }

            return true;
        }

        if ((actual.ValueKind == JsonValueKind.Number || expected.ValueKind == JsonValueKind.Number) &&
            TryGetDecimal(actual, out var actualNum) &&
            TryGetDecimal(expected, out var expectedNum))
        {
            return actualNum == expectedNum;
        }

        if ((actual.ValueKind is JsonValueKind.True or JsonValueKind.False ||
             expected.ValueKind is JsonValueKind.True or JsonValueKind.False) &&
            TryGetBool(actual, out var actualBool) &&
            TryGetBool(expected, out var expectedBool))
        {
            return actualBool == expectedBool;
        }

        var actualStr = ElementToComparableString(actual);
        var expectedStr = ElementToComparableString(expected);
        return string.Equals(actualStr?.Trim(), expectedStr?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetDecimal(JsonElement element, out decimal value)
    {
        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetDecimal(out value);

        if (element.ValueKind == JsonValueKind.String)
            return decimal.TryParse(element.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out value);

        value = 0;
        return false;
    }

    private static bool TryGetBool(JsonElement element, out bool value)
    {
        if (element.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }

        if (element.ValueKind == JsonValueKind.False)
        {
            value = false;
            return true;
        }

        if (element.ValueKind == JsonValueKind.String)
            return bool.TryParse(element.GetString(), out value);

        value = false;
        return false;
    }

    private static string? ElementToComparableString(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => element.GetRawText(),
        _ => element.GetRawText()
    };

    private static Type ResolveDtoType(string docType) => docType switch
    {
        "caderneta" => typeof(CadernetaPredialResponse),
        "certificado" => typeof(CertificadoEnergeticoResponse),
        "modelo2" => typeof(RegistoAtResponse),
        "certidao" => typeof(CertidaoPermanenteResponse),
        "licenca" => typeof(LicencaUtilizacaoResponse),
        "recibo" => typeof(ReciboVencimentoResponse),
        "declaracao-empregador" => typeof(DeclaracaoEntidadeEmpregadoraResponse),
        "declaracao-atividade" => typeof(DeclaracaoInicioAtividadeResponse),
        "recibo-verde" => typeof(ReciboVerdeResponse),
        "comprovativo-morada" => typeof(AddressProofResponse),
        "cartao-cidadao" => typeof(CartaoCidadaoResponse),
        _ => throw new ArgumentException($"Tipo de documento desconhecido: {docType}")
    };

    private void LogScorecard(GeminiEvaluationScorecard scorecard)
    {
        var summary = string.Join(
            "; ",
            scorecard.Candidates.Select(c =>
                $"{c.Model}[rank={c.CostRank}, passed={c.Passed}, schemaValid={c.AllSchemaValid}, authenticAndComplete={c.AllAuthenticAndExtracted}, accuracy={c.FieldAccuracy:P1} ({c.MatchedFields}/{c.TotalExpectedFields})]"));

        _logger.LogInformation(
            "Avaliação golden-set Gemini concluída ({TotalCases} casos). Selecionado: {SelectedModel}. Scorecard: {Scorecard}",
            scorecard.TotalCases,
            scorecard.SelectedModel ?? "nenhum",
            summary);
    }

    private sealed record PreparedGoldenCase(
        string CaseId,
        string DocType,
        Type? DtoType,
        string? Prompt,
        IReadOnlyList<(byte[] Bytes, string FileName)>? Files,
        IReadOnlyDictionary<string, JsonElement> ExpectedFields,
        string? PrepError,
        bool SkipAuthenticityCheck);
}
