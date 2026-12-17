using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using TrustRent.Api.Endpoints;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.DTOs;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Admin.Endpoints;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Admin.Services;

namespace TrustRent.Tests.Api;

public class StagingAccessGuardAndEndpointsTests
{
    [Fact]
    public async Task Guard_InStaging_WhenEnabledAndNoCookie_Returns401StagingAccessRequired()
    {
        var stagingSvc = CreateStagingAccessMock(enabled: true);
        await using var harness = await ApiHarness.CreateAsync("Staging", stagingSvc.Object);

        var res = await harness.Client.GetAsync("/api/protected");

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var payload = await res.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("code").GetString().Should().Be("staging_access_required");
        payload.GetProperty("error").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Guard_InStaging_WhenEnabledAndValidCookie_AllowsRequest()
    {
        var stagingSvc = CreateStagingAccessMock(enabled: true, activeUser: new StagingAccessUserSessionDto("qa.user", "QA User"));
        await using var harness = await ApiHarness.CreateAsync(
            "Staging",
            stagingSvc.Object,
            cookieSession: new StagingAccessCookieSession("qa.user", "QA User", DateTimeOffset.UtcNow.AddHours(1)));

        var res = await harness.Client.GetAsync("/api/protected");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await res.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("username").GetString().Should().Be("qa.user");
    }

    [Fact]
    public async Task Guard_InStaging_WhenDisabled_AllowsRequestWithoutCookie()
    {
        var stagingSvc = CreateStagingAccessMock(enabled: false);
        await using var harness = await ApiHarness.CreateAsync("Staging", stagingSvc.Object);

        var res = await harness.Client.GetAsync("/api/protected");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Guard_InStaging_WhenEnabledAndZeroUsers_AllowsRequestWithoutCookie()
    {
        var stagingSvc = CreateStagingAccessMock(enabled: true, activeUserCount: 0);
        await using var harness = await ApiHarness.CreateAsync("Staging", stagingSvc.Object);

        var res = await harness.Client.GetAsync("/api/protected");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Guard_InStaging_WithWrongGatewayHeader_Returns401()
    {
        var stagingSvc = CreateStagingAccessMock(enabled: true);
        await using var harness = await ApiHarness.CreateAsync("Staging", stagingSvc.Object);

        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/protected");
        req.Headers.Add(StagingAccessRequestGuardMiddleware.PublicGatewayHeaderName, "evil");
        var res = await harness.Client.SendAsync(req);

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Guard_InStaging_PathTraversalUnderExemptPrefix_Returns401()
    {
        var stagingSvc = CreateStagingAccessMock(enabled: true);
        await using var harness = await ApiHarness.CreateAsync("Staging", stagingSvc.Object);

        var res = await harness.Client.GetAsync("/api/staging-access/../users");

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Guard_InStaging_WithRealService_CacheInvalidatesOnUserCreateAndDelete()
    {
        await using var harness = await RealServiceApiHarness.CreateAsync("Staging");

        // Fresh staging deploy with zero users -> escape hatch open.
        var initialRes = await harness.Client.GetAsync("/api/protected");
        initialRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // Creating an active user invalidates cache immediately (no 30s staleness).
        using (var scope = harness.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<IStagingAccessService>();
            await svc.CreateUserAsync(new CreateStagingAccessUserRequest("qa.user", "QA User", "StrongPassword123!", IsActive: true));
        }

        var guardedRes = await harness.Client.GetAsync("/api/protected");
        guardedRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Deleting the last user invalidates cache immediately -> escape hatch re-opens.
        using (var scope = harness.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<IStagingAccessService>();
            await svc.DeleteUserAsync("qa.user");
        }

        var recoveredRes = await harness.Client.GetAsync("/api/protected");
        recoveredRes.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task StagingSwitch_ChangesSessionAndApiAccessTogetherForGuests()
    {
        await using var harness = await RealServiceApiHarness.CreateAsync("Staging");
        using var scope = harness.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<IStagingAccessService>();
        await settings.CreateUserAsync(new CreateStagingAccessUserRequest("qa.user", "QA User", "StrongPassword123!"));
        foreach (var enabled in new[] { true, false, true })
        {
            await settings.SetEnabledAsync(enabled);
            var session = await harness.Client.GetAsync("/api/staging-access/session");
            session.Headers.CacheControl?.NoStore.Should().BeTrue();
            var state = await session.Content.ReadFromJsonAsync<JsonElement>();
            state.GetProperty("accessEnabled").GetBoolean().Should().Be(enabled);
            state.GetProperty("hasAccess").GetBoolean().Should().Be(!enabled);
            state.GetProperty("hasConfiguredUsers").GetBoolean().Should().BeTrue();
            var result = await harness.Client.GetAsync("/api/protected");
            result.StatusCode.Should().Be(enabled ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task GuardAndSession_InStaging_WithRealServiceAndCorruptUsersBlob_OpensEscapeHatchWithoutThrowing()
    {
        await using var harness = await RealServiceApiHarness.CreateAsync("Staging");

        using (var scope = harness.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
            db.PlatformSettings.Add(new PlatformSetting
            {
                Key = "staging.access.users",
                Value = "{corrupt-json",
                ValueType = "json",
            });
            await db.SaveChangesAsync();
        }

        var guardRes = await harness.Client.GetAsync("/api/protected");
        guardRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var sessionRes = await harness.Client.GetAsync("/api/staging-access/session");
        sessionRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await sessionRes.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("accessEnabled").GetBoolean().Should().BeTrue();
        payload.GetProperty("hasConfiguredUsers").GetBoolean().Should().BeFalse();
        payload.GetProperty("hasAccess").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Guard_InStaging_ExemptPathsAndGatewayHeader_PassWithoutCookie()
    {
        var stagingSvc = CreateStagingAccessMock(enabled: true);
        await using var harness = await ApiHarness.CreateAsync("Staging", stagingSvc.Object);

        var sessionRes = await harness.Client.GetAsync("/api/staging-access/session");
        sessionRes.StatusCode.Should().Be(HttpStatusCode.OK);

        const string callback = "/api/leases/signature-webhook/documenso";
        (await harness.Client.PostAsync(callback, null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await harness.Client.GetAsync(callback)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await harness.Client.PostAsync(callback + "/other", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var webhookRes = await harness.Client.PostAsync("/api/stripe/webhook", content: null);
        webhookRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var healthRes = await harness.Client.GetAsync("/health");
        healthRes.StatusCode.Should().Be(HttpStatusCode.OK);

        using var gatewayReq = new HttpRequestMessage(HttpMethod.Get, "/api/protected");
        gatewayReq.Headers.Add(StagingAccessRequestGuardMiddleware.PublicGatewayHeaderName, StagingAccessRequestGuardMiddleware.PublicGatewayHeaderValue);
        var gatewayRes = await harness.Client.SendAsync(gatewayReq);
        gatewayRes.StatusCode.Should().Be(HttpStatusCode.OK);

        using var optionsReq = new HttpRequestMessage(HttpMethod.Options, "/api/protected");
        var optionsRes = await harness.Client.SendAsync(optionsReq);
        optionsRes.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Guard_InProduction_NeverQueriesStagingAccessServiceAndAllowsRequest()
    {
        var strictStagingSvc = new Mock<IStagingAccessService>(MockBehavior.Strict);
        await using var harness = await ApiHarness.CreateAsync("Production", strictStagingSvc.Object);

        var res = await harness.Client.GetAsync("/api/protected");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        strictStagingSvc.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SessionEndpoint_InStaging_ReflectsEnabledFlag(bool flagEnabled, bool expectedHasAccess)
    {
        var stagingSvc = CreateStagingAccessMock(enabled: flagEnabled);
        await using var harness = await ApiHarness.CreateAsync("Staging", stagingSvc.Object);

        var res = await harness.Client.GetAsync("/api/staging-access/session");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await res.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("accessEnabled").GetBoolean().Should().Be(flagEnabled);
        payload.GetProperty("hasAccess").GetBoolean().Should().Be(expectedHasAccess);
    }

    [Fact]
    public async Task SessionEndpoint_InStaging_WhenEnabledAndZeroUsers_ReturnsHasAccessTrue()
    {
        var stagingSvc = CreateStagingAccessMock(enabled: true, activeUserCount: 0);
        await using var harness = await ApiHarness.CreateAsync("Staging", stagingSvc.Object);

        var res = await harness.Client.GetAsync("/api/staging-access/session");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await res.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("accessEnabled").GetBoolean().Should().BeTrue();
        payload.GetProperty("hasConfiguredUsers").GetBoolean().Should().BeFalse();
        payload.GetProperty("hasAccess").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task SessionEndpoint_InProduction_ReturnsAccessEnabledFalse()
    {
        var stagingSvc = CreateStagingAccessMock(enabled: true);
        await using var harness = await ApiHarness.CreateAsync("Production", stagingSvc.Object);

        var res = await harness.Client.GetAsync("/api/staging-access/session");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await res.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("accessEnabled").GetBoolean().Should().BeFalse();
        payload.GetProperty("hasAccess").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task AdminPutEnabled_InStaging_TogglesFlagWritesAuditAndReturnsUpdatedState()
    {
        await using var harness = await AdminHarness.CreateAsync("Staging", authenticated: true);

        var initialRes = await harness.Client.GetAsync("/api/admin/staging-access");
        initialRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var initial = await initialRes.Content.ReadFromJsonAsync<JsonElement>();
        initial.GetProperty("accessEnabled").GetBoolean().Should().BeTrue();
        initial.GetProperty("enabled").GetBoolean().Should().BeTrue();

        var disableRes = await harness.Client.PutAsJsonAsync("/api/admin/staging-access/enabled", new { enabled = false });
        disableRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var disabled = await disableRes.Content.ReadFromJsonAsync<JsonElement>();
        disabled.GetProperty("isStagingEnvironment").GetBoolean().Should().BeTrue();
        disabled.GetProperty("accessEnabled").GetBoolean().Should().BeFalse();
        disabled.GetProperty("enabled").GetBoolean().Should().BeFalse();

        var enableRes = await harness.Client.PutAsJsonAsync("/api/admin/staging-access/enabled", new { enabled = true });
        enableRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var enabled = await enableRes.Content.ReadFromJsonAsync<JsonElement>();
        enabled.GetProperty("accessEnabled").GetBoolean().Should().BeTrue();
        enabled.GetProperty("enabled").GetBoolean().Should().BeTrue();

        var logs = await harness.Db.AuditLogs.OrderBy(x => x.CreatedAt).ToListAsync();
        logs.Should().HaveCount(2);
        logs.All(x => x.Action == "staging_access.enabled.update").Should().BeTrue();
        logs.All(x => x.EntityType == "PlatformSetting").Should().BeTrue();
        logs.All(x => x.EntityId == StagingAccessService.EnabledSettingKey).Should().BeTrue();
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task AdminPutEnabled_OffStaging_Returns404(string environmentName)
    {
        await using var harness = await AdminHarness.CreateAsync(environmentName, authenticated: true);

        var res = await harness.Client.PutAsJsonAsync("/api/admin/staging-access/enabled", new { enabled = false });

        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AdminPutEnabled_WhenUnauthenticated_Returns401()
    {
        await using var harness = await AdminHarness.CreateAsync("Staging", authenticated: false);

        var res = await harness.Client.PutAsJsonAsync("/api/admin/staging-access/enabled", new { enabled = false });

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static Mock<IStagingAccessService> CreateStagingAccessMock(
        bool enabled,
        StagingAccessUserSessionDto? activeUser = null,
        int activeUserCount = 1)
    {
        var mock = new Mock<IStagingAccessService>();
        mock.Setup(x => x.GetEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(enabled);
        mock.Setup(x => x.GetGateActiveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(enabled && activeUserCount > 0);
        mock.Setup(x => x.GetSimulationOverrideAsync(It.IsAny<CancellationToken>())).ReturnsAsync((bool?)null);
        mock.Setup(x => x.CountActiveUsersAsync(It.IsAny<CancellationToken>())).ReturnsAsync(activeUserCount);
        mock.Setup(x => x.GetActiveUserAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string username, CancellationToken _) =>
                activeUser is not null && string.Equals(activeUser.Username, username, StringComparison.OrdinalIgnoreCase)
                    ? activeUser
                    : null);
        return mock;
    }

    private sealed class RealServiceApiHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public HttpClient Client { get; }
        public IServiceProvider Services => _app.Services;

        private RealServiceApiHarness(WebApplication app)
        {
            _app = app;
            Client = app.GetTestClient();
        }

        public static async Task<RealServiceApiHarness> CreateAsync(string environmentName)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = environmentName
            });
            builder.WebHost.UseTestServer();

            var dbName = $"real-staging-access-{Guid.NewGuid()}";
            builder.Services.AddDbContext<AdminDbContext>(options => options.UseInMemoryDatabase(dbName));
            builder.Services.AddMemoryCache();
            builder.Services.AddScoped<IStagingAccessService, StagingAccessService>();

            var cookieMock = new Mock<IStagingAccessCookieService>();
            cookieMock.Setup(x => x.ReadSession(It.IsAny<HttpContext>())).Returns((StagingAccessCookieSession?)null);
            builder.Services.AddSingleton(cookieMock.Object);

            builder.Services.AddRateLimiter(options =>
            {
                options.AddPolicy("auth", _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("test"));
            });

            var app = builder.Build();
            app.UseRateLimiter();
            app.UseStagingAccessRequestGuard();
            app.MapStagingAccessEndpoints();
            app.MapGet("/api/protected", () => Results.Ok(new { ok = true }));

            await app.StartAsync();
            return new RealServiceApiHarness(app);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class ApiHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public HttpClient Client { get; }

        private ApiHarness(WebApplication app)
        {
            _app = app;
            Client = app.GetTestClient();
        }

        public static async Task<ApiHarness> CreateAsync(
            string environmentName,
            IStagingAccessService stagingAccessService,
            StagingAccessCookieSession? cookieSession = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = environmentName
            });
            builder.WebHost.UseTestServer();

            var cookieMock = new Mock<IStagingAccessCookieService>();
            cookieMock.Setup(x => x.ReadSession(It.IsAny<HttpContext>())).Returns(cookieSession);

            builder.Services.AddSingleton(stagingAccessService);
            builder.Services.AddSingleton(cookieMock.Object);
            builder.Services.AddRateLimiter(options =>
            {
                options.AddPolicy("auth", _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("test"));
            });

            var app = builder.Build();
            app.UseRateLimiter();
            app.UseStagingAccessRequestGuard();
            app.MapStagingAccessEndpoints();
            app.MapGet("/api/protected", (HttpContext ctx) =>
            {
                var sessionUser = ctx.Items[nameof(StagingAccessUserSessionDto)] as StagingAccessUserSessionDto;
                return Results.Ok(new { ok = true, username = sessionUser?.Username });
            });
            app.MapPost("/api/leases/signature-webhook/documenso", () => Results.Ok());
            app.MapPost("/api/stripe/webhook", () => Results.Ok(new { ok = true }));
            app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
            app.MapMethods("/api/protected", new[] { HttpMethods.Options }, () => Results.Ok());

            await app.StartAsync();
            return new ApiHarness(app);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class AdminHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly IServiceScope _scope;
        public HttpClient Client { get; }
        public AdminDbContext Db { get; }

        private AdminHarness(WebApplication app, IServiceScope scope, AdminDbContext db)
        {
            _app = app;
            _scope = scope;
            Db = db;
            Client = app.GetTestClient();
        }

        public static async Task<AdminHarness> CreateAsync(string environmentName, bool authenticated)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = environmentName
            });
            builder.WebHost.UseTestServer();

            var dbName = $"admin-staging-access-{Guid.NewGuid()}";
            builder.Services.AddDbContext<AdminDbContext>(options => options.UseInMemoryDatabase(dbName));
            builder.Services.AddMemoryCache();
            builder.Services.AddScoped<IStagingAccessService, StagingAccessService>();
            builder.Services.AddScoped<IAuditLogService, AuditLogService>();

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
            app.MapAdminStagingAccessEndpoints();
            await app.StartAsync();

            var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
            return new AdminHarness(app, scope, db);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            _scope.Dispose();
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
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())
            }, AdminModuleExtensions.AuthScheme);
            var principal = new ClaimsPrincipal(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, AdminModuleExtensions.AuthScheme)));
        }
    }
}
