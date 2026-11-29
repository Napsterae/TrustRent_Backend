using System.Text.Json;
using Microsoft.Extensions.Options;
using TrustRent.Shared.Configuration;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Services;

namespace TrustRent.Api.Services;

public sealed class GeminiModelWatchdog : BackgroundService
{
    private const int MaxListModelsPages = 20;
    private const string PlaceholderApiKey = "COLOCA_A_TUA_API_KEY_GEMINI_AQUI";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IGeminiModelSelector _modelSelector;
    private readonly GeminiOptions _options;
    private readonly ILogger<GeminiModelWatchdog> _logger;

    public GeminiModelWatchdog(
        IServiceScopeFactory scopeFactory,
        IHttpClientFactory httpClientFactory,
        IGeminiModelSelector modelSelector,
        IOptions<GeminiOptions> options,
        ILogger<GeminiModelWatchdog> logger)
    {
        _scopeFactory = scopeFactory;
        _httpClientFactory = httpClientFactory;
        _modelSelector = modelSelector;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Watchdog.Enabled)
        {
            _logger.LogInformation("GeminiModelWatchdog está desativado por configuração.");
            return;
        }

        var checkInterval = TimeSpan.FromHours(Math.Max(1, _options.Watchdog.CheckIntervalHours));
        using var timer = new PeriodicTimer(checkInterval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCheckCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro inesperado no ciclo do GeminiModelWatchdog.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task RunCheckCycleAsync(CancellationToken cancellationToken)
    {
        if (!_options.Watchdog.Enabled)
            return;

        if (string.IsNullOrWhiteSpace(_options.ApiKey) ||
            string.Equals(_options.ApiKey, PlaceholderApiKey, StringComparison.Ordinal))
        {
            _logger.LogDebug("Gemini:ApiKey não configurada com chave real; verificação do watchdog ignorada.");
            return;
        }

        var activeModel = _modelSelector.ActiveModel;
        var checkResult = await CheckActiveModelAvailableAsync(activeModel, cancellationToken);

        if (checkResult == ModelAvailability.MissingOrDeprecated)
        {
            _logger.LogCritical(
                "ALERTA DE DESCONTINUAÇÃO: O modelo Gemini ativo '{ActiveModel}' não consta na API ListModels ou foi descontinuado. A iniciar reavaliação.",
                activeModel);

            _modelSelector.ReportModelFailure(
                activeModel,
                "Modelo ausente ou descontinuado na verificação ListModels do watchdog.");

            await RunEvaluationAsync(cancellationToken);
            return;
        }

        if (_options.Watchdog.ScheduledEvaluationEnabled && IsScheduledEvaluationDue())
        {
            _logger.LogInformation("A executar reavaliação periódica agendada dos modelos Gemini.");
            await RunEvaluationAsync(cancellationToken);
        }
    }

    private bool IsScheduledEvaluationDue()
    {
        var lastEval = _modelSelector.GetStatus().LastEvaluation?.EvaluatedAtUtc;
        if (!lastEval.HasValue)
            return true;

        var evalInterval = TimeSpan.FromHours(Math.Max(1, _options.Watchdog.EvaluationIntervalHours));
        return DateTimeOffset.UtcNow - lastEval.Value >= evalInterval;
    }

    private async Task<Shared.Models.Gemini.GeminiEvaluationScorecard?> RunEvaluationAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var evaluator = scope.ServiceProvider.GetRequiredService<IGeminiModelEvaluationService>();
        return await evaluator.EvaluateAndPromoteAsync(cancellationToken);
    }

    private async Task<ModelAvailability> CheckActiveModelAvailableAsync(string activeModel, CancellationToken cancellationToken)
    {
        try
        {
            var client = _httpClientFactory.CreateClient();
            string? pageToken = null;
            var sawModelsList = false;

            for (var page = 0; page < MaxListModelsPages; page++)
            {
                var url = GeminiApiHelper.BuildListModelsUrl(_options.BaseUrl, _options.ApiKey, pageToken);
                using var response = await client.GetAsync(url, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "Watchdog ListModels retornou HTTP {StatusCode}; verificação adiada.",
                        response.StatusCode);
                    return ModelAvailability.Unknown;
                }

                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
                {
                    sawModelsList = true;
                    foreach (var modelEntry in models.EnumerateArray())
                    {
                        if (!modelEntry.TryGetProperty("name", out var nameProp))
                            continue;

                        var rawName = nameProp.GetString();
                        if (!MatchesModelName(rawName, activeModel))
                            continue;

                        return IsModelUsable(modelEntry)
                            ? ModelAvailability.Available
                            : ModelAvailability.MissingOrDeprecated;
                    }
                }

                pageToken = root.TryGetProperty("nextPageToken", out var tokenProp)
                    ? tokenProp.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(pageToken))
                    break;
            }

            return sawModelsList ? ModelAvailability.MissingOrDeprecated : ModelAvailability.Unknown;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao consultar ListModels do Gemini no watchdog.");
            return ModelAvailability.Unknown;
        }
    }

    private static bool MatchesModelName(string? apiModelName, string configuredModel)
    {
        if (string.IsNullOrWhiteSpace(apiModelName))
            return false;

        var trimmedApi = apiModelName.Trim();
        var trimmedConfigured = configuredModel.Trim();

        return string.Equals(trimmedApi, trimmedConfigured, StringComparison.OrdinalIgnoreCase)
               || string.Equals(trimmedApi, $"models/{trimmedConfigured}", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsModelUsable(JsonElement modelEntry)
    {
        if (modelEntry.TryGetProperty("state", out var stateProp) &&
            stateProp.ValueKind == JsonValueKind.String &&
            string.Equals(stateProp.GetString(), "DEPRECATED", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (modelEntry.TryGetProperty("supportedGenerationMethods", out var methodsProp) &&
            methodsProp.ValueKind == JsonValueKind.Array &&
            methodsProp.GetArrayLength() > 0)
        {
            var supportsGenerateContent = false;
            foreach (var method in methodsProp.EnumerateArray())
            {
                if (method.ValueKind == JsonValueKind.String &&
                    string.Equals(method.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase))
                {
                    supportsGenerateContent = true;
                    break;
                }
            }

            if (!supportsGenerateContent)
                return false;
        }

        return true;
    }

    private enum ModelAvailability
    {
        Available,
        MissingOrDeprecated,
        Unknown
    }
}
