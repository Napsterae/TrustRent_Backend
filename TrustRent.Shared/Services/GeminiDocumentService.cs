using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustRent.Shared.Configuration;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Shared.Services;

public class GeminiDocumentService : IGeminiDocumentService
{
    private const int MaxTransientAttempts = 2;
    private static readonly TimeSpan TransientRetryDelay = TimeSpan.FromMilliseconds(200);

    private readonly HttpClient _httpClient;
    private readonly GeminiOptions _options;
    private readonly IGeminiModelSelector _modelSelector;
    private readonly ILogger<GeminiDocumentService> _logger;

    public GeminiDocumentService(
        HttpClient httpClient,
        IOptions<GeminiOptions> options,
        IGeminiModelSelector modelSelector,
        ILogger<GeminiDocumentService> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _modelSelector = modelSelector;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
            throw new InvalidOperationException("Gemini:ApiKey não está configurada.");
    }

    public async Task<T> ExtractDocumentAsync<T>(Stream fileStream, string fileName, string prompt)
        where T : class
    {
        return await ExtractDocumentAsync<T>(
            new List<(Stream Stream, string FileName)> { (fileStream, fileName) },
            prompt);
    }

    public async Task<T> ExtractDocumentAsync<T>(IReadOnlyList<(Stream Stream, string FileName)> files, string prompt)
        where T : class
    {
        var requestJson = await GeminiApiHelper.BuildRequestJsonAsync(files, prompt);
        var candidates = _modelSelector.GetFallbackOrder();
        Exception? lastException = null;

        foreach (var model in candidates)
        {
            var url = GeminiApiHelper.BuildGenerateContentUrl(_options.BaseUrl, model, _options.ApiKey);

            for (var attempt = 1; attempt <= MaxTransientAttempts; attempt++)
            {
                HttpResponseMessage response;
                try
                {
                    using var content = GeminiApiHelper.CreateJsonContent(requestJson);
                    response = await _httpClient.PostAsync(url, content);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Erro ao comunicar com a API do Gemini (modelo '{Model}', tentativa {Attempt}/{MaxAttempts}).", model, attempt, MaxTransientAttempts);
                    lastException = new Exception("Erro de ligação à API de Inteligência Artificial. Tenta novamente.");

                    if (attempt < MaxTransientAttempts)
                    {
                        await Task.Delay(TransientRetryDelay);
                        continue;
                    }

                    break;
                }

                using (response)
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        var errorBody = await response.Content.ReadAsStringAsync();
                        _logger.LogError(
                            "Gemini API error {StatusCode} para modelo '{Model}' (tentativa {Attempt}/{MaxAttempts}): {Body}",
                            response.StatusCode,
                            model,
                            attempt,
                            MaxTransientAttempts,
                            errorBody);

                        var geminiMsg = GeminiApiHelper.TryExtractErrorMessage(errorBody);

                        if (GeminiApiHelper.IsModelLevelFailure(response.StatusCode, geminiMsg))
                        {
                            var reason = $"HTTP {(int)response.StatusCode}: {geminiMsg ?? "model not found"}";
                            _modelSelector.ReportModelFailure(model, reason);
                            lastException = new Exception($"O modelo de IA '{model}' não foi encontrado ou não é suportado.");
                            break;
                        }

                        if (!string.IsNullOrEmpty(geminiMsg) &&
                            geminiMsg.Contains("API key", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new Exception("Erro de autenticação com a API de IA. Verifica a ApiKey.");
                        }

                        if (GeminiApiHelper.IsTransientStatusCode(response.StatusCode))
                        {
                            lastException = new Exception("Erro ao processar o documento com IA.");
                            if (attempt < MaxTransientAttempts)
                            {
                                await Task.Delay(TransientRetryDelay);
                                continue;
                            }

                            break;
                        }

                        throw new Exception("Erro ao processar o documento com IA.");
                    }

                    var responseJson = await response.Content.ReadAsStringAsync();
                    var (hasCandidates, textContent) = GeminiApiHelper.ExtractCandidateText(responseJson);

                    if (!hasCandidates)
                    {
                        _logger.LogWarning("Gemini ({Model}) retornou resposta sem candidatos: {Response}", model, responseJson);
                        _modelSelector.ReportModelFailure(model, "Resposta sem candidatos.");
                        lastException = new Exception("Não foi possível processar o documento. Tenta novamente.");
                        break;
                    }

                    if (string.IsNullOrEmpty(textContent))
                    {
                        _logger.LogWarning("Gemini ({Model}) retornou texto vazio.", model);
                        _modelSelector.ReportModelFailure(model, "Resposta com texto vazio.");
                        lastException = new Exception("Não foi possível ler o documento. Tenta com uma foto mais nítida ou com o PDF original.");
                        break;
                    }

                    var result = JsonSerializer.Deserialize<T>(textContent, GeminiApiHelper.ResponseJsonOptions);
                    return result ?? throw new Exception("Erro ao interpretar a resposta da IA.");
                }
            }
        }

        throw lastException ?? new Exception("Erro ao processar o documento com IA.");
    }
}
