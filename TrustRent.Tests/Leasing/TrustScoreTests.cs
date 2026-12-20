using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Admin.Endpoints;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Identity.Repositories;
using TrustRent.Modules.Identity.Services;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models.DocumentExtraction;

namespace TrustRent.Tests.Leasing;

public class TrustScoreTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2027, 4, 30, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Review Published(Guid user, int stars) => new()
    {
        Id = Guid.NewGuid(), ReviewerId = Guid.NewGuid(), ReviewedUserId = user, PairId = Guid.NewGuid(),
        Rating = stars, Status = ReviewStatus.Published, PublishedAt = DateTime.UtcNow,
        CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(1)
    };

    [Fact]
    public void OnlyCurrentVerificationsAndValidRatingsCountWithinBounds()
    {
        var day = new DateOnly(2027, 4, 30);
        var user = new User { TrustScore = 409, IsIdentityVerified = true, IsNoDebtVerified = true };
        int Score(params int[] ratings) => TrustScorePolicy.Calculate(user, day, ratings);
        Assert.Equal(50, Score());
        Assert.Equal(50, Score(0, 6, 1, 5));
        Assert.Equal(35, Score(1));
        Assert.Equal(42, Score(2));
        Assert.Equal(58, Score(4));
        Assert.Equal(Score(1, 4, 5), Score(5, 1, 4));
        user.IdentityExpiryDate = day.ToDateTime(TimeOnly.MinValue);
        user.NoDebtExpiryDate = user.IdentityExpiryDate.Value.AddDays(-1);
        Assert.Equal(70, Score());
        user.IsAddressVerified = true;
        user.NoDebtExpiryDate = user.IdentityExpiryDate;
        Assert.Equal(95, Score(3));
        Assert.Equal(100, Score(5, 5));
        user.IsIdentityVerified = user.IsNoDebtVerified = false;
        Assert.Equal(60, Score());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedUploadsAndReviewsConvergeAndExpiryCanBeReplayed(bool reviewsFirst)
    {
        var identityOptions = new DbContextOptionsBuilder<IdentityDbContext>();
        var leasingOptions = new DbContextOptionsBuilder<LeasingDbContext>();
        var connection = Environment.GetEnvironmentVariable("WEKAZA_TRUST_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connection))
        {
            identityOptions.UseInMemoryDatabase(Guid.NewGuid().ToString());
            leasingOptions.UseInMemoryDatabase(Guid.NewGuid().ToString());
        }
        else
        {
            var target = new Npgsql.NpgsqlConnectionStringBuilder(connection);
            if (target.Host is not ("localhost" or "127.0.0.1" or "::1") ||
                target.Database?.StartsWith("wk201_", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("Use an isolated local wk201_ trust test database.");
            identityOptions.UseNpgsql(connection);
            leasingOptions.UseNpgsql(connection);
        }

        await using var users = new IdentityDbContext(identityOptions.Options);
        await using var leases = new LeasingDbContext(leasingOptions.Options);
        if (users.Database.IsNpgsql())
        {
            await users.Database.MigrateAsync();
            await leases.Database.MigrateAsync();
        }
        var clock = new Clock();
        var scores = new TrustScoreService(users, leases, clock);
        var user = new User { Id = Guid.NewGuid(), Name = "Ana Silva", Email = $"{Guid.NewGuid():N}@example.test",
            Nif = reviewsFirst ? "123456789" : "987654321", CitizenCardNumber = reviewsFirst ? "12345678" : "87654321" };
        users.Users.Add(user);
        await users.SaveChangesAsync();

        var extraction = new Mock<IGeminiDocumentService>();
        extraction.Setup(g => g.ExtractDocumentAsync<CartaoCidadaoResponse>(
            It.IsAny<IReadOnlyList<(Stream, string)>>(), It.IsAny<string>()))
            .ReturnsAsync(new CartaoCidadaoResponse { IsAuthentic = true, AllFieldsExtracted = true,
                FullName = user.Name, Nif = user.Nif, CitizenCardNumber = user.CitizenCardNumber, ExpiryDate = "30/04/2027" });
        extraction.Setup(g => g.ExtractDocumentAsync<CertidaoNaoDividaResponse>(
            It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new CertidaoNaoDividaResponse { IsAuthentic = true, AllFieldsExtracted = true,
                Nif = user.Nif, IsTaxRegularized = true, ExpiryDate = "01/05/2027" });
        extraction.Setup(g => g.ExtractDocumentAsync<AddressProofResponse>(
            It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new AddressProofResponse { IsAuthentic = true, AllFieldsExtracted = true,
                Nif = user.Nif, Address = "Rua de Teste 1", PostalCode = "1000-001" });
        var service = new UserService(new UnitOfWork(users), Mock.Of<IImageService>(), extraction.Object,
            Mock.Of<IUserContactAccessService>(), scores, clock: clock);

        async Task Publish()
        {
            var first = Published(user.Id, 1);
            var duplicate = Published(user.Id, 1);
            duplicate.PairId = first.PairId;
            var hidden = Published(user.Id, 5);
            hidden.Status = ReviewStatus.Submitted;
            var self = Published(user.Id, 5);
            self.ReviewerId = user.Id;
            leases.Reviews.AddRange(first, duplicate, hidden, self, Published(user.Id, 3), Published(Guid.NewGuid(), 1));
            if (leases.Database.IsNpgsql())
            {
                var before = user.TrustScore;
                var failing = new Mock<ITrustScoreService>();
                failing.Setup(s => s.RecalculateAsync(It.IsAny<Guid>())).Returns(async (Guid id) =>
                {
                    await scores.RecalculateAsync(id);
                    if (id == user.Id) throw new InvalidOperationException("test failure after score write");
                });
                await Assert.ThrowsAsync<InvalidOperationException>(() => leases.SaveReviewsAsync(failing.Object));
                Assert.False(await leases.Reviews.AnyAsync(r => r.ReviewedUserId == user.Id));
                Assert.Equal(before, (await users.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id)).TrustScore);
            }
            await leases.SaveReviewsAsync(scores);
        }
        if (reviewsFirst) await Publish();
        for (var i = 0; i < 2; i++)
        {
            using var stream = new MemoryStream([1]);
            var result = await service.VerifyDocumentsAsync(user.Id, stream, "front", stream, "back",
                stream, "certificate", stream, "address");
            Assert.Equal(reviewsFirst ? 87 : 95, result.TrustScore);
        }
        if (!reviewsFirst) await Publish();
        Assert.Equal(87, user.TrustScore);
        clock.Now = clock.Now.AddDays(1);
        await scores.RefreshExpiredAsync();
        await scores.RefreshExpiredAsync();
        Assert.Equal(67, user.TrustScore);
        clock.Now = clock.Now.AddDays(1);
        await scores.RefreshExpiredAsync();
        Assert.Equal(52, user.TrustScore);
        await service.SimulateVerifyCitizenCardAsync(user.Id);
        await service.SimulateVerifyCitizenCardAsync(user.Id);
        Assert.Equal(72, user.TrustScore);
        await service.SimulateVerifyNoDebtAsync(user.Id);
        await scores.RecalculateAsync(user.Id);
        Assert.Equal(87, (await users.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id)).TrustScore);
    }

    [Fact]
    public async Task CompareIsAggregateOnlyAcrossPagesAndDoesNotWrite()
    {
        using var users = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var leases = new LeasingDbContext(new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        users.Users.AddRange(Enumerable.Range(0, 501).Select(_ => new User { Id = Guid.NewGuid(), TrustScore = 115 }));
        users.Users.Add(new User { Id = Guid.NewGuid(), TrustScore = 0, AnonymizedAt = DateTime.UtcNow });
        await users.SaveChangesAsync();
        users.ChangeTracker.Clear();
        var stats = await new TrustScoreService(users, leases).CompareAsync();
        Assert.Equal(501, stats.Examined);
        Assert.Equal(501, stats.Lower);
        Assert.Equal(501, stats.OutsideRange);
        Assert.Equal(65L, stats.LargestChange);
        Assert.Empty(users.ChangeTracker.Entries());
        Assert.Equal(501, await users.Users.CountAsync(u => u.TrustScore == 115));
    }

    [Fact]
    public async Task BlindReviewsStayPrivateAndReversibleModerationRecomputesTheReviewedProfile()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var name = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<IdentityDbContext>(o => o.UseInMemoryDatabase(name));
        builder.Services.AddDbContext<LeasingDbContext>(o => o.UseInMemoryDatabase(name + "-reviews"));
        builder.Services.AddScoped<ITrustScoreService, TrustScoreService>();
        builder.Services.AddSingleton(Mock.Of<IAuditLogService>());
        builder.Services.AddAuthorization(options =>
        {
            foreach (var permission in new[] { PermissionCodes.ReviewsRead, PermissionCodes.ReviewsModerate, PermissionCodes.ReviewsDelete })
                options.AddPolicy(AdminAuthorizationExtensions.PolicyName(permission), policy => policy.RequireAuthenticatedUser());
        });
        await using var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, name)], "test"));
            await next();
        });
        app.UseAuthorization();
        app.MapAdminTicketsReviewsEndpoints();
        await app.StartAsync();
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var reviews = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
        var user = new User { Id = Guid.NewGuid(), IsAddressVerified = true, TrustScore = 60 };
        users.Users.Add(user);
        var review = Published(user.Id, 1);
        review.Status = ReviewStatus.Submitted;
        review.Comment = "Conteúdo reservado";
        review.PublishedAt = null;
        reviews.Reviews.Add(review);
        await reviews.SaveChangesAsync();
        await users.SaveChangesAsync();
        using var http = app.GetTestClient();
        var route = $"/api/admin/reviews/{review.Id}";
        async Task Check(int expected) =>
            Assert.Equal(expected, (await users.Users.AsNoTracking().SingleAsync()).TrustScore);
        var list = await http.GetStringAsync("/api/admin/reviews/?page=1&pageSize=10");
        Assert.DoesNotContain("reservado", list);
        Assert.Contains("\"rating\":null", list);
        const string reason = "Dados pessoais";
        var version = 0;
        Task<HttpResponseMessage> Moderate(string status) =>
            http.PostAsJsonAsync(route + "/moderate", new { status, reason, version });
        Task<HttpResponseMessage> Remove() => http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, route)
            { Content = JsonContent.Create(new { reason, version }) });
        Assert.Equal(HttpStatusCode.Conflict, (await Moderate("Published")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Remove()).StatusCode);
        await Check(60);

        review.Status = ReviewStatus.Published;
        review.PublishedAt = DateTime.UtcNow;
        await reviews.SaveReviewsAsync(new TrustScoreService(users, reviews));
        await Check(45);
        Assert.Equal(HttpStatusCode.Conflict, (await Moderate("Pending")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(route + "/moderate", new { status = "Hidden" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Moderate("Hidden")).StatusCode);
        await Check(60);
        version++;
        Assert.Equal(HttpStatusCode.NoContent, (await Moderate("Published")).StatusCode);
        await Check(45);
        version++;
        Assert.Equal(HttpStatusCode.NoContent, (await Remove()).StatusCode);
        var retained = await reviews.Reviews.AsNoTracking().SingleAsync();
        Assert.Equal(ReviewStatus.Hidden, retained.Status);
        Assert.Equal(review.PublishedAt, retained.PublishedAt);
        await Check(60);
    }
}
