using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TrustRent.Modules.Leasing.Services;

namespace TrustRent.Tests.Api;

public partial class LeaseEndpointsIntegrationTests
{
    private static DeliverySubmission Delivery(Guid recipient) => new(recipient, "RegisteredPost",
        NoticeDeliveryRules.LocalDate(DateTime.UtcNow).AddDays(-1), "AR-123", "Texto entregue",
        NoticeDeliveryRules.Statement, 0, null);

    [Fact]
    public async Task Delivery_GuestsCannotAccessHistoryOrRecordService()
    {
        await using var h = await LeaseEndpointHarness.CreateAsync();
        var path = $"/api/leases/{Guid.NewGuid()}/notice-deliveries";
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.GetAsync(path)).StatusCode);
        var submitted = await h.Client.PostAsJsonAsync($"{path}/{Guid.NewGuid()}", Delivery(Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.Unauthorized, submitted.StatusCode);
    }

    [Fact]
    public void Delivery_UsesLisbonCalendarAcrossMidnight()
    {
        var before = new DateTime(2026, 7, 10, 22, 59, 59, DateTimeKind.Utc);
        Assert.Equal(new DateOnly(2026, 7, 10), NoticeDeliveryRules.LocalDate(before));
        Assert.Equal(new DateOnly(2026, 7, 11), NoticeDeliveryRules.LocalDate(before.AddSeconds(1)));
    }

    [Theory]
    [InlineData(true, "RentIncreaseNotice")]
    [InlineData(false, "RentIncreaseContestation")]
    [InlineData(false, "EarlyTerminationNotice")]
    [InlineData(true, "HousingNeedNotice")]
    [InlineData(false, "NonRenewalResponse")]
    [InlineData(true, "NonRenewalResponse")]
    public async Task Delivery_IsSenderDeclared_AndKeepsCorrections(bool landlord, string type)
    {
        var lease = Guid.NewGuid();
        var sender = Guid.NewGuid();
        var recipient = Guid.NewGuid();
        await using var h = await LeaseEndpointHarness.CreateAsync(sender);
        await h.SeedActiveLeaseAsync(lease, landlord ? sender : recipient, landlord ? recipient : sender, 800);
        var log = await h.SeedNoticeAsync(lease, sender, recipient, type);
        var path = $"/api/leases/{lease}/notice-deliveries";
        var post = $"{path}/{log.Id}";
        var input = Delivery(recipient);
        var response = await h.Client.PostAsJsonAsync(post, input);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("SenderDeclared", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await h.Client.PostAsJsonAsync(post, input)).StatusCode);
        var fix = input with { ExpectedRevision = 1, CorrectionReason = "Referência incorreta" };
        Assert.Equal(HttpStatusCode.Conflict, (await h.Client.PostAsJsonAsync(post, fix)).StatusCode);
        fix = fix with { Reference = "AR-321" };
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.PostAsJsonAsync(post, fix with { CorrectionReason = null })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.Client.PostAsJsonAsync(post, fix)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await h.Client.PostAsJsonAsync(post, fix)).StatusCode);

        var historyResponse = await h.Client.GetAsync(path);
        Assert.True(historyResponse.Headers.CacheControl?.NoStore);
        var data = await historyResponse.Content.ReadFromJsonAsync<JsonElement>();
        var record = Assert.Single(data.GetProperty("records").EnumerateArray());
        var history = record.GetProperty("history");
        Assert.Equal(2, history.GetArrayLength());
        Assert.Equal("AR-321", history[0].GetProperty("reference").GetString());
        Assert.Equal("Referência incorreta", history[0].GetProperty("correctionReason").GetString());
        Assert.Equal("AR-123", history[1].GetProperty("reference").GetString());
        Assert.Equal(NoticeDeliveryRules.Hash("Texto entregue"), history[1].GetProperty("contentHash").GetString());
        Assert.Equal("Original", record.GetProperty("content").GetString());
        Assert.Equal(sender, record.GetProperty("senderId").GetGuid());
        var saved = Assert.Single((await h.GetTerminationStateAsync(lease)).Logs);
        Assert.Null(saved.AcknowledgedAt);
        Assert.Null(saved.ViewedAt);

        h.Client.DefaultRequestHeaders.Remove(TestAuthHandler.UserIdHeader);
        h.Client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, recipient.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.PostAsJsonAsync(post, input)).StatusCode);
        var incoming = await h.Client.GetStringAsync(path);
        Assert.Contains("SenderDeclared", incoming);
        Assert.DoesNotContain("AR-321", incoming);
        Assert.DoesNotContain("Texto entregue", incoming);
        h.Client.DefaultRequestHeaders.Remove(TestAuthHandler.UserIdHeader);
        h.Client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.PostAsJsonAsync(post, input)).StatusCode);
    }

    [Fact]
    public async Task Delivery_RejectsInvalidInputsAndIneligibleLogsWithoutSideEffects()
    {
        var lease = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        await using var h = await LeaseEndpointHarness.CreateAsync(owner);
        await h.SeedActiveLeaseAsync(lease, owner, tenant, 800);
        var path = $"/api/leases/{lease}/notice-deliveries";
        var log = await h.SeedNoticeAsync(lease, owner, tenant);
        var input = Delivery(tenant);
        foreach (var invalid in new[]
        {
            input with { RecipientId = owner }, input with { Method = "Chat" },
            input with { Declaration = null }, input with { Declaration = "old" },
            input with { Reference = "   " }, input with { Reference = new string('x', 161) },
            input with { DeliveredContent = "" }, input with { ServedOn = input.ServedOn.AddDays(-5) },
            input with { ServedOn = input.ServedOn.AddDays(2) }, input with { ExpectedRevision = -1 }
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.PostAsJsonAsync($"{path}/{log.Id}", invalid)).StatusCode);

        foreach (var invalid in new[]
        {
            await h.SeedNoticeAsync(lease, owner, tenant, "RenewalResponse"),
            await h.SeedNoticeAsync(lease, owner, tenant, "Draft"),
            await h.SeedNoticeAsync(lease, owner, tenant, "EarlyTerminationNotice"),
            await h.SeedNoticeAsync(lease, owner, tenant, tampered: true),
            await h.SeedNoticeAsync(lease, owner, Guid.NewGuid())
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.PostAsJsonAsync($"{path}/{invalid.Id}", input)).StatusCode);

        var forged = await h.Client.PostAsJsonAsync($"{path}/{log.Id}", new
        {
            input.RecipientId, input.Method, input.ServedOn, input.Reference, input.DeliveredContent,
            input.Declaration, input.ExpectedRevision, status = "Verified"
        });
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        var other = await h.SeedNoticeAsync(Guid.NewGuid(), owner, tenant);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.PostAsJsonAsync($"{path}/{other.Id}", input)).StatusCode);
        var data = await h.Client.GetFromJsonAsync<JsonElement>(path);
        Assert.Empty(Assert.Single(data.GetProperty("records").EnumerateArray()).GetProperty("history").EnumerateArray());
    }
}
