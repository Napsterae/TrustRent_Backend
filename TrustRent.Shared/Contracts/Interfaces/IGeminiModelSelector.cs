using TrustRent.Shared.Models.Gemini;

namespace TrustRent.Shared.Contracts.Interfaces;

public interface IGeminiModelSelector
{
    string ActiveModel { get; }
    bool IsManualOverride { get; }
    IReadOnlyList<string> Candidates { get; }
    IReadOnlyList<string> GetFallbackOrder();
    string ReportModelFailure(string model, string reason);
    void Promote(string model);
    void Promote(string model, bool manualOverride);
    void UpdateCandidates(IReadOnlyList<string> models);
    void RecordEvaluation(GeminiEvaluationScorecard scorecard);
    GeminiModelStatusSnapshot GetStatus();
}
