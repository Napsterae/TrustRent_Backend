using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using TrustRent.Api.Endpoints;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Admin.Endpoints;
using TrustRent.Modules.Admin.Services;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public class AdminBreachResolutionEndpointsTests
{
    [Fact]
    public async Task WithdrawalQueue_RequiresAdmin_RecordsReviewOnceWithoutChangingEvidence()
    {
        await using var harness = await BreachEndpointHarness.CreateAsync();
        var lease = CreateThreeMonthsLateLease();
        lease.ServiceAcceptedAt = DateTime.UtcNow.AddDays(-1);
        var document = ManagementDocument.Record(lease, DateTime.UtcNow);
        harness.LeasingDb.AddRange(lease, document);
        await harness.LeasingDb.SaveChangesAsync();
        var adminId = Guid.NewGuid();
        harness.Client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, adminId.ToString());
        var path = $"/api/admin/leases/{lease.Id}";
        var queue = "/api/admin/leases/?page=1&pageSize=10&withdrawals=true";
        Assert.Equal(HttpStatusCode.Unauthorized, (await harness.Client.GetAsync(queue)).StatusCode);
        harness.Client.DefaultRequestHeaders.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
        var list = await harness.Client.GetFromJsonAsync<JsonElement>(queue);
        Assert.Equal(1, list.GetProperty("totalCount").GetInt32());
        Assert.DoesNotContain(document.Hash, list.GetRawText());
        var details = await harness.Client.GetAsync(path);
        Assert.True(details.Headers.CacheControl?.NoStore);
        Assert.Contains(document.Hash, await details.Content.ReadAsStringAsync());
        var terms = await harness.Client.GetFromJsonAsync<JsonElement>(path + "/platform-acceptance");
        Assert.Equal(JsonValueKind.Null, terms.GetProperty("record").ValueKind);
        Task<HttpResponseMessage> Review(string reason) =>
            harness.Client.PostAsJsonAsync(path + "/withdrawal-review", new { reason });
        Assert.Equal(HttpStatusCode.BadRequest, (await Review(" ")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Review("CASE-123")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Review("duplicate")).StatusCode);
        Assert.Equal(0, (await harness.Client.GetFromJsonAsync<JsonElement>(queue)).GetProperty("totalCount").GetInt32());
        var reviewed = await harness.LeasingDb.ManagementDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(document.Body, reviewed.Body);
        Assert.Equal(adminId, reviewed.ReviewedBy);
        Assert.Equal("CASE-123", (await harness.AdminDb.AuditLogs.SingleAsync()).Reason);
    }

    [Fact]
    public async Task AdminLeaseDetail_OnlyExposesDeclarationMetadata()
    {
        await using var harness = await BreachEndpointHarness.CreateAsync();
        var lease = CreateThreeMonthsLateLease();
        harness.LeasingDb.Leases.Add(lease);
        var log = new LegalCommunicationLog
        {
            LeaseId = lease.Id, SenderId = lease.LandlordId, RecipientId = lease.TenantId,
            CommunicationType = "RentIncreaseNotice", Content = "Original"
        };
        harness.LeasingDb.LegalCommunicationLogs.Add(log);
        harness.LeasingDb.NoticeDeliveries.Add(new NoticeDelivery
        {
            CommunicationId = log.Id, ActorId = lease.LandlordId, RecipientId = lease.TenantId, Revision = 1,
            RecordedAt = DateTime.UtcNow, ServedOn = DateOnly.FromDateTime(DateTime.UtcNow),
            Reference = "private-reference", DeliveredContent = "private-body", ContentHash = "hash",
            Method = "RegisteredPost", Declaration = NoticeDeliveryRules.Statement
        });
        await harness.LeasingDb.SaveChangesAsync();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/admin/leases/{lease.Id}");
        request.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
        request.Headers.Add(TestAuthHandler.UserIdHeader, Guid.NewGuid().ToString());
        var response = await harness.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        var delivery = Assert.Single(result.GetProperty("noticeDeliveries").EnumerateArray());
        Assert.Equal("SenderDeclared", delivery.GetProperty("status").GetString());
        Assert.DoesNotContain("private-", result.GetRawText());
    }

    [Fact]
    public async Task AdminRequestBreachResolution_WithAdminToken_SucceedsAndWritesAuditLog()
    {
        await using var harness = await BreachEndpointHarness.CreateAsync();
        var lease = CreateThreeMonthsLateLease();
        harness.LeasingDb.Leases.Add(lease);
        await harness.LeasingDb.SaveChangesAsync();

        var adminId = Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/leases/{lease.Id}/request-breach-resolution")
        {
            Content = JsonContent.Create(new { reason = "Mora superior a 3 meses", notice = new { reference = "AR-123", servedOn = DateOnly.FromDateTime(DateTime.UtcNow) } })
        };
        request.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
        request.Headers.Add(TestAuthHandler.UserIdHeader, adminId.ToString());

        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("BreachResolution", payload.GetProperty("terminationType").GetString());
        Assert.Equal("Pending", payload.GetProperty("status").GetString());

        var savedReq = await harness.LeasingDb.LeaseTerminationRequests
            .FirstOrDefaultAsync(r => r.LeaseId == lease.Id && r.TerminationType == "BreachResolution");
        Assert.NotNull(savedReq);
        Assert.Equal(adminId, savedReq!.RequestedById);
        Assert.Equal("Mora superior a 3 meses", savedReq.Reason);

        var audit = await harness.AdminDb.AuditLogs.FirstOrDefaultAsync(a =>
            a.AdminUserId == adminId
            && a.Action == "lease.request_breach_resolution"
            && a.EntityId == lease.Id.ToString());
        Assert.NotNull(audit);
        Assert.Equal("Mora superior a 3 meses", audit!.Reason);
    }

    [Fact]
    public async Task PublicRequestBreachResolution_WithNonLandlordTenantToken_ReturnsForbidden()
    {
        await using var harness = await BreachEndpointHarness.CreateAsync();
        var lease = CreateThreeMonthsLateLease();
        harness.LeasingDb.Leases.Add(lease);
        await harness.LeasingDb.SaveChangesAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/leases/{lease.Id}/request-breach-resolution")
        {
            Content = JsonContent.Create(new { reason = "Tentativa pelo inquilino" })
        };
        request.Headers.Add(TestAuthHandler.SchemeHeader, TestAuthHandler.PublicScheme);
        request.Headers.Add(TestAuthHandler.UserIdHeader, lease.TenantId.ToString());

        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await harness.LeasingDb.LeaseTerminationRequests.ToListAsync());
    }

    [Fact]
    public async Task AdminRegisteredWarning_ValidatesTimingAndAuditsReceipt()
    {
        await using var harness = await BreachEndpointHarness.CreateAsync();
        var lease = CreateThreeMonthsLateLease();
        harness.LeasingDb.Leases.Add(lease);
        await harness.LeasingDb.SaveChangesAsync();
        var adminId = Guid.NewGuid();
        foreach (var date in new[] { lease.StartDate, DateTime.UtcNow.Date })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/leases/{lease.Id}/late-payment-notice")
            {
                Content = JsonContent.Create(new { reference = "AR-123", servedOn = DateOnly.FromDateTime(date) })
            };
            request.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
            request.Headers.Add(TestAuthHandler.UserIdHeader, adminId.ToString());
            var response = await harness.Client.SendAsync(request);
            Assert.Equal(date == lease.StartDate ? HttpStatusCode.BadRequest : HttpStatusCode.OK, response.StatusCode);
        }
        Assert.True(await harness.AdminDb.AuditLogs.AnyAsync(a => a.AdminUserId == adminId
            && a.Action == "lease.record_late_notice" && a.EntityId == lease.Id.ToString()));
    }

    private static Lease CreateThreeMonthsLateLease()
    {
        var dueAnchor = DateTime.UtcNow.Date.AddDays(-10);
        var startDate = new DateTime(dueAnchor.AddMonths(-4).Year, dueAnchor.AddMonths(-4).Month,
            Math.Min(dueAnchor.Day, 28), 0, 0, 0, DateTimeKind.Utc);
        return new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Active,
            MonthlyRent = 900m,
            Deposit = 1800m,
            AdvanceRentMonths = 0,
            DurationMonths = 24,
            StartDate = startDate,
            EndDate = startDate.AddMonths(24),
            AllowsRenewal = true,
            IsRegisteredWithTaxAuthority = true,
            ContractType = "Official"
        };
    }

    private sealed class BreachEndpointHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly IServiceScope _scope;

        private BreachEndpointHarness(WebApplication app, IServiceScope scope)
        {
            _app = app;
            _scope = scope;
            Client = app.GetTestClient();
            LeasingDb = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
            AdminDb = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
        }

        public HttpClient Client { get; }
        public LeasingDbContext LeasingDb { get; }
        public AdminDbContext AdminDb { get; }

        public static async Task<BreachEndpointHarness> CreateAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Development
            });
            builder.WebHost.UseTestServer();

            var dbSuffix = Guid.NewGuid().ToString();
            builder.Services.AddDbContext<TrustRent.Modules.Communications.Contracts.Database.CommunicationsDbContext>(
                o => o.UseInMemoryDatabase($"communications-{dbSuffix}"));
            builder.Services.AddDbContext<LeasingDbContext>(o => o.UseInMemoryDatabase($"leasing-{dbSuffix}"));
            builder.Services.AddDbContext<CatalogDbContext>(o => o.UseInMemoryDatabase($"catalog-{dbSuffix}"));
            builder.Services.AddDbContext<AdminDbContext>(o => o.UseInMemoryDatabase($"admin-{dbSuffix}"));
            builder.Services.AddDbContext<IdentityDbContext>(o => o.UseInMemoryDatabase($"identity-{dbSuffix}"));

            builder.Services.AddScoped<IAuditLogService, AuditLogService>();
            builder.Services.AddSingleton(Mock.Of<INotificationService>());
            builder.Services.AddSingleton(Mock.Of<ILeaseService>());
            builder.Services.AddSingleton(Mock.Of<IGuarantorService>());
            builder.Services.AddSingleton(Mock.Of<IEmailService>());
            builder.Services.AddSingleton(Mock.Of<ICommunicationContentService>());
            builder.Services.AddSingleton(Mock.Of<IUserService>());
            builder.Services.AddSingleton(Mock.Of<IGeminiDocumentService>());
            builder.Services.AddSingleton(Mock.Of<IStagingAccessService>());
            builder.Services.AddSingleton(Mock.Of<ISigningProviderService>());
            builder.Services.AddSingleton(Mock.Of<IUserRepository>());
            builder.Services.AddSingleton(Mock.Of<IStripeAccountService>());
            builder.Services.AddSingleton(Mock.Of<IStripePaymentService>());
            builder.Services.AddScoped<DocumentSigningPinService>();
            builder.Services.AddScoped<IArrearsService, ArrearsService>();

            builder.Services
                .AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.PublicScheme;
                    options.DefaultChallengeScheme = TestAuthHandler.PublicScheme;
                })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.PublicScheme, _ => { })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(AdminModuleExtensions.AuthScheme, _ => { });

            builder.Services.AddAuthorization(options =>
            {
                foreach (var permission in PermissionCodes.Catalog.Select(c => c.Code))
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
            app.MapAdminLeasingEndpoints();
            app.MapLeaseEndpoints();
            await app.StartAsync();

            var scope = app.Services.CreateScope();
            return new BreachEndpointHarness(app, scope);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            _scope.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string PublicScheme = "TestPublic";
        public const string SchemeHeader = "X-Test-Scheme";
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
            if (!Request.Headers.TryGetValue(SchemeHeader, out var schemeValues)
                || schemeValues.ToString() != Scheme.Name
                || !Request.Headers.TryGetValue(UserIdHeader, out var userIdValues)
                || !Guid.TryParse(userIdValues.ToString(), out var userId))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString())
            }, Scheme.Name);
            var principal = new ClaimsPrincipal(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
