using TrustRent.Shared.Models.Gemini;

namespace TrustRent.Shared.Contracts.Interfaces;

public interface IGeminiModelEvaluationService
{
    Task<GeminiEvaluationScorecard?> EvaluateAndPromoteAsync(CancellationToken cancellationToken = default);
}
