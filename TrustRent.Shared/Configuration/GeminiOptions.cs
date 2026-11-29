namespace TrustRent.Shared.Configuration;

public sealed class GeminiOptions
{
    public const string SectionName = "Gemini";

    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = "gemini-2.0-flash";
    public List<string> ModelCandidates { get; set; } = new();
    public string StateFilePath { get; set; } = "./storage/gemini-model-state.json";
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com";
    public GeminiGoldenSetOptions GoldenSet { get; set; } = new();
    public GeminiWatchdogOptions Watchdog { get; set; } = new();

    /// <summary>
    /// Returns the ordered candidate list (cheapest-first).
    /// When ModelCandidates is absent or empty, falls back to the single Model setting for backward compatibility.
    /// </summary>
    public IReadOnlyList<string> GetEffectiveCandidates()
    {
        var candidates = ModelCandidates
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (candidates.Count > 0)
            return candidates;

        var fallback = string.IsNullOrWhiteSpace(Model) ? "gemini-2.0-flash" : Model.Trim();
        return new[] { fallback };
    }
}

public sealed class GeminiGoldenSetOptions
{
    public string FolderPath { get; set; } = "./golden-set";
    public double MinFieldAccuracy { get; set; } = 0.9;
    public bool RequireAllSchemaValid { get; set; } = true;
}

public sealed class GeminiWatchdogOptions
{
    public bool Enabled { get; set; } = true;
    public int CheckIntervalHours { get; set; } = 24;
    public bool ScheduledEvaluationEnabled { get; set; } = true;
    public int EvaluationIntervalHours { get; set; } = 168;
}
