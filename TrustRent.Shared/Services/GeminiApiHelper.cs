using System.Net;
using System.Text;
using System.Text.Json;

namespace TrustRent.Shared.Services;

public static class GeminiApiHelper
{
    public static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static string GetMimeType(string fileName)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        return extension switch
        {
            ".pdf" => "application/pdf",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            _ => "application/octet-stream"
        };
    }

    public static async Task<string> BuildRequestJsonAsync(
        IReadOnlyList<(Stream Stream, string FileName)> files,
        string prompt,
        CancellationToken cancellationToken = default)
    {
        var parts = new List<object>(files.Count + 1);

        foreach (var (stream, fileName) in files)
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, cancellationToken);
            var base64 = Convert.ToBase64String(ms.ToArray());

            parts.Add(new
            {
                inline_data = new
                {
                    mime_type = GetMimeType(fileName),
                    data = base64
                }
            });
        }

        parts.Add(new { text = prompt });

        var requestBody = new
        {
            contents = new[]
            {
                new { parts }
            },
            generationConfig = new
            {
                response_mime_type = "application/json",
                temperature = 0.1
            }
        };

        return JsonSerializer.Serialize(requestBody);
    }

    public static string BuildGenerateContentUrl(string baseUrl, string model, string apiKey)
    {
        var normalizedBase = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://generativelanguage.googleapis.com"
            : baseUrl.TrimEnd('/');

        return $"{normalizedBase}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey)}";
    }

    public static string BuildListModelsUrl(string baseUrl, string apiKey, string? pageToken = null)
    {
        var normalizedBase = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://generativelanguage.googleapis.com"
            : baseUrl.TrimEnd('/');

        var url = $"{normalizedBase}/v1beta/models?key={Uri.EscapeDataString(apiKey)}";
        if (!string.IsNullOrWhiteSpace(pageToken))
            url += $"&pageToken={Uri.EscapeDataString(pageToken)}";

        return url;
    }

    public static StringContent CreateJsonContent(string json)
        => new(json, Encoding.UTF8, "application/json");

    public static string? TryExtractErrorMessage(string errorBody)
    {
        if (string.IsNullOrWhiteSpace(errorBody))
            return null;

        try
        {
            using var errDoc = JsonDocument.Parse(errorBody);
            if (errDoc.RootElement.TryGetProperty("error", out var errorEl) &&
                errorEl.TryGetProperty("message", out var msgEl))
            {
                return msgEl.GetString();
            }
        }
        catch
        {
            // Ignore malformed error payloads
        }

        return null;
    }

    public static bool IsModelLevelFailure(HttpStatusCode statusCode, string? geminiErrorMessage)
        => statusCode == HttpStatusCode.NotFound
           || (!string.IsNullOrWhiteSpace(geminiErrorMessage)
               && geminiErrorMessage.Contains("not found", StringComparison.OrdinalIgnoreCase));

    public static bool IsTransientStatusCode(HttpStatusCode statusCode)
        => statusCode == HttpStatusCode.TooManyRequests || (int)statusCode >= 500;

    public static (bool HasCandidates, string? Text) ExtractCandidateText(string responseJson)
    {
        using var doc = JsonDocument.Parse(responseJson);
        var root = doc.RootElement;

        if (!root.TryGetProperty("candidates", out var candidates) ||
            candidates.ValueKind != JsonValueKind.Array ||
            candidates.GetArrayLength() == 0)
        {
            return (false, null);
        }

        var firstCandidate = candidates[0];
        if (!firstCandidate.TryGetProperty("content", out var content) ||
            !content.TryGetProperty("parts", out var parts) ||
            parts.ValueKind != JsonValueKind.Array ||
            parts.GetArrayLength() == 0)
        {
            return (true, null);
        }

        if (!parts[0].TryGetProperty("text", out var textProp) || textProp.ValueKind != JsonValueKind.String)
            return (true, null);

        return (true, textProp.GetString());
    }
}
