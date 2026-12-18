using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Stripe;
using TrustRent.Api.Endpoints;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;

namespace TrustRent.Tests.Api;

public class StripeWebhookTests
{
    [Fact]
    public async Task VerifiedDelivery_RetriesAfterTransientFailureThenIgnoresDuplicate()
    {
        await using var db = new AdminDbContext(new DbContextOptionsBuilder<AdminDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var secret = "whsec_" + Guid.NewGuid().ToString("N");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:WebhookSecret"] = secret
        }).Build();
        var payments = new Mock<IStripePaymentService>();
        payments.SetupSequence(p => p.ReconcileIntentAsync("pi_example", It.IsAny<StripeSuccessTiming?>()))
            .ThrowsAsync(new InvalidOperationException("Temporary failure")).ReturnsAsync("succeeded");
        var confirmed = DateTimeOffset.UtcNow.AddDays(-12).ToUnixTimeSeconds();
        var json = JsonSerializer.Serialize(new
        {
            created = confirmed, id = "evt_example", @object = "event", type = "payment_intent.succeeded",
            api_version = StripeConfiguration.ApiVersion, request = new { id = "req_example" }, livemode = false,
            data = new { @object = new { id = "pi_example", @object = "payment_intent" } }
        });

        async Task<int?> Deliver(bool valid = true)
        {
            var http = new DefaultHttpContext();
            var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(valid ? secret : "different"),
                Encoding.UTF8.GetBytes($"{stamp}.{json}"));
            http.Request.Headers["Stripe-Signature"] = $"t={stamp},v1={Convert.ToHexString(signature).ToLowerInvariant()}";
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
            var response = await StripeEndpoints.HandleStripeWebhookAsync(http, payments.Object,
                Mock.Of<IStripeAccountService>(), config, db);
            return ((IStatusCodeHttpResult)response).StatusCode;
        }

        Assert.Equal(400, await Deliver(false));
        Assert.Empty(db.WebhookEvents);
        Assert.Equal(503, await Deliver());
        Assert.Equal("failed", Assert.Single(db.WebhookEvents).Status);
        Assert.Equal(200, await Deliver());
        Assert.Equal(200, await Deliver());
        var entry = Assert.Single(db.WebhookEvents);
        Assert.Equal("processed", entry.Status);
        Assert.Null(entry.Error);
        var firstReceipt = Assert.Single(db.WebhookEvents).CreatedAt;
        payments.Verify(p => p.ReconcileIntentAsync("pi_example",
            new StripeSuccessTiming(DateTimeOffset.FromUnixTimeSeconds(confirmed).UtcDateTime, firstReceipt)), Times.Exactly(2));
    }
}
