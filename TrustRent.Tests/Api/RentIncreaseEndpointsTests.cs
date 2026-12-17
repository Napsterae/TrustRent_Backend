using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Services;

namespace TrustRent.Tests.Api;

public partial class LeaseEndpointsIntegrationTests
{
    [Fact]
    public async Task RentIncrease_RequiresAgreementAndDelivery_RechecksCorrectionsAndPreservesContest()
    {
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var lease = Guid.NewGuid();
        await using var h = await LeaseEndpointHarness.CreateAsync(owner);
        await h.SeedActiveLeaseAsync(lease, owner, tenant, 800);
        var path = $"/api/leases/{lease}";
        var create = $"{path}/request-rent-increase";
        var info = await h.Client.GetFromJsonAsync<RentIncreaseInfoDto>($"{path}/rent-increase-info");
        Assert.True(info!.CanIncreaseNow);
        var input = new RequestRentIncreaseDto { ExpectedRent = info.ProposedRent, ExpectedCoefficient = info.CurrentCoefficient };
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.PostAsJsonAsync(create, input)).StatusCode);
        input.AgreementDeclaration = info.AgreementDeclaration;
        input.ExpectedRent++;
        Assert.Equal(HttpStatusCode.Conflict, (await h.Client.PostAsJsonAsync(create, input)).StatusCode);
        input.ExpectedRent--;
        var created = await h.Client.PostAsJsonAsync(create, input);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await h.Client.PostAsJsonAsync(create, input)).StatusCode);
        var request = await created.Content.ReadFromJsonAsync<RentIncreaseResultDto>();
        var resource = $"{path}/rent-increase/{request!.RequestId}";

        async Task<JsonElement> History() =>
            (await h.Client.GetFromJsonAsync<JsonElement>($"{path}/rent-increase-history"))[0];
        var waiting = await History();
        Assert.Equal("AwaitingDelivery", waiting.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, waiting.GetProperty("effectiveDate").ValueKind);
        Assert.Equal(JsonValueKind.Null, waiting.GetProperty("contestationDeadline").ValueKind);
        var notice = Assert.Single((await h.GetTerminationStateAsync(lease)).Logs);
        Assert.Equal(request.RequestId, notice.RentIncreaseRequestId);
        var post = $"{path}/notice-deliveries/{notice.Id}";
        var delivery = Delivery(tenant) with { ServedOn = NoticeDeliveryRules.LocalDate(DateTime.UtcNow) };
        Assert.Equal(HttpStatusCode.OK, (await h.Client.PostAsJsonAsync(post, delivery)).StatusCode);
        Assert.Equal("NeedsReview", (await History()).GetProperty("status").GetString());
        delivery = delivery with { ExpectedRevision = 1, CorrectionReason = "Texto completo", DeliveredContent = notice.Content };
        Assert.Equal(HttpStatusCode.OK, (await h.Client.PostAsJsonAsync(post, delivery)).StatusCode);
        var scheduled = await History();
        Assert.Equal("Scheduled", scheduled.GetProperty("status").GetString());
        Assert.Equal(request.EstimatedEffectiveDate, scheduled.GetProperty("effectiveDate").GetDateTime());
        Assert.Equal(RentIncreasePolicy.Day(DateTime.UtcNow).AddDays(30), scheduled.GetProperty("contestationDeadline").GetDateTime());
        Assert.Equal(HttpStatusCode.Conflict, (await h.Client.PostAsync($"{resource}/withdraw", null)).StatusCode);
        var contest = new { reason = "Discordo do valor" };
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.PostAsJsonAsync($"{resource}/contest", contest)).StatusCode);
        h.Client.DefaultRequestHeaders.Remove(TestAuthHandler.UserIdHeader);
        h.Client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, tenant.ToString());
        Assert.Equal(HttpStatusCode.OK, (await h.Client.PostAsJsonAsync($"{resource}/contest", contest)).StatusCode);
        h.Client.DefaultRequestHeaders.Remove(TestAuthHandler.UserIdHeader);
        h.Client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, owner.ToString());
        delivery = delivery with { ExpectedRevision = 2, CorrectionReason = "Referência", Reference = "AR-111" };
        Assert.Equal(HttpStatusCode.OK, (await h.Client.PostAsJsonAsync(post, delivery)).StatusCode);
        Assert.Equal("Contested", (await History()).GetProperty("status").GetString());
        Assert.Equal(800m, (await h.Client.GetFromJsonAsync<RentIncreaseInfoDto>($"{path}/rent-increase-info"))!.CurrentRent);
    }
}
