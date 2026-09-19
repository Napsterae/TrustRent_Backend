using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using TrustRent.Api.Endpoints;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Tests.Api;

/// <summary>
/// Integration tests for the Dev/Staging-gated /simulate doc-extraction endpoints
/// added to GuarantorEndpoints. Outside Development/Staging they must 404 (the
/// platform's shared gating policy); in Development they return the same
/// extraction-result shape as the real Gemini-backed endpoints, without any
/// Gemini call (the strict mock would throw if one were attempted).
/// </summary>
public class GuarantorEndpointsIntegrationTests
{
    [Fact]
    public async Task IdentityExtractSimulate_WhenSimulationDisabled_ReturnsNotFound_AndSkipsOwnershipCheck()
    {
        var userId = Guid.NewGuid();
        await using var harness = await GuarantorEndpointHarness.CreateAsync(userId, Environments.Production);

        var response = await harness.Client.PostAsync($"/api/guarantors/{Guid.NewGuid()}/identity/extract/simulate", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        harness.GuarantorService.Verify(s => s.GetByIdForUserAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task IdentityExtractSimulate_WhenEnabled_ReturnsIdentityExtractionShape_WithoutGemini()
    {
        var userId = Guid.NewGuid();
        var guarantorId = Guid.NewGuid();
        await using var harness = await GuarantorEndpointHarness.CreateAsync(userId);
        harness.GuarantorService
            .Setup(s => s.GetByIdForUserAsync(guarantorId, userId))
            .ReturnsAsync(new GuarantorSummaryDto { Id = guarantorId });

        var response = await harness.Client.PostAsync($"/api/guarantors/{guarantorId}/identity/extract/simulate", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("fullName").GetString()));
        Assert.Equal("234567890", payload.GetProperty("taxNumber").GetString());
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("idDocumentNumber").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("expiryDate").GetString()));
        harness.GuarantorService.Verify(s => s.GetByIdForUserAsync(guarantorId, userId), Times.Once);
        // The strict IGeminiDocumentService mock throws if any member is called —
        // reaching the assertion above already proves no Gemini call happened.
    }

