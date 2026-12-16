using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Tests.Leasing;

public class DocumentSigningPinServiceTests
{
    [Fact]
    public async Task WhatsAppDeliversTheLeaseSpecificSigningCodeOnce()
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        var connection = Environment.GetEnvironmentVariable("WEKAZA_ACTIVATION_TEST_POSTGRES");
        if (string.IsNullOrEmpty(connection)) options.UseInMemoryDatabase(Guid.NewGuid().ToString());
        else
        {
            var target = new Npgsql.NpgsqlConnectionStringBuilder(connection);
            if (target.Host is not ("localhost" or "127.0.0.1" or "::1") ||
                target.Database?.StartsWith("wk106_", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("Use an isolated local wk106_ database.");
            options.UseNpgsql(connection);
        }
        await using var db = new IdentityDbContext(options.Options);
        if (db.Database.IsNpgsql()) await db.Database.MigrateAsync();
        var leaseId = Guid.NewGuid();
        var user = new User
        {
            Id = Guid.NewGuid(), Email = "local@example.test", PhoneNumber = "+351912345678",
            IsPhoneNumberVerified = true, WhatsAppNotificationsEnabled = true, PhoneContactPlatform = "WhatsApp"
        };
        var users = new Mock<IUserRepository>();
        users.Setup(x => x.GetByIdAsync(user.Id)).ReturnsAsync(user);
        var delivery = new Mock<IWhatsAppService>();
        string? received = null;
        delivery.Setup(x => x.SendLoginCodeAsync(user.PhoneNumber, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, code, _) => received = code).Returns(Task.CompletedTask);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AuthCodeSettings:HashPepper"] = Guid.NewGuid().ToString()
        }).Build();
        var pins = new DocumentSigningPinService(db, users.Object, Mock.Of<ICommunicationContentService>(),
            Mock.Of<IEmailService>(), config, NullLogger<DocumentSigningPinService>.Instance, whatsAppService: delivery.Object);
        Assert.Equal("whatsapp", (await pins.RequestPinAsync(user.Id, leaseId)).SentVia);
        Assert.NotNull(received);
        Assert.False(await pins.VerifyPinAsync(user.Id, Guid.NewGuid(), received));
        Assert.False(await pins.VerifyPinAsync(Guid.NewGuid(), leaseId, received));
        if (db.Database.IsNpgsql())
        {
            await using var otherDb = new IdentityDbContext(options.Options);
            var other = new DocumentSigningPinService(otherDb, users.Object, Mock.Of<ICommunicationContentService>(),
                Mock.Of<IEmailService>(), config, NullLogger<DocumentSigningPinService>.Instance, whatsAppService: delivery.Object);
            var results = await Task.WhenAll(pins.VerifyPinAsync(user.Id, leaseId, received),
                other.VerifyPinAsync(user.Id, leaseId, received));
            Assert.Single(results, accepted => accepted);
        }
        else Assert.True(await pins.VerifyPinAsync(user.Id, leaseId, received));
        Assert.False(await pins.VerifyPinAsync(user.Id, leaseId, received));
    }
}
