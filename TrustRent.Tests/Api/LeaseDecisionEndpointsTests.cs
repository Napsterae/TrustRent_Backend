using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TrustRent.Modules.Leasing.Services;

namespace TrustRent.Tests.Api;

public partial class LeaseEndpointsIntegrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Decision_DisputeIsRecipientOnlyAndPreservesThePendingDecision(bool renewal)
    {
        var lease = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        await using var h = await LeaseEndpointHarness.CreateAsync(tenant);
        var path = $"/api/leases/{lease}";
        if (renewal)
        {
            await h.SeedLeaseForRenewalAsync(lease, owner, tenant, 800m, 0m);
            var result = await h.Client.PostAsJsonAsync($"{path}/renewal-response", new { response = "Cancel" });
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        }
        else
        {
            await h.SeedActiveLeaseAsync(lease, owner, tenant, 800m, durationMonths: 36,
                startDate: DateTime.UtcNow.AddMonths(-14));
            var result = await h.Client.PostAsJsonAsync($"{path}/request-early-termination", new
            {
                reason = "Mudança de emprego",
                proposedTerminationDate = LeaseValidator.MonthEnd(DateTime.UtcNow.AddMonths(6))
            });
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        }

        var (request, logs) = await h.GetTerminationStateAsync(lease);
        var notice = Assert.Single(logs, l => l.CommunicationType ==
            (renewal ? "NonRenewalResponse" : "EarlyTerminationNotice"));
        if (!renewal) Assert.Equal(request!.Id, notice.TerminationRequestId);
        var id = renewal ? notice.RenewalNotificationId : notice.TerminationRequestId;
        Assert.NotNull(id);
        var record = await h.Client.PostAsJsonAsync($"{path}/notice-deliveries/{notice.Id}", Delivery(owner) with
        {
            ServedOn = NoticeDeliveryRules.LocalDate(DateTime.UtcNow),
            DeliveredContent = notice.Content,
            RecipientDeclaration = NoticeDeliveryRules.SingleRecipient
        });
        Assert.Equal(HttpStatusCode.OK, record.StatusCode);
        var kind = renewal ? "renewal" : "termination";
        var dispute = $"{path}/notice-decisions/{kind}/{id}/dispute";
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.PostAsync(dispute, null)).StatusCode);

        h.Client.DefaultRequestHeaders.Remove(TestAuthHandler.UserIdHeader);
        h.Client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, owner.ToString());
        if (renewal)
        {
            var response = await h.Client.PostAsJsonAsync($"{path}/renewal-response", new { response = "Renew" });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, (await h.Client.PostAsync(dispute, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await h.Client.PostAsync(dispute, null)).StatusCode);
        var summary = await h.Client.GetFromJsonAsync<JsonElement>($"{path}/notice-deliveries");
        var decision = Assert.Single(summary.GetProperty(kind + "s").EnumerateArray());
        Assert.Equal(id, decision.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.String, decision.GetProperty("disputedAt").ValueKind);
    }
}
