using System.Net;
using System.Net.Http.Headers;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using TrustRent.Api.Endpoints;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Models.ReferenceData;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;
using TrustRent.Shared.Models.DocumentExtraction;

namespace TrustRent.Tests.Api;

public class ApplicationIncomeValidationEndpointsTests
{
    [Fact]
    public async Task IncomeValidation_WithoutConsentFlag_Returns400_NoGemini_NoHistory()
    {
        var tenantId = Guid.NewGuid();
        await using var harness = await IncomeValidationHarness.CreateAsync(tenantId, strictGemini: true);
        var app = await harness.SeedApplicationAsync(tenantId);

        using var form = BuildMultipartSubmission(consentValue: null);
        var response = await harness.Client.PostAsync($"/api/applications/{app.Id}/income-validation", form);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        var error = payload.GetProperty("error").GetString();
        Assert.Contains("consentimento", error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RGPD", error);
        Assert.Empty(harness.CatalogDb.ApplicationHistories);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("yes")]
    [InlineData("")]
    public async Task IncomeValidation_WithNonTrueConsent_Returns400_NoGemini_NoHistory(string consentValue)
    {
        var tenantId = Guid.NewGuid();
        await using var harness = await IncomeValidationHarness.CreateAsync(tenantId, strictGemini: true);
        var app = await harness.SeedApplicationAsync(tenantId);

        using var form = BuildMultipartSubmission(consentValue: consentValue);
        var response = await harness.Client.PostAsync($"/api/applications/{app.Id}/income-validation", form);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("consentimento", payload.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(harness.CatalogDb.ApplicationHistories);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    public async Task IncomeValidation_WithTrueConsent_CaseInsensitive_Returns200_AndRecordsConsentHistory(string consentValue)
    {
        var tenantId = Guid.NewGuid();
        await using var harness = await IncomeValidationHarness.CreateAsync(tenantId, strictGemini: false);
        var app = await harness.SeedApplicationAsync(tenantId);

        var now = DateTime.UtcNow;
        var months = new[] { now.AddMonths(-1), now.AddMonths(-2), now.AddMonths(-3) }
            .Select(d => d.ToString("MM/yyyy")).ToArray();
        var idx = 0;
        harness.Gemini
            .Setup(g => g.ExtractDocumentAsync<ReciboVencimentoResponse>(
                It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(() => new ReciboVencimentoResponse
            {
                IsAuthentic = true,
                ImageQuality = "good",
                AllFieldsExtracted = true,
                EmployeeName = "Joao Silva",
                EmployeeNif = "123456789",
                EmployerName = "Acme Lda",
                EmployerNif = "500111222",
                NetSalary = 1500m,
                ReferenceMonth = months[idx++]
            });

        using var form = BuildMultipartSubmission(consentValue: consentValue);
        var response = await harness.Client.PostAsync($"/api/applications/{app.Id}/income-validation", form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var histories = await harness.CatalogDb.ApplicationHistories
            .Where(h => h.ApplicationId == app.Id)
            .ToListAsync();
        var consentEntry = Assert.Single(histories, h => h.Action == "Consentimento IA validação rendimentos concedido");
        Assert.Equal(tenantId, consentEntry.ActorId);
        Assert.Contains("RGPD", consentEntry.Message);
        Assert.Contains("aiProcessingConsent=true", consentEntry.EventData);
        Assert.Single(histories, h => h.Action == "Rendimentos Validados");
        harness.Gemini.Verify(g => g.ExtractDocumentAsync<ReciboVencimentoResponse>(
            It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>()), Times.Exactly(3));
    }

    private static MultipartFormDataContent BuildMultipartSubmission(string? consentValue)
    {
        var form = new MultipartFormDataContent();
        if (consentValue is not null)
        {
            form.Add(new StringContent(consentValue), "aiProcessingConsent");
        }
        form.Add(new StringContent("Employee"), "employmentType");

        for (var i = 1; i <= 3; i++)
        {
            var fileContent = new ByteArrayContent(new byte[] { 0x25, 0x50, 0x44, 0x46 });
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(fileContent, "payslips", $"recibo{i}.pdf");
        }

        return form;
    }

    private sealed class IncomeValidationHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private IncomeValidationHarness(
            WebApplication app,
            HttpClient client,
            CatalogDbContext catalogDb,
            Mock<IGeminiDocumentService> gemini)
        {
            _app = app;
            Client = client;
            CatalogDb = catalogDb;
            Gemini = gemini;
        }

        public HttpClient Client { get; }
        public CatalogDbContext CatalogDb { get; }
        public Mock<IGeminiDocumentService> Gemini { get; }

        public static async Task<IncomeValidationHarness> CreateAsync(Guid tenantId, bool strictGemini)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Development,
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

            builder.Services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.AddPolicy("incomeValidation", httpContext =>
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

            var dbName = Guid.NewGuid().ToString();
            builder.Services.AddDbContext<CatalogDbContext>(opt => opt.UseInMemoryDatabase(dbName));

            var gemini = new Mock<IGeminiDocumentService>(strictGemini ? MockBehavior.Strict : MockBehavior.Default);
            var userService = new Mock<IUserService>();
            userService.Setup(u => u.GetProfileAsync(tenantId))
                .ReturnsAsync(new User { Id = tenantId, Name = "Joao Silva", Email = "j@x.pt", Nif = "123456789" });

            builder.Services.AddSingleton(gemini.Object);
            builder.Services.AddSingleton(Mock.Of<INotificationService>());
            builder.Services.AddSingleton(userService.Object);
            builder.Services.AddSingleton(Mock.Of<IApplicationService>());
            builder.Services.AddSingleton(Mock.Of<IStagingAccessService>());
            builder.Services.AddScoped<IIncomeValidationService, IncomeValidationService>();

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseRateLimiter();
            app.MapApplicationEndpoints();

            await app.StartAsync();

            var client = app.GetTestClient();
            client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, tenantId.ToString());

            var scope = app.Services.CreateScope();
            var catalogDb = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            return new IncomeValidationHarness(app, client, catalogDb, gemini);
        }

        public async Task<Application> SeedApplicationAsync(Guid tenantId)
        {
            var property = new Property
            {
                Id = Guid.NewGuid(),
                LandlordId = Guid.NewGuid(),
                Title = "T2 Lisboa",
                Description = "T2",
                Price = 950m,
                PropertyType = "Apartment",
                Typology = "T2",
                Area = 80m,
                Rooms = 2,
                Bathrooms = 1,
                Floor = "2",
                District = "Lisboa",
                Municipality = "Lisboa",
                Parish = "Arroios",
                DoorNumber = "1A",
                Street = "Rua",
                PostalCode = "1000-001",
                IsPublic = true
            };
            var application = new Application
            {
                Id = Guid.NewGuid(),
                PropertyId = property.Id,
                Property = property,
                TenantId = tenantId,
                Status = ApplicationStatus.IncomeValidationRequested,
                IsIncomeValidationRequested = true,
                DurationMonths = 12
            };
            CatalogDb.Properties.Add(property);
            CatalogDb.Applications.Add(application);
            CatalogDb.SalaryRanges.Add(new SalaryRange
            {
                Id = Guid.NewGuid(),
                Code = "R_1000_2000",
                Label = "1000-2000",
                MinAmount = 1000m,
                MaxAmount = 2000m,
                DisplayOrder = 1,
                IsActive = true
            });
            await CatalogDb.SaveChangesAsync();
            return application;
        }

        public async ValueTask DisposeAsync()
        {
            await CatalogDb.DisposeAsync();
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
