using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TrustRent.Modules.Leasing.Services;

namespace TrustRent.Tests.Api;

public partial class LeaseEndpointsIntegrationTests
{
    [Theory]
    [InlineData(true, "Continue")]
    [InlineData(false, "Continue")]
    [InlineData(false, "Withdraw")]
    [InlineData(false, "Reassess")]
    public async Task Decision_DisputeIsRecipientOnlyAndPreservesThePendingDecision(bool renewal, string resolution)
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
        var input = Delivery(owner) with
        {
            ServedOn = NoticeDeliveryRules.LocalDate(DateTime.UtcNow),
            DeliveredContent = notice.Content,
            RecipientDeclaration = NoticeDeliveryRules.SingleRecipient
        };
        var record = await h.Client.PostAsJsonAsync($"{path}/notice-deliveries/{notice.Id}", input);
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
        var item = Assert.Single(summary.GetProperty("disputes").EnumerateArray());
        Assert.Equal(JsonValueKind.String, item.GetProperty("holdFrom").ValueKind);
        var payments = await h.Client.GetFromJsonAsync<JsonElement>($"{path}/disputes");
        Assert.Empty(payments.GetProperty("voluntaryPayments").EnumerateArray());
        Assert.Equal(item.GetProperty("id").GetGuid(), Assert.Single(payments.GetProperty("disputes").EnumerateArray()).GetProperty("id").GetGuid());
        var paymentPath = $"{path}/disputes/voluntary-payment";
        var payment = new { dueDate = input.ServedOn, amount = 800, confirmed = true };
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.PostAsJsonAsync(paymentPath, payment)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.PostAsJsonAsync(paymentPath, payment with { confirmed = false })).StatusCode);
        var actionPath = $"{path}/disputes/{item.GetProperty("id").GetGuid()}/action";
        Task<HttpResponseMessage> Act(string action, Guid version) =>
            h.Client.PostAsJsonAsync(actionPath, new { action, version });
        var version = item.GetProperty("version").GetGuid();
        var referral = await Act("Refer", version);
        Assert.Equal(HttpStatusCode.OK, referral.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Act("Continue", version)).StatusCode);
        version = (await referral.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetGuid();

        if (resolution == "Withdraw")
            Assert.Equal(HttpStatusCode.OK, (await Act("Withdraw", version)).StatusCode);
        else
        {
            var proposal = await Act(resolution, version);
            Assert.Equal(HttpStatusCode.OK, proposal.StatusCode);
            version = (await proposal.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetGuid();
            Assert.Equal(HttpStatusCode.Forbidden, (await Act("Accept", version)).StatusCode);
            h.Client.DefaultRequestHeaders.Remove(TestAuthHandler.UserIdHeader);
            h.Client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, tenant.ToString());
            Assert.Equal(HttpStatusCode.Forbidden, (await Act("Withdraw", version)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await h.Client.PostAsJsonAsync(paymentPath, payment)).StatusCode);
            if (resolution == "Reassess")
            {
                var edit = input with { ExpectedRevision = 1, CorrectionReason = "Referência incorreta", Reference = "AR-456" };
                Assert.Equal(HttpStatusCode.OK, (await h.Client.PostAsJsonAsync($"{path}/notice-deliveries/{notice.Id}", edit)).StatusCode);
                Assert.Equal(HttpStatusCode.Conflict, (await Act("Accept", version)).StatusCode);
                var revised = await h.Client.GetFromJsonAsync<JsonElement>($"{path}/disputes");
                var current = Assert.Single(revised.GetProperty("disputes").EnumerateArray());
                Assert.Equal(JsonValueKind.Null, current.GetProperty("proposal").ValueKind);
                var next = await Act(resolution, current.GetProperty("version").GetGuid());
                version = (await next.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetGuid();
                h.Client.DefaultRequestHeaders.Remove(TestAuthHandler.UserIdHeader);
                h.Client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, owner.ToString());
            }
            Assert.Equal(HttpStatusCode.OK, (await Act("Accept", version)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Conflict, (await Act("Accept", version)).StatusCode);
        var updated = await h.Client.GetFromJsonAsync<JsonElement>($"{path}/notice-deliveries");
        var closed = Assert.Single(updated.GetProperty("disputes").EnumerateArray());
        Assert.Equal(resolution == "Withdraw" ? "Withdrawn" : resolution, closed.GetProperty("resolution").GetString());
        if (!renewal)
            Assert.Equal(resolution == "Continue" ? "Cancelled" : "Pending", (await h.GetTerminationStateAsync(lease)).Request!.Status);
    }
}
