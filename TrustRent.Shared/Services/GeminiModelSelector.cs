using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustRent.Shared.Configuration;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models.Gemini;

namespace TrustRent.Shared.Services;

public sealed class GeminiModelSelector : IGeminiModelSelector
{
    private const int MaxRecentFailures = 50;

    private readonly object _lock = new();
    private readonly IReadOnlyList<string> _configDefaultCandidates;
    private readonly IModelStateStore _stateStore;
    private readonly ILogger<GeminiModelSelector> _logger;
    private readonly GeminiModelState _state;
    private List<string> _candidates;
    private string _activeModel;

    public GeminiModelSelector(
        IOptions<GeminiOptions> options,
        IModelStateStore stateStore,
        ILogger<GeminiModelSelector> logger)
    {
        _stateStore = stateStore;
        _logger = logger;
        _configDefaultCandidates = options.Value.GetEffectiveCandidates();

        _state = _stateStore.Load() ?? new GeminiModelState();
        _state.RecentFailures ??= new List<GeminiModelFailureEvent>();

        var persistedCandidates = NormalizeCandidates(_state.PersistedCandidates);
        if (persistedCandidates.Count > 0)
        {
            _candidates = persistedCandidates;
            _state.PersistedCandidates = persistedCandidates.ToList();
        }
        else
        {
            _candidates = _configDefaultCandidates.ToList();
            _state.PersistedCandidates = null;
        }

        var persistedActive = _state.ActiveModel?.Trim();
        if (_state.ManualOverride && !string.IsNullOrWhiteSpace(persistedActive))
        {
            _activeModel = CanonicalizeModel(persistedActive, _candidates);
        }
        else
        {
            if (_state.ManualOverride && string.IsNullOrWhiteSpace(persistedActive))
            {
                _state.ManualOverride = false;
                _state.ManualOverrideAtUtc = null;
            }

            var matched = string.IsNullOrWhiteSpace(persistedActive)
                ? null
                : _candidates.FirstOrDefault(c => string.Equals(c, persistedActive, StringComparison.OrdinalIgnoreCase));

            _activeModel = matched ?? _candidates[0];
        }

        _state.ActiveModel = _activeModel;
    }

    public string ActiveModel
    {
        get
        {
            lock (_lock)
            {
                return _activeModel;
            }
        }
    }

    public bool IsManualOverride
    {
        get
        {
            lock (_lock)
            {
                return _state.ManualOverride;
            }
        }
    }

    public IReadOnlyList<string> Candidates
    {
        get
        {
            lock (_lock)
            {
                return _candidates.ToList();
            }
        }
    }

    public IReadOnlyList<string> GetFallbackOrder()
    {
        lock (_lock)
        {
            var order = new List<string>(_candidates.Count + 1) { _activeModel };
            foreach (var candidate in _candidates)
            {
                if (!string.Equals(candidate, _activeModel, StringComparison.OrdinalIgnoreCase))
                    order.Add(candidate);
            }

            return order;
        }
    }

    public string ReportModelFailure(string model, string reason)
    {
        if (string.IsNullOrWhiteSpace(model))
            return ActiveModel;

        lock (_lock)
        {
            string? replacement = null;
            if (string.Equals(_activeModel, model.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                var currentIndex = FindCandidateIndex(_activeModel);
                var nextIndex = _candidates.Count > 1
                    ? (currentIndex + 1) % _candidates.Count
                    : 0;

                var nextModel = _candidates[nextIndex];
                if (!string.Equals(nextModel, _activeModel, StringComparison.OrdinalIgnoreCase))
                {
                    replacement = nextModel;
                    _logger.LogWarning(
                        "Modelo Gemini '{FailedModel}' falhou ({Reason}). A avançar modelo ativo para '{NextModel}'.",
                        _activeModel,
                        reason,
                        nextModel);
                }
                else
                {
                    _logger.LogWarning(
                        "Modelo Gemini '{FailedModel}' falhou ({Reason}) e não existem candidatos alternativos.",
                        _activeModel,
                        reason);
                }

                _activeModel = nextModel;
                _state.ActiveModel = nextModel;

                if (_state.ManualOverride)
                {
                    _state.ManualOverride = false;
                    _state.ManualOverrideAtUtc = null;
                }
            }

            _state.RecentFailures.Insert(0, new GeminiModelFailureEvent
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                Model = model.Trim(),
                Reason = reason,
                PromotedReplacement = replacement
            });

            if (_state.RecentFailures.Count > MaxRecentFailures)
                _state.RecentFailures.RemoveRange(MaxRecentFailures, _state.RecentFailures.Count - MaxRecentFailures);

            _state.UpdatedAtUtc = DateTimeOffset.UtcNow;
            PersistStateLocked();
            return _activeModel;
        }
    }

