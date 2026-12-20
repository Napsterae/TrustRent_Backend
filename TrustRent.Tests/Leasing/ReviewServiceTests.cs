using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Tests.Leasing;

public class ReviewServiceTests
{
    private readonly Mock<ITrustScoreService> _scores = new();
    private readonly Mock<IUserService> _userServiceMock;
    private readonly Mock<INotificationService> _notificationMock;

    public ReviewServiceTests()
    {
        _userServiceMock = new Mock<IUserService>();
        _notificationMock = new Mock<INotificationService>();

        _userServiceMock.Setup(s => s.GetProfileAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid userId) => new User
            {
                Id = userId,
                Name = $"User {userId:N}"[..12],
                Email = $"{userId:N}@example.com",
                TrustScore = 50
            });
        _scores.Setup(s => s.RecalculateAsync(It.IsAny<Guid>()))
            .Returns(Task.CompletedTask);
    }

    private (ReviewService Service, LeasingDbContext Context) CreateService()
    {
        var options = new DbContextOptionsBuilder<LeasingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new LeasingDbContext(options);
        var logger = new Mock<ILogger<ReviewService>>();

        return (
            new ReviewService(context, _userServiceMock.Object, _notificationMock.Object, logger.Object, _scores.Object),
            context);
    }

    [Fact]
    public async Task SubmitReviewAsync_WhenPairPublishes_NotifiesBothReviewedUsers()
    {
        var (service, context) = CreateService();
        var pairId = Guid.NewGuid();
        var reviewerId = Guid.NewGuid();
        var otherReviewerId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        context.Reviews.AddRange(
            new Review
            {
                Id = Guid.NewGuid(),
                PairId = pairId,
                ReviewerId = reviewerId,
                ReviewedUserId = otherReviewerId,
                LeaseId = leaseId,
                Type = ReviewType.LeaseReview,
                Status = ReviewStatus.Pending,
                ExpiresAt = DateTime.UtcNow.AddDays(5)
            },
            new Review
            {
                Id = Guid.NewGuid(),
                PairId = pairId,
                ReviewerId = otherReviewerId,
                ReviewedUserId = reviewerId,
                LeaseId = leaseId,
                Type = ReviewType.LeaseReview,
                Status = ReviewStatus.Submitted,
                Rating = 4,
                SubmittedAt = DateTime.UtcNow.AddMinutes(-10),
                ExpiresAt = DateTime.UtcNow.AddDays(5)
            });
        await context.SaveChangesAsync();

        var response = await service.SubmitReviewAsync(reviewerId, new CreateReviewRequest
        {
            PairId = pairId,
            Rating = 5,
            Comment = "Tudo impecável"
        });

        Assert.Equal("Published", response.Status);
        _scores.Verify(s => s.RecalculateAsync(reviewerId), Times.Once);
        _scores.Verify(s => s.RecalculateAsync(otherReviewerId), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(otherReviewerId, "review", It.Is<string>(s => s.Contains("arrendamento")), leaseId), Times.Once);
        _notificationMock.Verify(n => n.SendNotificationAsync(reviewerId, "review", It.Is<string>(s => s.Contains("arrendamento")), leaseId), Times.Once);

        context.Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Expiry_DoesNotCloseAnOpenWindowOrRevealAnUnpairedSubmission(bool mismatched)
    {
        var (service, context) = CreateService();
        using var db = context;
        var first = new Review
        {
            Id = Guid.NewGuid(), ReviewerId = Guid.NewGuid(), ReviewedUserId = Guid.NewGuid(),
            LeaseId = Guid.NewGuid(), PairId = Guid.NewGuid(), Rating = 1, Status = ReviewStatus.Submitted,
            ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
        };
        var second = new Review
        {
            Id = Guid.NewGuid(), ReviewerId = first.ReviewedUserId, ReviewedUserId = first.ReviewerId,
            LeaseId = mismatched ? Guid.NewGuid() : first.LeaseId, PairId = first.PairId,
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        db.AddRange(first, second);
        await db.SaveChangesAsync();

        await service.ProcessExpiredReviewsAsync();
        Assert.Equal(ReviewStatus.Pending, second.Status);
        Assert.Equal(ReviewStatus.Submitted, first.Status);
        Assert.Empty(await service.GetPublicReviewsForUserAsync(second.ReviewerId));
        _scores.Verify(s => s.RecalculateAsync(It.IsAny<Guid>()), Times.Never);

        var request = new CreateReviewRequest { PairId = first.PairId, Rating = 5 };
        if (mismatched)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.SubmitReviewAsync(second.ReviewerId, request));
            second.ExpiresAt = first.ExpiresAt;
            await db.SaveChangesAsync();
            await service.ProcessExpiredReviewsAsync();
            Assert.Equal(ReviewStatus.Submitted, first.Status);
            return;
        }

        await service.SubmitReviewAsync(second.ReviewerId, request);
        Assert.All(db.Reviews, review => Assert.Equal(ReviewStatus.Published, review.Status));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.SubmitReviewAsync(second.ReviewerId, request));
        Assert.Equal(5, second.Rating);
    }

    [Fact]
    public async Task Summary_IgnoresInvalidHistoricalRatings()
    {
        var (service, context) = CreateService();
        using var db = context;
        var user = Guid.NewGuid();
        foreach (var rating in new[] { 0, 3, 6 })
            db.Add(new Review { Id = Guid.NewGuid(), ReviewedUserId = user, Status = ReviewStatus.Published, Rating = rating });
        await db.SaveChangesAsync();
        var summary = await service.GetReviewSummaryForUserAsync(user);
        Assert.Equal(1, summary.TotalReviews);
        Assert.Equal(3, summary.AverageRating);
        Assert.Equal(new[] { 0, 0, 1, 0, 0 }, summary.StarBreakdown);
    }

    [Fact]
    public async Task LeaseDispute_SuspendsTrustPublicationUntilResolution()
    {
        var (service, context) = CreateService();
        using var db = context;
        var item = new LeaseDispute { LeaseId = Guid.NewGuid(), HoldFrom = DateTime.UtcNow.Date };
        var review = new Review
        {
            Id = Guid.NewGuid(), PairId = Guid.NewGuid(), LeaseId = item.LeaseId,
            ReviewedUserId = Guid.NewGuid(), Type = ReviewType.LeaseReview, Rating = 1,
            Status = ReviewStatus.Submitted, ExpiresAt = DateTime.UtcNow.AddDays(-1)
        };
        db.AddRange(item, review);
        await db.SaveChangesAsync();
        await service.ProcessExpiredReviewsAsync();
        Assert.Equal(ReviewStatus.Submitted, review.Status);
        _scores.Verify(s => s.RecalculateAsync(It.IsAny<Guid>()), Times.Never);
        item.ResolvedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await service.ProcessExpiredReviewsAsync();
        Assert.Equal(ReviewStatus.Published, review.Status);
        _scores.Verify(s => s.RecalculateAsync(review.ReviewedUserId), Times.Once);
    }

    [Fact]
    public async Task ProcessExpiredReviewsAsync_PublishesSubmittedReviewsAndNotifiesReviewedUser()
    {
        var (service, context) = CreateService();
        var pairId = Guid.NewGuid();
        var reviewedUserId = Guid.NewGuid();
        var ticketId = Guid.NewGuid();
        var authorId = Guid.NewGuid();

        context.Reviews.AddRange(
            new Review
            {
                Id = Guid.NewGuid(),
                PairId = pairId,
                ReviewerId = authorId,
                ReviewedUserId = reviewedUserId,
                TicketId = ticketId,
                Type = ReviewType.TicketReview,
                Status = ReviewStatus.Submitted,
                Rating = 4,
                SubmittedAt = DateTime.UtcNow.AddDays(-1),
                ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
            },
            new Review
            {
                Id = Guid.NewGuid(),
                PairId = pairId,
                ReviewerId = reviewedUserId,
                ReviewedUserId = authorId,
                TicketId = ticketId,
                Type = ReviewType.TicketReview,
                Status = ReviewStatus.Pending,
                ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
            });
        await context.SaveChangesAsync();

        await service.ProcessExpiredReviewsAsync();

        await service.ProcessExpiredReviewsAsync();
        _scores.Verify(s => s.RecalculateAsync(reviewedUserId), Times.Once);

        var reviews = await context.Reviews.Where(r => r.PairId == pairId).OrderBy(r => r.Status).ToListAsync();
        Assert.Contains(reviews, r => r.ReviewedUserId == reviewedUserId && r.Status == ReviewStatus.Published);
        Assert.Contains(reviews, r => r.Status == ReviewStatus.Expired);
        _notificationMock.Verify(n => n.SendNotificationAsync(reviewedUserId, "review", It.Is<string>(s => s.Contains("ticket")), ticketId), Times.Once);

        context.Dispose();
    }
}