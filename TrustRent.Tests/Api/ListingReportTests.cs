using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Identity.Models;

namespace TrustRent.Tests.Api;

public partial class AdminPropertiesOwnershipEndpointsTests
{
    private static async Task<string> ListingPath(AdminPropertyHarness h)
    {
        var owner = new User { Id = Guid.NewGuid(), Name = "Ana", Email = "owner@example.test", PasswordHash = "hash" };
        h.IdentityDb.Users.Add(owner);
        await h.IdentityDb.SaveChangesAsync();
        var p = new Property { Id = Guid.NewGuid(), LandlordId = owner.Id, IsPublic = true, IsUnderMaintenance = false,
            EnergyClass = "A", EnergyCertificateNumber = "123", EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(1),
            RentDeclarationId = Guid.NewGuid() };
        h.CatalogDb.Properties.Add(p);
        await h.CatalogDb.SaveChangesAsync();
        return "/api/listing-reports/" + p.Id;
    }

    private static async Task<(Guid id, string code)> RequestCode(AdminPropertyHarness h, string path, string email)
    {
        var response = await h.Client.PostAsJsonAsync(path + "/code", new { email });
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        var body = (string)h.Mail.Invocations.Last().Arguments[2];
        return (json.GetProperty("challengeId").GetGuid(), Regex.Match(body, "[0-9]{6}").Value);
    }

    [Fact]
    public async Task ListingReport_GuestVerifiedOnce_PrivateAndNoAutomaticSanction()
    {
        await using var h = await AdminPropertyHarness.CreateAsync();
        var path = await ListingPath(h);
        const string email = "guest@example.test";
        var (challengeId, code) = await RequestCode(h, path, email);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await h.Client.PostAsJsonAsync(path + "/code", new { email })).StatusCode);
        var input = new { email, challengeId, code, reason = "ownership", body = "Confidential" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.PostAsJsonAsync(path, input)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.PostAsJsonAsync(path + "/guest", input with { email = "other@example.test" })).StatusCode);
        var response = await h.Client.PostAsJsonAsync(path + "/guest", input);
        response.EnsureSuccessStatusCode();
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.PostAsJsonAsync(path + "/guest", input)).StatusCode);
        var ticket = await h.AdminDb.SupportTickets.AsNoTracking().Include(x => x.Messages).SingleAsync();
        Assert.Equal(SupportTicketKind.Support, ticket.Kind);
        Assert.Null(ticket.OpenedByUserId);
        Assert.Equal("Confidential", ticket.Messages.Single().Body);
        Assert.DoesNotContain(email, ticket.EncryptedGuestContact);
        Assert.True((await h.CatalogDb.Properties.AsNoTracking().SingleAsync()).CanShowPublicDetail());
        Assert.False((await h.IdentityDb.Users.AsNoTracking().SingleAsync()).IsSuspended);

        h.Client.DefaultRequestHeaders.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
        h.Client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync("/api/admin/reports/" + ticket.Id)).StatusCode);
        var url = "/api/admin/tickets/support/" + ticket.Id;
        var result = await h.Client.GetStringAsync(url);
        Assert.DoesNotContain("encryptedGuestContact", result);
        Assert.DoesNotContain(email, result);
        (await h.Client.PostAsJsonAsync(url + "/messages", new { body = "Internal", isInternalNote = true })).EnsureSuccessStatusCode();
        Assert.Single(h.Mail.Invocations);
        (await h.Client.PostAsJsonAsync(url + "/messages", new { body = "<answer>" })).EnsureSuccessStatusCode();
        Assert.Equal(email, h.Mail.Invocations.Last().Arguments[0]);
        Assert.Contains("&lt;answer&gt;", (string)h.Mail.Invocations.Last().Arguments[2]);
    }

    [Fact]
    public async Task ListingReport_BoundsAttemptsExpiryAndVisibility()
    {
        await using var h = await AdminPropertyHarness.CreateAsync();
        var path = await ListingPath(h);
        const string email = "guest@example.test";
        var (challengeId, code) = await RequestCode(h, path, email);
        var input = new { email, challengeId, code, body = "Example", reason = "impersonation" };
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.PostAsJsonAsync(path + "/guest", input with { code = "abcdef" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.PostAsJsonAsync(path + "/guest", input)).StatusCode);
        var row = await h.AdminDb.ListingReportChallenges.SingleAsync();
        row.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        row.Attempts = 0;
        await h.AdminDb.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.PostAsJsonAsync(path + "/guest", input)).StatusCode);
        (await h.CatalogDb.Properties.SingleAsync()).IsBlocked = true;
        await h.CatalogDb.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.PostAsJsonAsync(path + "/code", new { email })).StatusCode);
        Assert.Empty(h.AdminDb.SupportTickets);
    }

    [Fact]
    public async Task ListingReport_AuthenticatedOnlyReporterCanRead()
    {
        await using var h = await AdminPropertyHarness.CreateAsync();
        var path = await ListingPath(h);
        h.Client.DefaultRequestHeaders.Add(TestAuthHandler.SchemeHeader, "Bearer");
        h.Client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, Guid.NewGuid().ToString());
        var response = await h.Client.PostAsJsonAsync(path, new { body = "Details", reason = "discrimination" });
        response.EnsureSuccessStatusCode();
        var url = "/api/support/tickets/" + h.AdminDb.SupportTickets.Single().Id;
        Assert.Contains("Details", await h.Client.GetStringAsync(url));
        h.Client.DefaultRequestHeaders.Remove(TestAuthHandler.UserIdHeader);
        h.Client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, h.CatalogDb.Properties.Single().LandlordId.ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync(url)).StatusCode);
        Assert.Empty(h.Mail.Invocations);
    }
}
