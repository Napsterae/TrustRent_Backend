using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Admin.Endpoints;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;

namespace TrustRent.Tests.Api;

public class ImagePreparationSettingsTests
{
    [Fact]
    public async Task BrowserReceivesOnlyValidatedSettingsAndChangesAreAudited()
    {
        const string adminPath = "/api/admin/settings/image-preparation";
        const string webPath = "/api/image-preparation";
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var name = Guid.NewGuid().ToString();
        var actor = Guid.NewGuid();
        var audit = new Mock<IAuditLogService>();
        builder.Services.AddSingleton(audit.Object);
        builder.Services.AddAuthentication("test").AddCookie("test", options =>
        {
            options.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = 403;
                return Task.CompletedTask;
            };
        });
        builder.Services.AddDbContext<AdminDbContext>(o => o.UseInMemoryDatabase(name));
        builder.Services.AddDbContext<CatalogDbContext>(o => o.UseInMemoryDatabase(name + "-catalog"));
        builder.Services.AddAuthorization(options =>
        {
            foreach (var code in new[] { PermissionCodes.SettingsRead, PermissionCodes.SettingsEdit })
                options.AddPolicy(AdminAuthorizationExtensions.PolicyName(code), policy => policy.RequireClaim("permission", code));
        });
        await using var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            var identity = new ClaimsIdentity("test");
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, actor.ToString()));
            foreach (var code in ctx.Request.Headers["permission"]) identity.AddClaim(new Claim("permission", code!));
            ctx.User = new ClaimsPrincipal(identity);
            await next();
        });
        app.UseAuthorization();
        app.MapAdminSettingsEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        var defaults = new ImagePreparationPolicy();
        Assert.Equal(defaults, await client.GetFromJsonAsync<ImagePreparationPolicy>(webPath));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(adminPath)).StatusCode);
        client.DefaultRequestHeaders.Add("permission", PermissionCodes.SettingsRead);
        Assert.Equal(defaults, await client.GetFromJsonAsync<ImagePreparationPolicy>(adminPath));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(adminPath,
            new { policy = defaults, reason = "Leitura" })).StatusCode);
        client.DefaultRequestHeaders.Add("permission", PermissionCodes.SettingsEdit);
        var reason = "Melhorar o tempo de envio";
        foreach (var invalid in new[] { defaults with { MaxOriginalMb = 51 }, defaults with { Quality = 69 },
                     defaults with { LongestSide = 4097 }, defaults with { Parallelism = 3 } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(adminPath, new { policy = invalid, reason })).StatusCode);
        var policy = defaults with { Quality = 85, Parallelism = 2, LongestSide = 2048 };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(adminPath, new { policy, reason = " " })).StatusCode);
        var response = await client.PutAsJsonAsync(adminPath, new { policy, reason });
        response.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/admin/settings/",
            new { key = ImagePreparationPolicy.Key, value = "{}" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync("/api/admin/settings/" + ImagePreparationPolicy.Key)).StatusCode);
        var web = await client.GetAsync(webPath);
        Assert.True(web.Headers.CacheControl!.NoStore);
        Assert.Equal(policy, await web.Content.ReadFromJsonAsync<ImagePreparationPolicy>());
        Assert.DoesNotContain(reason, await web.Content.ReadAsStringAsync());
        var entry = Assert.Single(audit.Invocations);
        Assert.Equal(actor, entry.Arguments[0]);
        Assert.Equal(reason, entry.Arguments[6]);
    }
}
