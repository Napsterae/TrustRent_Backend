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
using TrustRent.Modules.Admin;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Admin.Endpoints;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Admin.Services;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public partial class AdminPropertiesOwnershipEndpointsTests
{
    [Fact]
    public async Task Moderate_FlaggedListingRequiresMatchingReferenceAndReason()
    {
        await using var harness = await AdminPropertyHarness.CreateAsync();
        var property = new Property
        {
            Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), EnergyClass = "A", IsUnderMaintenance = false,
            EnergyCertificateNumber = "123", EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1),
            UsageLicensePre1951Exempt = true, ModerationStatus = "flagged", ReviewRequestedAt = DateTime.UtcNow
        };
        var evidence = TrustRent.Modules.Catalog.Services.DeclarationEvidence.Capture(property, null);
        property.RentDeclarationId = evidence.Id;
        harness.CatalogDb.RentDeclarations.Add(evidence);
        harness.CatalogDb.Properties.Add(property);
        await harness.CatalogDb.SaveChangesAsync();

        async Task<HttpStatusCode> Approve(Guid declarationId, string reason)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/properties/{property.Id}/moderate")
            {
                Content = JsonContent.Create(new { status = "approved", declarationId, reason })
            };
            request.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
            request.Headers.Add(TestAuthHandler.UserIdHeader, Guid.NewGuid().ToString());
            using var response = await harness.Client.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await Approve(Guid.NewGuid(), "verified"));
        Assert.Equal(HttpStatusCode.BadRequest, await Approve(evidence.Id, ""));
        Assert.Equal(HttpStatusCode.NoContent, await Approve(evidence.Id, "Verified supporting record 42"));
        Assert.True((await harness.CatalogDb.Properties.AsNoTracking().SingleAsync()).IsPublic);
    }

    [Fact]
    public async Task HumanRejection_RequiresAnExplicitCurrentReviewBeforeApproval()
    {
        await using var harness = await AdminPropertyHarness.CreateAsync();
        var db = harness.CatalogDb;
        var property = new Property
        {
            Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), EnergyClass = "A", IsUnderMaintenance = false,
            EnergyCertificateNumber = "123", EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1),
            UsageLicensePre1951Exempt = true, IsPublic = true
        };
        var evidence = TrustRent.Modules.Catalog.Services.DeclarationEvidence.Capture(property, null);
        property.RentDeclarationId = evidence.Id;
        db.RentDeclarations.Add(evidence);
        db.Properties.Add(property);
        await db.SaveChangesAsync();

        async Task<HttpStatusCode> Decide(string status, Guid? moderationVersion, string? rejectionNotice = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/properties/{property.Id}/moderate")
            {
                Content = JsonContent.Create(new { status, moderationVersion, declarationId = evidence.Id,
                    reason = "Revisão pela equipa", rejectionNotice })
            };
            request.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
            request.Headers.Add(TestAuthHandler.UserIdHeader, Guid.NewGuid().ToString());
            using var response = await harness.Client.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await Decide("rejected", null));
        Assert.Equal(HttpStatusCode.NoContent, await Decide("rejected", null, "Corrige a descrição."));
        await db.Entry(property).ReloadAsync();
        var rejected = property.ModerationVersion;
        Assert.False(property.IsPublic);
        Assert.Equal("Corrige a descrição.", property.RejectionNotice);
        Assert.Equal(HttpStatusCode.Conflict, await Decide("pending", rejected));
        Assert.Equal(HttpStatusCode.Conflict, await Decide("approved", rejected));
        property.ReviewRequestedAt = DateTime.UtcNow;
        property.ReviewNote = "Já corrigi.";
        property.ModerationVersion = Guid.NewGuid();
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Conflict, await Decide("approved", rejected));
        Assert.Equal(HttpStatusCode.NoContent, await Decide("approved", property.ModerationVersion));
        await db.Entry(property).ReloadAsync();
        Assert.True(property.IsPublic);
        Assert.Null(property.ReviewNote);
        Assert.Null(property.ReviewRequestedAt);
        Assert.Null(property.RejectionNotice);
    }

    [Fact]
    public async Task Moderate_RequiresCurrentDeclarationEvenWhenDocumentsAreValid()
    {
        await using var harness = await AdminPropertyHarness.CreateAsync();
        var property = new Property
        {
            Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), EnergyClass = "A", IsUnderMaintenance = false,
            EnergyCertificateNumber = "123", EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1),
            UsageLicensePre1951Exempt = true
        };
        harness.CatalogDb.Properties.Add(property);
        await harness.CatalogDb.SaveChangesAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/properties/{property.Id}/moderate")
        {
            Content = JsonContent.Create(new { status = "approved" })
        };
        request.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
        request.Headers.Add(TestAuthHandler.UserIdHeader, Guid.NewGuid().ToString());
        var response = await harness.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("declaração", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.False((await harness.CatalogDb.Properties.AsNoTracking().SingleAsync()).IsPublic);
    }

    [Fact]
    public async Task CorrectionRequiresJustificationAndRetiresPreviousEvidence()
    {
        await using var harness = await AdminPropertyHarness.CreateAsync();
        var property = new Property
        {
            Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), AdditionalOwners = 2,
            ExtractedHolderCount = 3, AuthorityComplete = true, RentDeclarationId = Guid.NewGuid(),
            AuthorityRevision = Guid.NewGuid(), ExpectedHolderIndexes = "old"
        };
        harness.CatalogDb.Properties.Add(property);
        await harness.CatalogDb.SaveChangesAsync();
        async Task<HttpStatusCode> Correct(string reason)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/properties/{property.Id}/verify-ownership")
            {
                Content = JsonContent.Create(new { additionalOwners = 1, reason })
            };
            request.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
            request.Headers.Add(TestAuthHandler.UserIdHeader, Guid.NewGuid().ToString());
            return (await harness.Client.SendAsync(request)).StatusCode;
        }
        Assert.Equal(HttpStatusCode.BadRequest, await Correct(""));
        Assert.Equal(HttpStatusCode.OK, await Correct("Certidão atualizada"));
        var result = await harness.CatalogDb.Properties.AsNoTracking().SingleAsync();
        Assert.Equal(1, result.AdditionalOwners);
        Assert.Null(result.ExpectedHolderIndexes);
        Assert.Null(result.RentDeclarationId);
        Assert.False(result.AuthorityComplete);
        Assert.NotEqual(property.AuthorityRevision, result.AuthorityRevision);
    }

    [Fact]
    public async Task VerifyOwnership_MarksVerified_ClearsWarning_AndWritesAuditLog()
    {
        await using var harness = await AdminPropertyHarness.CreateAsync();

        var landlord = new User
        {
            Id = Guid.NewGuid(),
            Name = "Maria Ferreira",
            Email = "maria@test.pt",
            PasswordHash = "hash",
            Nif = "123456789",
            IsIdentityVerified = true
        };
        harness.IdentityDb.Users.Add(landlord);

        var adminId = Guid.NewGuid();
        harness.AdminDb.AdminUsers.Add(new AdminUser
        {
            Id = adminId,
            Email = "admin@test.pt",
            Name = "Admin Reviewer",
            PasswordHash = "hash",
            IsActive = true
        });

        var property = new Property
        {
            Id = Guid.NewGuid(),
            LandlordId = landlord.Id,
            Title = "Apartamento Lisboa",
            Municipality = "Lisboa",
            District = "Lisboa",
            Price = 1100m,
            CadernetaOwnerName = "Empresa Familiar Lda",
            CadernetaOwnerNif = "500111222",
            OwnershipVerificationStatus = OwnershipVerificationStatus.Mismatch,
            OwnershipVerificationWarning = "O NIF do titular na Caderneta Predial não coincide com o NIF verificado do senhorio."
        };
        harness.CatalogDb.Properties.Add(property);
        await harness.IdentityDb.SaveChangesAsync();
        await harness.AdminDb.SaveChangesAsync();
        await harness.CatalogDb.SaveChangesAsync();

        using var verifyRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/properties/{property.Id}/verify-ownership")
        {
            Content = JsonContent.Create(new { reason = "Escritura e procuração validadas manualmente." })
        };
        verifyRequest.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
        verifyRequest.Headers.Add(TestAuthHandler.UserIdHeader, adminId.ToString());

        var verifyResponse = await harness.Client.SendAsync(verifyRequest);
        Assert.Equal(HttpStatusCode.OK, verifyResponse.StatusCode);

        var verifyPayload = await verifyResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Verified", verifyPayload.GetProperty("ownershipVerificationStatus").GetString());
        Assert.Equal(adminId.ToString(), verifyPayload.GetProperty("ownershipVerifiedByAdminId").GetString());

        var updated = await harness.CatalogDb.Properties.AsNoTracking().FirstAsync(p => p.Id == property.Id);
        Assert.Equal(OwnershipVerificationStatus.Verified, updated.OwnershipVerificationStatus);
        Assert.NotNull(updated.OwnershipVerifiedAt);
        Assert.Equal(adminId, updated.OwnershipVerifiedByAdminId);
        Assert.Null(updated.OwnershipVerificationWarning);

        var audit = await harness.AdminDb.AuditLogs.FirstOrDefaultAsync(a =>
            a.AdminUserId == adminId
            && a.Action == "property.verify_ownership"
            && a.EntityType == "Property"
            && a.EntityId == property.Id.ToString());
        Assert.NotNull(audit);
        Assert.Equal("Escritura e procuração validadas manualmente.", audit!.Reason);
        Assert.Contains("Mismatch", audit.BeforeJson!);
        Assert.Contains("Verified", audit.AfterJson!);
    }

    [Fact]
    public async Task GetAdminPropertyDetail_AndList_ExposeOwnershipVerificationStatusAndWarning()
    {
        await using var harness = await AdminPropertyHarness.CreateAsync();

        var landlord = new User
        {
            Id = Guid.NewGuid(),
            Name = "Carlos Sousa",
            Email = "carlos@test.pt",
            PasswordHash = "hash",
            Nif = "234567899"
        };
        harness.IdentityDb.Users.Add(landlord);

        var property = new Property
        {
            Id = Guid.NewGuid(),
            LandlordId = landlord.Id,
            Title = "T2 Porto",
            Municipality = "Porto",
            District = "Porto",
            Price = 950m,
            CadernetaOwnerName = "Outro Titular",
            CadernetaOwnerNif = "999888777",
            OwnershipVerificationStatus = OwnershipVerificationStatus.Mismatch,
            OwnershipVerificationWarning = "Divergência na Caderneta Predial."
        };
        harness.CatalogDb.Properties.Add(property);
        await harness.IdentityDb.SaveChangesAsync();
        await harness.CatalogDb.SaveChangesAsync();

        var adminId = Guid.NewGuid();
        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/admin/properties/{property.Id}");
        detailRequest.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
        detailRequest.Headers.Add(TestAuthHandler.UserIdHeader, adminId.ToString());

        var detailResponse = await harness.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);

        var detail = await detailResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Mismatch", detail.GetProperty("ownershipVerificationStatus").GetString());
        Assert.Equal("Divergência na Caderneta Predial.", detail.GetProperty("ownershipVerificationWarning").GetString());
        Assert.Equal("Outro Titular", detail.GetProperty("cadernetaOwnerName").GetString());
        Assert.Equal("999888777", detail.GetProperty("cadernetaOwnerNif").GetString());

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/api/admin/properties/?ownershipStatus=Mismatch&page=1&pageSize=10");
        listRequest.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
        listRequest.Headers.Add(TestAuthHandler.UserIdHeader, adminId.ToString());

        var listResponse = await harness.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);

        var listPayload = await listResponse.Content.ReadFromJsonAsync<JsonElement>();
        var items = listPayload.GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        Assert.Equal("Mismatch", items[0].GetProperty("ownershipVerificationStatus").GetString());
        Assert.Equal("Divergência na Caderneta Predial.", items[0].GetProperty("ownershipVerificationWarning").GetString());
    }

    private sealed class AdminPropertyHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly IServiceScope _scope;

        private AdminPropertyHarness(WebApplication app, IServiceScope scope)
        {
            _app = app;
            _scope = scope;
            Client = app.GetTestClient();
            CatalogDb = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            IdentityDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            AdminDb = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
        }

        public Mock<TrustRent.Shared.Contracts.Interfaces.IEmailService> Mail =>
            Mock.Get(_scope.ServiceProvider.GetRequiredService<TrustRent.Shared.Contracts.Interfaces.IEmailService>());
        public HttpClient Client { get; }
        public CatalogDbContext CatalogDb { get; }
        public IdentityDbContext IdentityDb { get; }
        public AdminDbContext AdminDb { get; }

        public static async Task<AdminPropertyHarness> CreateAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Development
            });
            builder.WebHost.UseTestServer();

            var dbSuffix = Guid.NewGuid().ToString();
            builder.Services.AddDbContext<TrustRent.Modules.Leasing.Contracts.Database.LeasingDbContext>(
                o => o.UseInMemoryDatabase($"leasing-{dbSuffix}"));
            builder.Services.AddSingleton(Moq.Mock.Of<TrustRent.Modules.Leasing.Contracts.Interfaces.IStripeAccountService>());
            builder.Services.AddDbContext<CatalogDbContext>(o => o.UseInMemoryDatabase($"catalog-{dbSuffix}"));
            builder.Services.AddDbContext<IdentityDbContext>(o => o.UseInMemoryDatabase($"identity-{dbSuffix}"));
            builder.Services.AddDbContext<AdminDbContext>(o => o.UseInMemoryDatabase($"admin-{dbSuffix}"));
            builder.Services.AddScoped<IAuditLogService, AuditLogService>();
            builder.Services.AddSingleton(Mock.Of<TrustRent.Shared.Contracts.Interfaces.IEmailService>());
            var permissions = new Mock<IPermissionService>();
            permissions.Setup(p => p.HasPermissionAsync(It.IsAny<Guid>(), PermissionCodes.PropertiesReject, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            permissions.Setup(p => p.HasPermissionAsync(It.IsAny<Guid>(), PermissionCodes.PropertiesEdit, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            permissions.Setup(p => p.HasPermissionAsync(It.IsAny<Guid>(), PermissionCodes.PropertiesApprove, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            builder.Services.AddSingleton(permissions.Object);

            builder.Services
                .AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = AdminModuleExtensions.AuthScheme;
                    options.DefaultChallengeScheme = AdminModuleExtensions.AuthScheme;
                })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Bearer", _ => { })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(AdminModuleExtensions.AuthScheme, _ => { });

            builder.Services.AddAuthorization(options =>
            {
                options.AddPolicy(AdminModuleExtensions.AdminPolicy, policy =>
                {
                    policy.AuthenticationSchemes = new[] { AdminModuleExtensions.AuthScheme };
                    policy.RequireAuthenticatedUser();
                });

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
            app.MapAdminPropertiesEndpoints();
            app.MapListingReports();
            app.MapSupportTicketsEndpoints();
            await app.StartAsync();

            var scope = app.Services.CreateScope();
            return new AdminPropertyHarness(app, scope);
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
