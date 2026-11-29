using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustRent.Shared.Configuration;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models.Gemini;

namespace TrustRent.Shared.Services;

public sealed class FileModelStateStore : IModelStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly ILogger<FileModelStateStore> _logger;

    public FileModelStateStore(IOptions<GeminiOptions> options, ILogger<FileModelStateStore> logger)
        : this(options.Value.StateFilePath, logger)
    {
    }

    public FileModelStateStore(string filePath, ILogger<FileModelStateStore> logger)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? "./storage/gemini-model-state.json"
            : filePath.Trim();
        _logger = logger;
    }

    public GeminiModelState? Load()
    {
        var fullPath = Path.GetFullPath(_filePath);
        if (!File.Exists(fullPath))
            return null;

        try
        {
            var json = File.ReadAllText(fullPath);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            return JsonSerializer.Deserialize<GeminiModelState>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao carregar estado do seletor de modelos Gemini em {Path}.", fullPath);
            return null;
        }
    }

    public void Save(GeminiModelState state)
    {
        var fullPath = Path.GetFullPath(_filePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(state, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* best-effort cleanup */ }
            }
        }
    }
}
