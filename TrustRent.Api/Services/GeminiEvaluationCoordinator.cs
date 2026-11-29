using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Api.Services;

public interface IGeminiEvaluationCoordinator
{
    bool IsRunning { get; }
    GeminiEvaluationTriggerResult TriggerEvaluation();
}

public sealed record GeminiEvaluationTriggerResult(bool Started, bool IsRunning);

public sealed class GeminiEvaluationCoordinator : IGeminiEvaluationCoordinator
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<GeminiEvaluationCoordinator> _logger;
    private int _running;

    public GeminiEvaluationCoordinator(
        IServiceScopeFactory scopeFactory,
        IHostApplicationLifetime lifetime,
        ILogger<GeminiEvaluationCoordinator> logger)
    {
        _scopeFactory = scopeFactory;
        _lifetime = lifetime;
        _logger = logger;
    }

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    public GeminiEvaluationTriggerResult TriggerEvaluation()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return new GeminiEvaluationTriggerResult(Started: false, IsRunning: true);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var evaluator = scope.ServiceProvider.GetRequiredService<IGeminiModelEvaluationService>();
                await evaluator.EvaluateAndPromoteAsync(_lifetime.ApplicationStopping);
            }
            catch (OperationCanceledException) when (_lifetime.ApplicationStopping.IsCancellationRequested)
            {
                _logger.LogInformation("Avaliação golden-set cancelada por encerramento da aplicação.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro inesperado na execução em segundo plano da avaliação golden-set Gemini.");
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        });

        return new GeminiEvaluationTriggerResult(Started: true, IsRunning: true);
    }
}
