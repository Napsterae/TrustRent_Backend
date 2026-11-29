using System.Text.Json;

namespace TrustRent.Shared.Models.Gemini;

public sealed class GeminiModelState
{
    public string? ActiveModel { get; set; }
    public bool ManualOverride { get; set; }
    public DateTimeOffset? ManualOverrideAtUtc { get; set; }
    public List<string>? PersistedCandidates { get; set; }
    public DateTimeOffset? UpdatedAtUtc { get; set; }
    public GeminiEvaluationScorecard? LastEvaluation { get; set; }
    public List<GeminiModelFailureEvent> RecentFailures { get; set; } = new();
}

public sealed class GeminiModelFailureEvent
{
    public DateTimeOffset TimestampUtc { get; set; }
    public string Model { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string? PromotedReplacement { get; set; }
}

public sealed class GeminiEvaluationScorecard
{
    public DateTimeOffset EvaluatedAtUtc { get; set; }
    public string? SelectedModel { get; set; }
    public double MinFieldAccuracyThreshold { get; set; }
    public bool RequireAllSchemaValid { get; set; }
    public int TotalCases { get; set; }
    public List<GeminiCandidateEvaluationResult> Candidates { get; set; } = new();
}

public sealed class GeminiCandidateEvaluationResult
{
    public string Model { get; set; } = string.Empty;
    public int CostRank { get; set; }
    public bool Passed { get; set; }
    public bool AllSchemaValid { get; set; }
    public bool AllAuthenticAndExtracted { get; set; }
    public double FieldAccuracy { get; set; }
    public int MatchedFields { get; set; }
    public int TotalExpectedFields { get; set; }
    public List<GeminiCaseEvaluationResult> Cases { get; set; } = new();
}

public sealed class GeminiCaseEvaluationResult
{
    public string CaseId { get; set; } = string.Empty;
    public string DocType { get; set; } = string.Empty;
    public bool SchemaValid { get; set; }
    public bool IsAuthentic { get; set; }
    public bool AllFieldsExtracted { get; set; }
    public int MatchedFields { get; set; }
    public int TotalExpectedFields { get; set; }
    public string? Error { get; set; }
}

public sealed record GeminiModelStatusSnapshot(
    string ActiveModel,
    IReadOnlyList<string> Candidates,
    IReadOnlyList<string> ConfigDefaultCandidates,
    IReadOnlyList<string>? PersistedCandidates,
    bool ManualOverride,
    DateTimeOffset? ManualOverrideAtUtc,
    DateTimeOffset? UpdatedAtUtc,
    GeminiEvaluationScorecard? LastEvaluation,
    IReadOnlyList<GeminiModelFailureEvent> RecentFailures);

public sealed class GoldenSetManifest
{
    public List<GoldenSetCase> Cases { get; set; } = new();
}

public sealed class GoldenSetCase
{
    public string? Id { get; set; }
    public string DocType { get; set; } = string.Empty;
    public string? File { get; set; }
    public List<string>? Files { get; set; }
    public bool SkipAuthenticityCheck { get; set; }
    public Dictionary<string, JsonElement> ExpectedFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> GetRelativeFiles()
    {
        if (Files is { Count: > 0 })
            return Files.Where(f => !string.IsNullOrWhiteSpace(f)).ToList();

        if (!string.IsNullOrWhiteSpace(File))
            return new[] { File };

        return Array.Empty<string>();
    }
}