    [Fact]
    public async Task AddressProofExtractSimulate_WhenEnabled_ReturnsAddressExtractionShape_WithoutGemini()
    {
        var userId = Guid.NewGuid();
        var guarantorId = Guid.NewGuid();
        await using var harness = await GuarantorEndpointHarness.CreateAsync(userId);
        harness.GuarantorService
            .Setup(s => s.GetByIdForUserAsync(guarantorId, userId))
            .ReturnsAsync(new GuarantorSummaryDto { Id = guarantorId });

        var response = await harness.Client.PostAsync($"/api/guarantors/{guarantorId}/address-proof/extract/simulate", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Rua das Flores, 123", payload.GetProperty("address").GetString());
        Assert.Equal("1200-192", payload.GetProperty("postalCode").GetString());
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("holderName").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("taxNumber").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("documentType").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("issuerName").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("issueDate").GetString()));
        harness.GuarantorService.Verify(s => s.GetByIdForUserAsync(guarantorId, userId), Times.Once);
    }

    [Fact]
    public async Task GuestIdentityExtractSimulate_WhenEnabled_ReturnsIdentityExtractionShape()
    {
        await using var harness = await GuarantorEndpointHarness.CreateAsync();
        harness.GuarantorService
            .Setup(s => s.GetByGuestTokenAsync("token-abc"))
            .ReturnsAsync(new GuarantorSummaryDto());

        var response = await harness.Client.PostAsync("/api/guarantor-guest/token-abc/identity/extract/simulate", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("234567890", payload.GetProperty("taxNumber").GetString());
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("fullName").GetString()));
        harness.GuarantorService.Verify(s => s.GetByGuestTokenAsync("token-abc"), Times.Once);
    }

    [Fact]
    public async Task GuestIdentityExtractSimulate_WhenSimulationDisabled_ReturnsNotFound_AndSkipsTokenLookup()
    {
        await using var harness = await GuarantorEndpointHarness.CreateAsync(environmentName: Environments.Production);

        var response = await harness.Client.PostAsync("/api/guarantor-guest/token-abc/identity/extract/simulate", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        harness.GuarantorService.Verify(s => s.GetByGuestTokenAsync(It.IsAny<string>()), Times.Never);
    }

    // ===== Guest summary contract (parte 2): fields consumed by the frontend guest page =====

    private static GuarantorSummaryDto BuildContextSummaryDto() => new()
    {
        Id = Guid.NewGuid(),
        ApplicationId = Guid.NewGuid(),
        GuestEmail = "guarantor@test.pt",
        TenantNames = new[] { "Tenant Name", "Co Tenant Name" },
        LandlordName = "Landlord Name",
        ApplicationStatusLabel = "Fiador em análise",
        DurationMonths = 24,
        MonthlyRent = 800m,
        PropertyMunicipality = "Lisboa",
        RequestedByLandlord = true,
        InviteStatus = "Pending"
    };

    private static void AssertContextContractFields(JsonElement payload)
    {
        // tenantNames é string[] — principal primeiro, co-candidato depois.
        var tenantNames = payload.GetProperty("tenantNames").EnumerateArray()
            .Select(e => e.GetString())
            .ToArray();
        Assert.Equal(new[] { "Tenant Name", "Co Tenant Name" }, tenantNames);
        Assert.Equal("Landlord Name", payload.GetProperty("landlordName").GetString());
        Assert.Equal("Fiador em análise", payload.GetProperty("applicationStatusLabel").GetString());
        Assert.Equal(24, payload.GetProperty("durationMonths").GetInt32());
        Assert.Equal(800m, payload.GetProperty("monthlyRent").GetDecimal());
        Assert.Equal("Lisboa", payload.GetProperty("propertyMunicipality").GetString());
        Assert.True(payload.GetProperty("requestedByLandlord").GetBoolean());
    }

    [Fact]
    public async Task GuestGet_ReturnsContextContractFields()
    {
        await using var harness = await GuarantorEndpointHarness.CreateAsync();
        var dto = BuildContextSummaryDto();
        harness.GuarantorService
            .Setup(s => s.GetByGuestTokenAsync("token-abc"))
            .ReturnsAsync(dto);

        var response = await harness.Client.GetAsync("/api/guarantor-guest/token-abc");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        AssertContextContractFields(payload);
        harness.GuarantorService.Verify(s => s.GetByGuestTokenAsync("token-abc"), Times.Once);
    }

    [Fact]
    public async Task SignedInGuarantorGet_ReturnsSameContextContractFields()
    {
        // GET /api/guarantors/{id} partilha o mesmo DTO do endpoint de convidado —
        // o contrato da guest page tem de ser idêntico em ambos os lados.
        var userId = Guid.NewGuid();
        var guarantorId = Guid.NewGuid();
        await using var harness = await GuarantorEndpointHarness.CreateAsync(userId);
        var dto = BuildContextSummaryDto();
        dto.Id = guarantorId;
        harness.GuarantorService
            .Setup(s => s.GetByIdForUserAsync(guarantorId, userId))
            .ReturnsAsync(dto);

        var response = await harness.Client.GetAsync($"/api/guarantors/{guarantorId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        AssertContextContractFields(payload);
        harness.GuarantorService.Verify(s => s.GetByIdForUserAsync(guarantorId, userId), Times.Once);
    }

    private sealed class GuarantorEndpointHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private GuarantorEndpointHarness(WebApplication app, HttpClient client, Mock<IGuarantorService> guarantorService)
        {
            _app = app;
            Client = client;
            GuarantorService = guarantorService;
        }

        public HttpClient Client { get; }

        public Mock<IGuarantorService> GuarantorService { get; }

        public static async Task<GuarantorEndpointHarness> CreateAsync(Guid? userId = null, string? environmentName = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = environmentName ?? Environments.Development,
            });

            builder.WebHost.UseTestServer();
            builder.Services
                .AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            builder.Services.AddAuthorization();

            // MapGuarantorEndpoints() wires the invite route with
            // RequireRateLimiting("guarantorInvites"), which validates the policy
            // at map time — mirror a minimal limiter so mapping succeeds.
            builder.Services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.AddPolicy("guarantorInvites", httpContext =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: httpContext.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
                                     ?? httpContext.Connection.RemoteIpAddress?.ToString()
                                     ?? "anon",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 100,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        }));
            });

            var guarantorService = new Mock<IGuarantorService>();
            // Strict: any Gemini call from the simulate path would throw and fail the test.
            var gemini = new Mock<IGeminiDocumentService>(MockBehavior.Strict);
            builder.Services.AddSingleton(guarantorService.Object);
            builder.Services.AddSingleton(gemini.Object);
            builder.Services.AddSingleton(Mock.Of<IStagingAccessService>());

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapGuarantorEndpoints();

            await app.StartAsync();

            var client = app.GetTestClient();
            if (userId.HasValue)
            {
                client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, userId.Value.ToString());
            }

            return new GuarantorEndpointHarness(app, client, guarantorService);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "Test";
        public const string UserIdHeader = "X-Test-UserId";

        public TestAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(UserIdHeader, out var userIdValues)
                || !Guid.TryParse(userIdValues.ToString(), out var userId))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            };

            var identity = new ClaimsIdentity(claims, SchemeName);
            var principal = new ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, SchemeName);

            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
