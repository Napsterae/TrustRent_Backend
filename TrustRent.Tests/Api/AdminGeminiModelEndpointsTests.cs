using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using TrustRent.Api.Endpoints;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models.Gemini;

namespace TrustRent.Tests.Api;

public class AdminGeminiModelEndpointsTests
{
    [Fact]
    public async Task GetStatus_WhenUnauthenticated_ReturnsUnauthorized()
    {
        await using var harness = await EndpointHarness.CreateAsync(authenticated: false);

        var res1 = await harness.Client.GetAsync("/admin/gemini-model/status");
        var res2 = await harness.Client.GetAsync("/api/admin/gemini-model/status");

        res1.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        res2.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetStatus_WhenAuthorizedAdmin_ReturnsSelectorSnapshotWithOverrideAndCandidates()
    {
        await using var harness = await EndpointHarness.CreateAsync(authenticated: true);

        var response = await harness.Client.GetAsync("/admin/gemini-model/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("activeModel").GetString().Should().Be("gemini-2.0-flash");
        payload.GetProperty("manualOverride").GetBoolean().Should().BeTrue();
        payload.GetProperty("manualOverrideAtUtc").ValueKind.Should().Be(JsonValueKind.String);
        payload.GetProperty("candidates").GetArrayLength().Should().Be(2);
        payload.GetProperty("configDefaultCandidates").GetArrayLength().Should().Be(3);
        payload.GetProperty("persistedCandidates").GetArrayLength().Should().Be(2);
        payload.GetProperty("lastEvaluation").GetProperty("selectedModel").GetString().Should().Be("gemini-2.0-flash");
        payload.GetProperty("recentFailures").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Activate_WhenUnauthenticated_ReturnsUnauthorized()
    {
        await using var harness = await EndpointHarness.CreateAsync(authenticated: false);

        var res = await harness.Client.PostAsJsonAsync("/admin/gemini-model/activate", new { model = "gemini-2.5-flash" });

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Activate_WhenModelMissing_ReturnsBadRequest()
    {
        await using var harness = await EndpointHarness.CreateAsync(authenticated: true);

        var res = await harness.Client.PostAsJsonAsync("/admin/gemini-model/activate", new { model = "  " });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Activate_WhenAuthorized_PromotesWithManualOverrideAndReturnsStatus()
    {
        await using var harness = await EndpointHarness.CreateAsync(authenticated: true);

        var res = await harness.Client.PostAsJsonAsync("/admin/gemini-model/activate", new { model = "gemini-2.5-flash" });

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        harness.SelectorMock.Verify(s => s.Promote("gemini-2.5-flash", true), Times.Once);
        var payload = await res.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("manualOverride").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task UpdateCandidates_WhenEmpty_ReturnsBadRequest()
    {
        await using var harness = await EndpointHarness.CreateAsync(authenticated: true);

        var res = await harness.Client.PutAsJsonAsync("/admin/gemini-model/candidates", new { models = Array.Empty<string>() });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task UpdateCandidates_WhenAuthorized_UpdatesCandidatesAndReturnsStatus()
    {
        await using var harness = await EndpointHarness.CreateAsync(authenticated: true);
        var models = new[] { "gemini-2.5-flash-lite", "gemini-2.0-flash" };

        var res = await harness.Client.PutAsJsonAsync("/api/admin/gemini-model/candidates", new { models });

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        harness.SelectorMock.Verify(
            s => s.UpdateCandidates(It.Is<IReadOnlyList<string>>(l => l.SequenceEqual(models))),
            Times.Once);
    }

    [Fact]
    public async Task Evaluate_WhenUnauthenticated_ReturnsUnauthorized()
    {
        await using var harness = await EndpointHarness.CreateAsync(authenticated: false);

        var res = await harness.Client.PostAsync("/admin/gemini-model/evaluate", content: null);

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Evaluate_WhenAuthorized_TriggersEvaluationAndReturnsAcceptedWithLastEvaluation()
    {
        var evalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEval = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var evalMock = new Mock<IGeminiModelEvaluationService>();
        evalMock.Setup(e => e.EvaluateAndPromoteAsync(It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                evalStarted.TrySetResult();
                await releaseEval.Task;
                return null;
            });

        await using var harness = await EndpointHarness.CreateAsync(
            authenticated: true,
            evaluationService: evalMock.Object);

        var res1 = await harness.Client.PostAsync("/admin/gemini-model/evaluate", content: null);
        res1.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var payload1 = await res1.Content.ReadFromJsonAsync<JsonElement>();
        payload1.GetProperty("started").GetBoolean().Should().BeTrue();
        payload1.GetProperty("isRunning").GetBoolean().Should().BeTrue();
        payload1.GetProperty("lastEvaluation").GetProperty("selectedModel").GetString().Should().Be("gemini-2.0-flash");

        await evalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second request while running should report already running without starting a duplicate evaluation
        var res2 = await harness.Client.PostAsync("/api/admin/gemini-model/evaluate", content: null);
        res2.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var payload2 = await res2.Content.ReadFromJsonAsync<JsonElement>();
        payload2.GetProperty("started").GetBoolean().Should().BeFalse();
        payload2.GetProperty("isRunning").GetBoolean().Should().BeTrue();

        releaseEval.TrySetResult();
        await Task.Delay(50);
        evalMock.Verify(e => e.EvaluateAndPromoteAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class EndpointHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public HttpClient Client { get; }
        public Mock<IGeminiModelSelector> SelectorMock { get; }

        private EndpointHarness(WebApplication app, Mock<IGeminiModelSelector> selectorMock)
        {
            _app = app;
            SelectorMock = selectorMock;
            Client = app.GetTestClient();
        }

        public static async Task<EndpointHarness> CreateAsync(
            bool authenticated,
            IGeminiModelEvaluationService? evaluationService = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Development"
            });
            builder.WebHost.UseTestServer();

            var selectorMock = new Mock<IGeminiModelSelector>();
            selectorMock.Setup(s => s.GetStatus()).Returns(new GeminiModelStatusSnapshot(
                ActiveModel: "gemini-2.0-flash",
                Candidates: new[] { "gemini-2.5-flash-lite", "gemini-2.0-flash" },
                ConfigDefaultCandidates: new[] { "gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-2.5-flash" },
                PersistedCandidates: new[] { "gemini-2.5-flash-lite", "gemini-2.0-flash" },
                ManualOverride: true,
                ManualOverrideAtUtc: DateTimeOffset.UtcNow,
                UpdatedAtUtc: DateTimeOffset.UtcNow,
                LastEvaluation: new GeminiEvaluationScorecard
                {
                    EvaluatedAtUtc = DateTimeOffset.UtcNow,
                    SelectedModel = "gemini-2.0-flash",
                    MinFieldAccuracyThreshold = 0.9,
                    RequireAllSchemaValid = true,
                    TotalCases = 1
                },
                RecentFailures: new[]
                {
                    new GeminiModelFailureEvent
                    {
                        TimestampUtc = DateTimeOffset.UtcNow,
                        Model = "gemini-2.5-flash-lite",
                        Reason = "HTTP 404",
                        PromotedReplacement = "gemini-2.0-flash"
                    }
                }));

            builder.Services.AddSingleton(selectorMock.Object);
            builder.Services.AddSingleton<IGeminiEvaluationCoordinator, GeminiEvaluationCoordinator>();
            if (evaluationService is not null)
            {
                builder.Services.AddScoped(_ => evaluationService);
            }
            else
            {
                builder.Services.AddScoped(_ => Mock.Of<IGeminiModelEvaluationService>());
            }

            builder.Services.AddAuthentication(AdminModuleExtensions.AuthScheme)
                .AddScheme<AuthenticationSchemeOptions, TestAdminAuthHandler>(
                    AdminModuleExtensions.AuthScheme,
                    _ => { });
            builder.Services.Configure<TestAuthState>(o => o.Authenticated = authenticated);
            builder.Services.AddAuthorization(options =>
            {
                foreach (var permission in new[] { PermissionCodes.SettingsRead, PermissionCodes.SettingsEdit })
                {
                    options.AddPolicy(
                        AdminAuthorizationExtensions.PolicyName(permission),
                        policy =>
                        {
                            policy.AuthenticationSchemes = new[] { AdminModuleExtensions.AuthScheme };
                            policy.RequireAuthenticatedUser();
                        });
                }
            });

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapAdminGeminiModelEndpoints();
            await app.StartAsync();

            return new EndpointHarness(app, selectorMock);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class TestAuthState
    {
        public bool Authenticated { get; set; }
    }

    private sealed class TestAdminAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        private readonly TestAuthState _state;

        public TestAdminAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder,
            IOptions<TestAuthState> state)
            : base(options, logger, encoder)
        {
            _state = state.Value;
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!_state.Authenticated)
                return Task.FromResult(AuthenticateResult.NoResult());

            var identity = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())
            }, AdminModuleExtensions.AuthScheme);
            var principal = new ClaimsPrincipal(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, AdminModuleExtensions.AuthScheme)));
        }
    }
}
