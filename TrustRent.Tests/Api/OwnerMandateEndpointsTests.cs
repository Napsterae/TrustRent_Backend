using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using TrustRent.Api.Endpoints;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public class OwnerMandateEndpointsTests
{
    [Fact]
    public async Task PrivateInvitationNeedsMatchingOwnerAndGuestPinAndHonoursRefusal()
    {
        var property = new Property
        {
            Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), Price = 900, MatrixArticle = "142", Street = "Rua Exemplo",
            AcceptedPeriodicities = [new() { DurationMonths = 12 }], LeaseRegime = LeaseRegime.PermanentHousing
        };
        OwnerAuthority.Apply(property, 1);
        property.ExpectedHolderIndexes = OwnerAuthority.HolderIndex(property.Id, "987654322");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["OwnerMandates:Enabled"] = "true";
        builder.Configuration["Frontend:BaseUrl"] = "https://example.test";
        builder.Configuration["AuthCodeSettings:HashPepper"] = Guid.NewGuid().ToString();
        builder.Configuration["Storage:ContractPath"] = Path.Combine(Path.GetTempPath(), property.Id.ToString());
        var services = builder.Services;
        services.AddDbContext<CatalogDbContext>(o => o.UseInMemoryDatabase("catalog-" + property.Id));
        services.AddDbContext<IdentityDbContext>(o => o.UseInMemoryDatabase("identity-" + property.Id));
        services.AddScoped<OwnerSigning>();
        services.AddScoped<DocumentSigningPinService>();
        var users = new Mock<IUserService>();
        users.Setup(x => x.GetProfileAsync(property.LandlordId)).ReturnsAsync(new User
        {
            Id = property.LandlordId, IsIdentityVerified = true, Name = "Ana Martins", Nif = "123456789",
            Email = "manager@example.test"
        });
        services.AddSingleton(users.Object);
        services.AddSingleton(Mock.Of<IUserRepository>());
        services.AddSingleton(Mock.Of<ISigningProvider>());
        services.AddSingleton(Mock.Of<ISignedPdfVerificationService>());
        var email = new Mock<IEmailService>();
        var messages = new List<string>();
        email.Setup(x => x.SendEmailAsync("owner@example.test", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<EmailSendOptions>()))
            .Callback<string, string, string, EmailSendOptions>((_, _, body, _) => messages.Add(body)).Returns(Task.CompletedTask);
        services.AddSingleton(email.Object);
        var content = new Mock<ICommunicationContentService>();
        content.Setup(x => x.RenderEmailTemplateAsync(It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string,string?>>(), "pt-PT", default))
            .ReturnsAsync((string key, IReadOnlyDictionary<string,string?> values, string _, CancellationToken _) =>
                new RenderedEmailTemplateContent(key, "test", "1", "PIN", values["SigningCode"]!, null, false, new Dictionary<string,string>()));
        services.AddSingleton(content.Object);
        services.AddDataProtection();
        services.AddAuthorization();
        await using var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Headers.TryGetValue("TestAccount", out var actor))
                ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, actor.ToString())], "test"));
            await next();
        });
        app.UseAuthorization();
        app.MapOwnerMandates();
        await app.StartAsync();
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        db.Properties.Add(property);
        await db.SaveChangesAsync();
        var owner = app.GetTestClient();
        var guest = app.GetTestClient();
        var outsider = app.GetTestClient();
        owner.DefaultRequestHeaders.Add("TestAccount", property.LandlordId.ToString());
        outsider.DefaultRequestHeaders.Add("TestAccount", Guid.NewGuid().ToString());
        var path = "/api/owner-mandates/" + property.Id;
        const string guestPath = "/api/owner-mandates/guest/";
        var invite = new { name = "Maria Exemplo", email = "owner@example.test", nif = "987654322" };
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path, invite with { nif = "501964843" })).StatusCode);
        Assert.Empty(messages);
        (await owner.PostAsJsonAsync(path, invite)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path, invite)).StatusCode);
        var body = Assert.Single(messages);
        var token = body.Split('#')[1].Split((char)39)[0];
        var list = await owner.GetStringAsync(path);
        Assert.DoesNotContain(token, list);
        Assert.DoesNotContain(invite.nif, list);
        var id = (await db.OwnerMandates.AsNoTracking().SingleAsync()).Id;
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PostAsJsonAsync(path + "/" + id + "/pdf", new {})).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await guest.PostAsJsonAsync(guestPath + "pdf", new { token })).StatusCode);
        (await guest.PostAsJsonAsync(guestPath + "pin", new { token })).EnsureSuccessStatusCode();
        var pin = new { token, code = messages.Last() };
        var accepted = await guest.PostAsJsonAsync(guestPath + "verify", pin);
        var review = await accepted.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        var session = review.GetProperty("session").GetString();
        Assert.Equal(HttpStatusCode.BadRequest, (await guest.PostAsJsonAsync(guestPath + "verify", pin)).StatusCode);
        var pdf = await guest.PostAsJsonAsync(guestPath + "pdf", new { token, session });
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        (await guest.PostAsJsonAsync(guestPath + "close", new { token, session })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await guest.PostAsJsonAsync(guestPath + "pin", new { token })).StatusCode);
        Assert.False((await db.Properties.AsNoTracking().SingleAsync()).AuthorityComplete);
    }
}
