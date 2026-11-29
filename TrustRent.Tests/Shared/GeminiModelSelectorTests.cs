using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TrustRent.Shared.Configuration;
using TrustRent.Shared.Services;

namespace TrustRent.Tests.Shared;

public class GeminiModelSelectorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _stateFilePath;

    public GeminiModelSelectorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"gemini-selector-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _stateFilePath = Path.Combine(_tempDir, "gemini-model-state.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Constructor_UsesFirstCandidate_WhenNoStateFileExists()
    {
        var selector = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");

        selector.ActiveModel.Should().Be("gemini-2.5-flash-lite");
        selector.Candidates.Should().Equal("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");
        selector.GetFallbackOrder().Should().Equal("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");
    }

    [Fact]
    public void Options_WhenModelCandidatesEmpty_FallsBackToSingleModel()
    {
        var options = Options.Create(new GeminiOptions
        {
            ApiKey = "test-key",
            Model = "gemini-2.0-flash",
            ModelCandidates = new List<string>(),
            StateFilePath = _stateFilePath
        });
        var store = new FileModelStateStore(options, NullLogger<FileModelStateStore>.Instance);
        var selector = new GeminiModelSelector(options, store, NullLogger<GeminiModelSelector>.Instance);

        selector.ActiveModel.Should().Be("gemini-2.0-flash");
        selector.Candidates.Should().Equal("gemini-2.0-flash");
    }

    [Fact]
    public void Promote_PersistsActiveModelAcrossInstances()
    {
        var selector1 = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");

        selector1.Promote("gemini-2.5-flash");
        selector1.ActiveModel.Should().Be("gemini-2.5-flash");
        File.Exists(_stateFilePath).Should().BeTrue();

        var selector2 = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");
        selector2.ActiveModel.Should().Be("gemini-2.5-flash");
        selector2.GetFallbackOrder().Should().Equal("gemini-2.5-flash", "gemini-2.5-flash-lite", "gemini-2.0-flash");
    }

    [Fact]
    public void ReportModelFailure_DemotesActiveModelInOrder_AndPersistsFailure()
    {
        var selector = CreateSelector("m1", "m2", "m3");

        var afterFirst = selector.ReportModelFailure("m1", "HTTP 404: not found");
        afterFirst.Should().Be("m2");
        selector.ActiveModel.Should().Be("m2");

        // Reporting duplicate failure for already-demoted model m1 must not double-advance past m2
        var afterDuplicate = selector.ReportModelFailure("m1", "HTTP 404: duplicate");
        afterDuplicate.Should().Be("m2");

        var afterSecond = selector.ReportModelFailure("m2", "Empty response");
        afterSecond.Should().Be("m3");

        var reloaded = CreateSelector("m1", "m2", "m3");
        reloaded.ActiveModel.Should().Be("m3");
        var status = reloaded.GetStatus();
        status.RecentFailures.Should().HaveCount(3);
        status.RecentFailures[0].Model.Should().Be("m2");
        status.RecentFailures[0].PromotedReplacement.Should().Be("m3");
    }

    [Fact]
    public void Constructor_IgnoresPersistedModel_WhenRemovedFromCandidates()
    {
        var selector1 = CreateSelector("legacy-model", "gemini-2.0-flash");
        selector1.Promote("legacy-model");

        var selector2 = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash");
        selector2.ActiveModel.Should().Be("gemini-2.5-flash-lite");
    }

    [Fact]
    public void Promote_WithManualOverride_SetsFlagTimestamp_AndPersistsAcrossRestarts()
    {
        var selector1 = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");

        selector1.Promote("gemini-2.5-flash", manualOverride: true);

        selector1.ActiveModel.Should().Be("gemini-2.5-flash");
        selector1.IsManualOverride.Should().BeTrue();
        var status1 = selector1.GetStatus();
        status1.ManualOverride.Should().BeTrue();
        status1.ManualOverrideAtUtc.Should().NotBeNull();

        // Reload even if the manually chosen model is outside the default config candidates
        var selector2 = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash");
        selector2.ActiveModel.Should().Be("gemini-2.5-flash");
        selector2.IsManualOverride.Should().BeTrue();
        selector2.GetFallbackOrder().Should().Equal("gemini-2.5-flash", "gemini-2.5-flash-lite", "gemini-2.0-flash");
    }

    [Fact]
    public void Promote_Automatic_DoesNotOverwriteManualOverride()
    {
        var selector = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");
        selector.Promote("gemini-2.5-flash", manualOverride: true);
        var overrideAt = selector.GetStatus().ManualOverrideAtUtc;

        // Auto-promotion (e.g., scheduled evaluation) must not silently overwrite manual override
        selector.Promote("gemini-2.5-flash-lite");

        selector.ActiveModel.Should().Be("gemini-2.5-flash");
        selector.IsManualOverride.Should().BeTrue();
        selector.GetStatus().ManualOverrideAtUtc.Should().Be(overrideAt);

        // Explicit new manual activation replaces the previous manual override
        selector.Promote("gemini-2.0-flash", manualOverride: true);
        selector.ActiveModel.Should().Be("gemini-2.0-flash");
        selector.IsManualOverride.Should().BeTrue();
    }

    [Fact]
    public void ReportModelFailure_OnManuallyOverriddenActiveModel_ClearsOverrideAndAdvances()
    {
        var selector = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");
        selector.Promote("gemini-2.5-flash", manualOverride: true);

        var next = selector.ReportModelFailure("gemini-2.5-flash", "HTTP 404: deprecated");

        next.Should().Be("gemini-2.5-flash-lite");
        selector.ActiveModel.Should().Be("gemini-2.5-flash-lite");
        selector.IsManualOverride.Should().BeFalse();
        selector.GetStatus().ManualOverrideAtUtc.Should().BeNull();

        // Auto-promotion works again after deprecation cleared manual override
        selector.Promote("gemini-2.0-flash");
        selector.ActiveModel.Should().Be("gemini-2.0-flash");
    }

    [Fact]
    public void UpdateCandidates_PersistsOrderAcrossRestarts_AndKeepsConfigDefaults()
    {
        var selector1 = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");
        selector1.UpdateCandidates(new[] { "gemini-2.5-flash", "gemini-2.0-flash" });

        var status1 = selector1.GetStatus();
        status1.Candidates.Should().Equal("gemini-2.5-flash", "gemini-2.0-flash");
        status1.PersistedCandidates.Should().Equal("gemini-2.5-flash", "gemini-2.0-flash");
        status1.ConfigDefaultCandidates.Should().Equal("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");
        // Previous active model (gemini-2.5-flash-lite) was removed, so active moves to first new candidate
        status1.ActiveModel.Should().Be("gemini-2.5-flash");

        var selector2 = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");
        var status2 = selector2.GetStatus();
        status2.Candidates.Should().Equal("gemini-2.5-flash", "gemini-2.0-flash");
        status2.PersistedCandidates.Should().Equal("gemini-2.5-flash", "gemini-2.0-flash");
        status2.ConfigDefaultCandidates.Should().Equal("gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash");
        status2.ActiveModel.Should().Be("gemini-2.5-flash");
    }

    [Fact]
    public void UpdateCandidates_PreservesManualOverride_EvenWhenNotInUpdatedCandidates()
    {
        var selector = CreateSelector("gemini-2.5-flash-lite", "gemini-2.0-flash");
        selector.Promote("gemini-2.5-flash", manualOverride: true);

        selector.UpdateCandidates(new[] { "gemini-2.0-flash", "gemini-2.5-flash-lite" });

        selector.ActiveModel.Should().Be("gemini-2.5-flash");
        selector.IsManualOverride.Should().BeTrue();
        selector.GetFallbackOrder().Should().Equal("gemini-2.5-flash", "gemini-2.0-flash", "gemini-2.5-flash-lite");
    }

    private GeminiModelSelector CreateSelector(params string[] candidates)
    {
        var options = Options.Create(new GeminiOptions
        {
            ApiKey = "test-key",
            ModelCandidates = candidates.ToList(),
            StateFilePath = _stateFilePath
        });
        var store = new FileModelStateStore(options, NullLogger<FileModelStateStore>.Instance);
        return new GeminiModelSelector(options, store, NullLogger<GeminiModelSelector>.Instance);
    }
}
