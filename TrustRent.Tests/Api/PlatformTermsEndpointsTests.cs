using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using TrustRent.Api.Endpoints;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Admin.Endpoints;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Communications.Contracts.Database;
using TrustRent.Modules.Communications.Endpoints;
using TrustRent.Modules.Communications.Services;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Shared.Contracts.DTOs;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Tests.Api;

public class PlatformTermsEndpointsTests
{
    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var services = builder.Services;
        var id = Guid.NewGuid().ToString();
        services.AddDbContext<CommunicationsDbContext>(o => o.UseInMemoryDatabase("comms-" + id));
        services.AddDbContext<AdminDbContext>(o => o.UseInMemoryDatabase("admin-" + id));
        services.AddDbContext<LeasingDbContext>(o => o.UseInMemoryDatabase("leases-" + id));
        services.AddDbContext<CatalogDbContext>(o => o.UseInMemoryDatabase("catalog-" + id));
        services.AddDbContext<IdentityDbContext>(o => o.UseInMemoryDatabase("identity-" + id));
        services.AddScoped<ListingDiscovery>();
        services.AddScoped<PlatformTermsService>();
        services.AddScoped<ICommunicationContentService, CommunicationContentService>();
        services.AddSingleton(Mock.Of<IApplicationStatusValidator>());
        services.AddSingleton(Mock.Of<IAuditLogService>());
        services.AddSingleton(Mock.Of<IBackgroundJobClient>());
        services.AddSingleton(Mock.Of<IApplicationService>());
        services.AddSingleton(Mock.Of<IUserService>());
        services.AddSingleton(Mock.Of<IStripeAccountService>());
        services.AddSingleton(Mock.Of<IIneCoefficientService>());
        services.AddSingleton(Mock.Of<IIncomeValidationService>());
        services.AddSingleton(Mock.Of<IStagingAccessService>());
        services.AddSingleton(Mock.Of<IDocumentExtractionService>());
        var properties = new Mock<IPropertyService>();
        properties.Setup(p => p.CreatePropertyAsync(It.IsAny<Guid>(), It.IsAny<CreatePropertyDto>(),
            It.IsAny<IEnumerable<FileDto>>(), It.IsAny<IList<string>>(), It.IsAny<int>(),
            It.IsAny<IEnumerable<FileDto>>(), It.IsAny<IList<Guid>>(), It.IsAny<IList<int>>()))
            .ReturnsAsync(new PropertyCreationResult(Guid.NewGuid(), null));
        services.AddSingleton(properties.Object);
        services.AddAuthorization(options =>
        {
            foreach (var permission in new[] { PermissionCodes.CommunicationsTemplatesEdit, PermissionCodes.UsersRead,
                         PermissionCodes.CommunicationsBannersEdit, PermissionCodes.CommunicationsBroadcast })
                options.AddPolicy(AdminAuthorizationExtensions.PolicyName(permission),
                    policy => policy.RequireClaim("permission", permission));
        });
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, ctx.Request.Headers["TestAccount"].ToString()) };
            claims.AddRange(ctx.Request.Headers["TestPermission"].Select(value => new Claim("permission", value!)));
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
            await next();
        });
        app.UseAuthorization();
        app.MapCommunicationsEndpoints();
        app.MapAdminCommunicationsEndpoints();
        app.MapPropertyEndpoints();
        app.MapApplicationEndpoints();
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task RentedHomesMatchBothTenantsButExcludeGuarantorsAndFormerOccupants()
    {
        await using var app = await StartAsync();
        using var scope = app.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var leasing = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
        var home = new TrustRent.Modules.Catalog.Models.Property
        {
            Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), TenantId = Guid.NewGuid()
        };
        var lease = new TrustRent.Modules.Leasing.Models.Lease
        {
            Id = Guid.NewGuid(), PropertyId = home.Id, LandlordId = home.LandlordId, TenantId = home.TenantId.Value,
            CoTenantId = Guid.NewGuid(), GuarantorUserId = Guid.NewGuid(), Status = TrustRent.Shared.Models.LeaseStatus.Active
        };
        catalog.Properties.Add(home);
        leasing.Leases.Add(lease);
        await catalog.SaveChangesAsync();
        await leasing.SaveChangesAsync();
        async Task<JsonElement> Homes(Guid? actor)
        {
            using var client = app.GetTestClient();
            client.DefaultRequestHeaders.Add("TestAccount", actor.ToString());
            return await client.GetFromJsonAsync<JsonElement>("/api/properties/my-rented-properties");
        }

        Assert.Equal(lease.Id, (await Homes(lease.CoTenantId))[0].GetProperty("activeLeaseId").GetGuid());
        Assert.Equal(1, (await Homes(lease.TenantId)).GetArrayLength());
        Assert.Equal(0, (await Homes(lease.GuarantorUserId)).GetArrayLength());
        home.TenantId = Guid.NewGuid();
        await catalog.SaveChangesAsync();
        Assert.Equal(0, (await Homes(lease.CoTenantId)).GetArrayLength());
        Assert.Equal(0, (await Homes(lease.TenantId)).GetArrayLength());
    }

    [Fact]
    public async Task OwnerPortfolioUsesCatalogVisibilityAndReturnsPrivateReviewCounts()
    {
        await using var app = await StartAsync();
        var property = new TrustRent.Modules.Catalog.Models.Property
        {
            Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), IsPublic = true, ModerationStatus = "rejected"
        };
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        db.Properties.Add(property);
        db.Applications.Add(new TrustRent.Modules.Catalog.Models.Application { PropertyId = property.Id });
        await db.SaveChangesAsync();
        Mock.Get(app.Services.GetRequiredService<IPropertyService>())
            .Setup(x => x.GetPropertiesByLandlordAsync(property.LandlordId))
            .ReturnsAsync(new[] { new PropertySummaryDto(property.Id, "Casa", "", "", "", true, false, "") });
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("TestAccount", property.LandlordId.ToString());
        var response = await client.GetAsync("/api/properties/my-properties");
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        var row = (await response.Content.ReadFromJsonAsync<JsonElement>())[0];
        Assert.False(row.GetProperty("visibleInCatalog").GetBoolean());
        Assert.Equal(1, row.GetProperty("applicationsToReview").GetInt32());
    }

    [Theory]
    [InlineData("flagged")]
    [InlineData("rejected")]
    public async Task PrivateReview_IsHiddenFromPublicAndTenantEvenWithStaleVisibility(string status)
    {
        await using var app = await StartAsync();
        var property = new TrustRent.Modules.Catalog.Models.Property
        {
            Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), RentDeclarationId = Guid.NewGuid(),
            ModerationStatus = status, ReviewNote = "Owner-only discussion", RejectionNotice = "Review the title",
            ModerationReason = status == "flagged" ? "Text flag" : "Internal reason",
            LeaseRegime = TrustRent.Shared.Models.LeaseRegime.PermanentHousing, IsPublic = true,
            IsUnderMaintenance = false, EnergyClass = "B", EnergyCertificateNumber = "123",
            EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1)
        };
        Mock.Get(app.Services.GetRequiredService<IPropertyService>()).Setup(x => x.GetPropertyByIdAsync(property.Id))
            .ReturnsAsync(property);
        var client = app.GetTestClient();
        var path = "/api/properties/" + property.Id;
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);

        client.DefaultRequestHeaders.Add("TestAccount", property.LandlordId.ToString());
        var owner = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.False(owner.GetProperty("isPublic").GetBoolean());
        var review = owner.GetProperty("listingReview");
        Assert.Equal(property.ReviewNote, review.GetProperty("reviewNote").GetString());
        Assert.Equal(status == "flagged" ? "Text flag" : "Review the title", review.GetProperty("reason").GetString());
        Assert.DoesNotContain("Internal reason", owner.GetRawText());

        property.TenantId = Guid.NewGuid();
        client.DefaultRequestHeaders.Remove("TestAccount");
        client.DefaultRequestHeaders.Add("TestAccount", property.TenantId.ToString());
        var tenant = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.DoesNotContain(property.ReviewNote, tenant.GetRawText());
        Assert.DoesNotContain("Internal reason", tenant.GetRawText());
        Assert.DoesNotContain("Review the title", tenant.GetRawText());
    }

    private static async Task<PlatformTermsStatus> Current(HttpClient client) =>
        (await client.GetFromJsonAsync<PlatformTermsStatus>("/api/platform-terms/status"))!;

    private static Task<HttpResponseMessage> Accept(HttpClient client, PlatformTermsStatus status) =>
        client.PostAsJsonAsync("/api/platform-terms/accept", new AcceptPlatformTerms(status.Version, status.ContentHash, true));

    private static async Task Publish(HttpClient admin, string version, bool mandatory)
    {
        var response = await admin.PostAsJsonAsync("/api/admin/legal-documents", new
        {
            documentType = "terms_of_use", version, title = "Termos", bodyHtml = $"<p>Texto {version}</p>",
            summary = "Resumo", changeSummary = "Alterações", requireReacceptance = mandatory
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task ReportRequiresBothTemplateAndUserPermissions()
    {
        await using var app = await StartAsync();
        var report = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
            .OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == "/api/admin/legal-documents/terms-acceptances");
        var policies = report.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy);
        Assert.Contains(AdminAuthorizationExtensions.PolicyName(PermissionCodes.CommunicationsTemplatesEdit), policies);
        Assert.Contains(AdminAuthorizationExtensions.PolicyName(PermissionCodes.UsersRead), policies);
    }

    [Fact]
    public async Task MandatoryChangeSurvivesOptionalEditAndHistoryIsPrivateAndImmutable()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("TestAccount", Guid.NewGuid().ToString());
        using var admin = app.GetTestClient();
        admin.DefaultRequestHeaders.Add("TestAccount", Guid.NewGuid().ToString());
        admin.DefaultRequestHeaders.Add("TestPermission", PermissionCodes.CommunicationsTemplatesEdit);
        var privateResponse = await client.GetAsync("/api/platform-terms/status");
        Assert.True(privateResponse.Headers.CacheControl?.NoStore);
        var original = await Current(client);
        Assert.True(original.Required);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/platform-terms/accept",
            new AcceptPlatformTerms(original.Version, original.ContentHash, false))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Accept(client, original with { ContentHash = "invalid" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Accept(client, original)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Accept(client, original)).StatusCode);
        await Publish(admin, "1.1.1", false);
        Assert.False((await Current(client)).Required);
        Assert.True((await Current(admin)).Required);
        await Publish(admin, "1.2.0", true);
        var mandatory = await Current(client);
        Assert.True(mandatory.Required);
        await Publish(admin, "1.2.1", false);
        Assert.Equal(HttpStatusCode.Conflict, (await Accept(client, mandatory)).StatusCode);
        var latest = await Current(client);
        Assert.True(latest.Required);
        Assert.Equal(HttpStatusCode.NoContent, (await Accept(client, latest)).StatusCode);
        Assert.False((await Current(client)).Required);
        var history = await client.GetFromJsonAsync<JsonElement[]>("/api/platform-terms/history");
        Assert.Equal(2, history!.Length);
        var first = history.Single(e => e.GetProperty("version").GetString() == original.Version);
        Assert.Equal(original.BodyHtml, first.GetProperty("bodyHtml").GetString());
        Assert.Equal(RentalDeclaration.Hash(original.BodyHtml), first.GetProperty("contentHash").GetString());
        Assert.Equal(DateTimeKind.Utc, first.GetProperty("acceptedAt").GetDateTime().Kind);
        Assert.Empty((await admin.GetFromJsonAsync<JsonElement[]>("/api/platform-terms/history"))!);
    }

    [Fact]
    public async Task PublicationAndApplicationRequireTermsWhilePrivateDraftIsAllowed()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("TestAccount", Guid.NewGuid().ToString());
        var property = $"/api/properties/{Guid.NewGuid()}";
        static MultipartFormDataContent Listing(bool publish) => new()
        {
            { new StringContent(publish ? "true" : "false"), "isPublic" },
            { new StringContent("PermanentHousing"), "leaseRegime" },
            { new StringContent("36"), "acceptedPeriodicities" }
        };
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/api/properties", Listing(true))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsync(property, Listing(true))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/properties", Listing(false))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(property + "/applications", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Accept(client, await Current(client))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(property + "/applications", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/properties", Listing(true))).StatusCode);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
        db.AdvanceRentPolicies.Add(new() { PayoutAtPublication = true });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/properties", Listing(true))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsync(property, Listing(true))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/properties", Listing(false))).StatusCode);
    }
}