    public void Promote(string model) => Promote(model, manualOverride: false);

    public void Promote(string model, bool manualOverride)
    {
        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("O nome do modelo Gemini não pode estar vazio.", nameof(model));

        var trimmed = model.Trim();

        lock (_lock)
        {
            if (!manualOverride && _state.ManualOverride)
            {
                _logger.LogInformation(
                    "Promoção automática do modelo Gemini para '{CandidateModel}' ignorada porque o modelo ativo '{ActiveModel}' tem override manual.",
                    trimmed,
                    _activeModel);
                return;
            }

            var canonical = CanonicalizeModel(trimmed, _candidates);
            var previous = _activeModel;
            var now = DateTimeOffset.UtcNow;

            _activeModel = canonical;
            _state.ActiveModel = canonical;
            _state.ManualOverride = manualOverride;
            _state.ManualOverrideAtUtc = manualOverride ? now : null;
            _state.UpdatedAtUtc = now;
            PersistStateLocked();

            _logger.LogInformation(
                manualOverride
                    ? "Modelo Gemini ativado manualmente para '{NewModel}' (anterior: '{PreviousModel}')."
                    : "Modelo Gemini promovido para '{NewModel}' (anterior: '{PreviousModel}').",
                canonical,
                previous);
        }
    }

    public void UpdateCandidates(IReadOnlyList<string> models)
    {
        ArgumentNullException.ThrowIfNull(models);

        var normalized = NormalizeCandidates(models);
        if (normalized.Count == 0)
            throw new ArgumentException("A lista de modelos candidatos deve conter pelo menos um modelo válido.", nameof(models));

        lock (_lock)
        {
            _candidates = normalized;
            _state.PersistedCandidates = normalized.ToList();

            if (_state.ManualOverride)
            {
                _activeModel = CanonicalizeModel(_activeModel, _candidates);
            }
            else
            {
                var matched = _candidates.FirstOrDefault(c => string.Equals(c, _activeModel, StringComparison.OrdinalIgnoreCase));
                _activeModel = matched ?? _candidates[0];
            }

            _state.ActiveModel = _activeModel;
            _state.UpdatedAtUtc = DateTimeOffset.UtcNow;
            PersistStateLocked();

            _logger.LogInformation(
                "Lista de candidatos Gemini atualizada ({Count} modelos): {Candidates}. Modelo ativo: '{ActiveModel}'.",
                _candidates.Count,
                string.Join(", ", _candidates),
                _activeModel);
        }
    }

    public void RecordEvaluation(GeminiEvaluationScorecard scorecard)
    {
        ArgumentNullException.ThrowIfNull(scorecard);

        lock (_lock)
        {
            _state.LastEvaluation = scorecard;
            _state.UpdatedAtUtc = DateTimeOffset.UtcNow;
            PersistStateLocked();
        }
    }

    public GeminiModelStatusSnapshot GetStatus()
    {
        lock (_lock)
        {
            return new GeminiModelStatusSnapshot(
                ActiveModel: _activeModel,
                Candidates: _candidates.ToList(),
                ConfigDefaultCandidates: _configDefaultCandidates,
                PersistedCandidates: _state.PersistedCandidates?.ToList(),
                ManualOverride: _state.ManualOverride,
                ManualOverrideAtUtc: _state.ManualOverrideAtUtc,
                UpdatedAtUtc: _state.UpdatedAtUtc,
                LastEvaluation: _state.LastEvaluation,
                RecentFailures: _state.RecentFailures.ToList());
        }
    }

    private int FindCandidateIndex(string model)
    {
        for (var i = 0; i < _candidates.Count; i++)
        {
            if (string.Equals(_candidates[i], model, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }

    private static string CanonicalizeModel(string model, IReadOnlyList<string> candidates)
        => candidates.FirstOrDefault(c => string.Equals(c, model, StringComparison.OrdinalIgnoreCase)) ?? model;

    private static List<string> NormalizeCandidates(IEnumerable<string>? models)
    {
        if (models is null)
            return new List<string>();

        return models
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void PersistStateLocked()
    {
        var snapshot = new GeminiModelState
        {
            ActiveModel = _state.ActiveModel,
            ManualOverride = _state.ManualOverride,
            ManualOverrideAtUtc = _state.ManualOverrideAtUtc,
            PersistedCandidates = _state.PersistedCandidates?.ToList(),
            UpdatedAtUtc = _state.UpdatedAtUtc,
            LastEvaluation = _state.LastEvaluation,
            RecentFailures = _state.RecentFailures.ToList()
        };

        _stateStore.Save(snapshot);
    }
}
