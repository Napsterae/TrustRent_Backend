using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Communications;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public class ReviewService : IReviewService
{
    private readonly ITrustScoreService _scores;
    private readonly TimeProvider _clock;
    private readonly LeasingDbContext _db;
    private readonly IUserService _userService;
    private readonly INotificationService _notificationService;
    private readonly ILogger<ReviewService> _logger;
    private readonly ICommunicationContentService? _communicationContentService;
    private readonly IEmailService? _emailService;
    private readonly IConfiguration? _configuration;

    public ReviewService(
        LeasingDbContext db,
        IUserService userService,
        INotificationService notificationService,
        ILogger<ReviewService> logger,
        ITrustScoreService scores,
        ICommunicationContentService? communicationContentService = null,
        IEmailService? emailService = null,
        IConfiguration? configuration = null,
        TimeProvider? clock = null)
    {
        _scores = scores;
        _clock = clock ?? TimeProvider.System;
        _db = db;
        _userService = userService;
        _notificationService = notificationService;
        _logger = logger;
        _communicationContentService = communicationContentService;
        _emailService = emailService;
        _configuration = configuration;
    }

    public async Task<ReviewResponse> SubmitReviewAsync(Guid userId, CreateReviewRequest request)
    {
        if (request.Rating < 1 || request.Rating > 5)
            throw new ArgumentException("A classificação deve ser entre 1 e 5.");

        if (request.Comment?.Length > 2000)
            throw new ArgumentException("O comentário pode ter até 2000 caracteres.");

        await using var tx = _db.Database.IsNpgsql() && _db.Database.CurrentTransaction == null
            ? await _db.Database.BeginTransactionAsync() : null;
        var pair = await LoadPairAsync(request.PairId);
        var review = pair.FirstOrDefault(r => r.ReviewerId == userId && r.Status == ReviewStatus.Pending);

        if (review == null)
            throw new KeyNotFoundException("Review pendente não encontrada.");

        if (!IsReciprocal(pair))
            throw new InvalidOperationException("Não foi possível validar o par de avaliações.");
        var now = _clock.GetUtcNow().UtcDateTime;
        if (review.ExpiresAt <= now)
            throw new InvalidOperationException("O prazo para submeter esta review expirou.");

        review.Rating = request.Rating;
        review.Comment = request.Comment;
        review.Status = ReviewStatus.Submitted;
        review.SubmittedAt = now;

        var pairedReview = pair.Single(r => r.Id != review.Id);
        if (pairedReview.Status == ReviewStatus.Submitted && pairedReview.Rating is >= 1 and <= 5 &&
            !(review.LeaseId is Guid leaseId && await RentDisputePolicy.PendingAsync(_db, leaseId)))
        {
            // Both submitted — publish both
            review.Status = ReviewStatus.Published;
            review.PublishedAt = now;
            pairedReview.Status = ReviewStatus.Published;
            pairedReview.PublishedAt = now;

            _logger.LogInformation("Review pair {PairId} published — both reviews submitted", request.PairId);
        }

        await _db.SaveReviewsAsync(_scores);
        if (tx != null) await tx.CommitAsync();
        if (review.Status == ReviewStatus.Published)
        {
            await NotifyReviewPublishedAsync(review);
            await NotifyReviewPublishedAsync(pairedReview);
        }

        return await MapToResponseAsync(review);
    }

    public async Task<IEnumerable<ReviewResponse>> GetPublicReviewsForUserAsync(Guid userId)
    {
        var reviews = await _db.Reviews
            .Where(r => r.ReviewedUserId == userId && r.Status == ReviewStatus.Published && r.Rating >= 1 && r.Rating <= 5)
            .OrderByDescending(r => r.PublishedAt)
            .ToListAsync();

        var responses = new List<ReviewResponse>();
        foreach (var r in reviews)
            responses.Add(await MapToResponseAsync(r));

        return responses;
    }

    public async Task<UserReviewSummary> GetReviewSummaryForUserAsync(Guid userId)
    {
        var reviews = await _db.Reviews
            .Where(r => r.ReviewedUserId == userId && r.Status == ReviewStatus.Published && r.Rating >= 1 && r.Rating <= 5)
            .ToListAsync();

        var summary = new UserReviewSummary
        {
            UserId = userId,
            TotalReviews = reviews.Count,
            AverageRating = reviews.Count > 0 ? reviews.Average(r => r.Rating) : 0,
            StarBreakdown = new int[5]
        };

        foreach (var r in reviews)
            summary.StarBreakdown[r.Rating - 1]++;

        var leaseReviews = reviews.Where(r => r.Type == ReviewType.LeaseReview).ToList();
        var ticketReviews = reviews.Where(r => r.Type == ReviewType.TicketReview).ToList();

        summary.LeaseReviewCount = leaseReviews.Count;
        summary.TicketReviewCount = ticketReviews.Count;
        summary.AverageLeaseRating = leaseReviews.Count > 0 ? leaseReviews.Average(r => r.Rating) : null;
        summary.AverageTicketRating = ticketReviews.Count > 0 ? ticketReviews.Average(r => r.Rating) : null;

        return summary;
    }

    public async Task<IEnumerable<PendingReviewResponse>> GetPendingReviewsForUserAsync(Guid userId)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var reviews = await _db.Reviews
            .Where(r => r.ReviewerId == userId && r.Status == ReviewStatus.Pending && r.ExpiresAt > now)
            .OrderBy(r => r.ExpiresAt)
            .ToListAsync();

        var responses = new List<PendingReviewResponse>();
        foreach (var r in reviews)
        {
            var reviewedUser = await _userService.GetProfileAsync(r.ReviewedUserId);
            responses.Add(new PendingReviewResponse
            {
                PairId = r.PairId,
                LeaseId = r.LeaseId,
                TicketId = r.TicketId,
                ReviewedUserId = r.ReviewedUserId,
                ReviewedUserName = reviewedUser?.Name ?? "Utilizador",
                ReviewedUserProfilePictureUrl = reviewedUser?.ProfilePictureUrl,
                Type = r.Type.ToString(),
                ExpiresAt = r.ExpiresAt,
                CreatedAt = r.CreatedAt
            });
        }

        return responses;
    }

    public async Task<IEnumerable<ReviewResponse>> GetReviewsByLeaseAsync(Guid leaseId, Guid userId)
    {
        var reviews = await _db.Reviews
            .Where(r => r.LeaseId == leaseId && (r.ReviewerId == userId || r.ReviewedUserId == userId) && r.Status == ReviewStatus.Published && r.Rating >= 1 && r.Rating <= 5)
            .OrderByDescending(r => r.PublishedAt)
            .ToListAsync();

        var responses = new List<ReviewResponse>();
        foreach (var r in reviews)
            responses.Add(await MapToResponseAsync(r));

        return responses;
    }

    public async Task<IEnumerable<ReviewResponse>> GetReviewsByTicketAsync(Guid ticketId, Guid userId)
    {
        var reviews = await _db.Reviews
            .Where(r => r.TicketId == ticketId && (r.ReviewerId == userId || r.ReviewedUserId == userId) && r.Status == ReviewStatus.Published && r.Rating >= 1 && r.Rating <= 5)
            .OrderByDescending(r => r.PublishedAt)
            .ToListAsync();

        var responses = new List<ReviewResponse>();
        foreach (var r in reviews)
            responses.Add(await MapToResponseAsync(r));

        return responses;
    }

    public static bool QuarterlyReviewDue(Lease lease, DateTime today)
    {
        today = NoticeDeliveryRules.LocalDate(today).ToDateTime(TimeOnly.MinValue);
        if (lease.Status != LeaseStatus.Active || lease.ManagementEndedAt.HasValue || today.Date >= lease.EndDate.Date)
            return false;

        var start = lease.StartDate.Date;
        var months = (today.Year - start.Year) * 12 + today.Month - start.Month;
        if (months < 3) return false;
        var anniversary = start.AddMonths(months / 3 * 3);
        return (today.Date - anniversary).Days is >= 0 and <= 7;
    }

    public async Task CreateLeaseReviewPairAsync(Guid leaseId)
    {
        var lease = await _db.Leases.FindAsync(leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");
        var now = _clock.GetUtcNow().UtcDateTime;
        var returned = lease.Status is LeaseStatus.Expired or LeaseStatus.TerminatedEarly &&
            HandoverPolicy.Confirmed(lease);
        if ((!returned && !QuarterlyReviewDue(lease, now)) || await HandoverPolicy.UnderReviewAsync(_db, leaseId))
            return;

        var pairId = Guid.NewGuid();
        var expiresAt = now.AddDays(10);

        // A published or expired pair still counts for this period.
        var existingRecent = await _db.Reviews.AnyAsync(r => r.LeaseId == leaseId &&
            r.Type == ReviewType.LeaseReview && r.CreatedAt > now.AddDays(-80));

        if (existingRecent)
        {
            _logger.LogInformation("Skipping lease review creation for {LeaseId} — recent pair exists", leaseId);
            return;
        }

        var landlordReview = new Review
        {
            Id = Guid.NewGuid(),
            ReviewerId = lease.LandlordId,
            ReviewedUserId = lease.TenantId,
            LeaseId = leaseId,
            CreatedAt = now,
            Type = ReviewType.LeaseReview,
            PairId = pairId,
            ExpiresAt = expiresAt
        };

        var tenantReview = new Review
        {
            Id = Guid.NewGuid(),
            ReviewerId = lease.TenantId,
            ReviewedUserId = lease.LandlordId,
            LeaseId = leaseId,
            CreatedAt = now,
            Type = ReviewType.LeaseReview,
            PairId = pairId,
            ExpiresAt = expiresAt
        };

        _db.Reviews.AddRange(landlordReview, tenantReview);
        await _db.SaveChangesAsync();

        await _notificationService.SendNotificationAsync(
            lease.LandlordId, "ReviewRequest",
            "É hora de avaliar o seu inquilino! Tem 10 dias para submeter a sua avaliação.",
            leaseId);

        await _notificationService.SendNotificationAsync(
            lease.TenantId, "ReviewRequest",
            "É hora de avaliar o seu senhorio! Tem 10 dias para submeter a sua avaliação.",
            leaseId);

        await TrySendPendingReviewEmailAsync(lease.LandlordId, lease.TenantId, ReviewType.LeaseReview, expiresAt);
        await TrySendPendingReviewEmailAsync(lease.TenantId, lease.LandlordId, ReviewType.LeaseReview, expiresAt);

        _logger.LogInformation("Created lease review pair {PairId} for lease {LeaseId}", pairId, leaseId);
    }

    public async Task CreateTicketReviewPairAsync(Guid ticketId)
    {
        var ticket = await _db.Tickets.FindAsync(ticketId)
            ?? throw new KeyNotFoundException("Ticket não encontrado.");

        // Check if reviews already exist for this ticket
        var existingReviews = await _db.Reviews.AnyAsync(r => r.TicketId == ticketId);
        if (existingReviews)
        {
            _logger.LogInformation("Skipping ticket review creation for {TicketId} — already exists", ticketId);
            return;
        }

        var pairId = Guid.NewGuid();
        var expiresAt = DateTime.UtcNow.AddDays(10);

        var landlordReview = new Review
        {
            Id = Guid.NewGuid(),
            ReviewerId = ticket.LandlordId,
            ReviewedUserId = ticket.TenantId,
            TicketId = ticketId,
            Type = ReviewType.TicketReview,
            PairId = pairId,
            ExpiresAt = expiresAt
        };

        var tenantReview = new Review
        {
            Id = Guid.NewGuid(),
            ReviewerId = ticket.TenantId,
            ReviewedUserId = ticket.LandlordId,
            TicketId = ticketId,
            Type = ReviewType.TicketReview,
            PairId = pairId,
            ExpiresAt = expiresAt
        };

        _db.Reviews.AddRange(landlordReview, tenantReview);
        await _db.SaveChangesAsync();

        await _notificationService.SendNotificationAsync(
            ticket.LandlordId, "ReviewRequest",
            $"O ticket \"{ticket.Title}\" foi encerrado. Avalie o processo! Tem 10 dias.",
            ticketId);

        await _notificationService.SendNotificationAsync(
            ticket.TenantId, "ReviewRequest",
            $"O ticket \"{ticket.Title}\" foi encerrado. Avalie o processo! Tem 10 dias.",
            ticketId);

        await TrySendPendingReviewEmailAsync(ticket.LandlordId, ticket.TenantId, ReviewType.TicketReview, expiresAt);
        await TrySendPendingReviewEmailAsync(ticket.TenantId, ticket.LandlordId, ReviewType.TicketReview, expiresAt);

        _logger.LogInformation("Created ticket review pair {PairId} for ticket {TicketId}", pairId, ticketId);
    }

    private async Task TrySendPendingReviewEmailAsync(Guid recipientId, Guid counterpartyId, ReviewType reviewType, DateTime expiresAt)
    {
        if (_communicationContentService is null || _emailService is null)
            return;

        var recipient = await _userService.GetProfileAsync(recipientId);
        var counterparty = await _userService.GetProfileAsync(counterpartyId);
        if (recipient is null || string.IsNullOrWhiteSpace(recipient.Email))
            return;

        var renderedTemplate = await _communicationContentService.RenderEmailTemplateAsync(
            CommunicationEmailTemplateKeys.ReviewPending,
            new Dictionary<string, string?>
            {
                ["CounterpartyName"] = counterparty?.Name ?? "a contraparte",
                ["ReviewContextLabel"] = reviewType == ReviewType.TicketReview ? "ticket" : "arrendamento",
                ["ReviewDeadline"] = expiresAt.ToLocalTime().ToString("dd/MM/yyyy"),
                ["ReviewUrl"] = BuildFrontendUrl("/reviews")
            });

        await _emailService.SendEmailAsync(recipient.Email, renderedTemplate.Subject, renderedTemplate.BodyHtml);
    }

    private string BuildFrontendUrl(string relativePath)
    {
        var frontendBaseUrl = _configuration?["Frontend:BaseUrl"]
            ?? _configuration?["App:FrontendBaseUrl"]
            ?? "http://localhost:5173";

        return $"{frontendBaseUrl.TrimEnd('/')}/{relativePath.TrimStart('/')}";
    }

    // Submissions and expiry must see the latest state of both rows in a consistent order.
    private Task<List<Review>> LoadPairAsync(Guid pairId) => _db.Database.IsNpgsql()
        ? _db.Reviews.FromSqlInterpolated(
            $"""SELECT * FROM leasing."Reviews" WHERE "PairId" = {pairId} ORDER BY "Id" FOR UPDATE""").ToListAsync()
        : _db.Reviews.Where(r => r.PairId == pairId).ToListAsync();

    private static bool IsReciprocal(List<Review> pair) =>
        pair.Count == 2 && pair[0].ReviewerId != pair[0].ReviewedUserId &&
        pair[0].ReviewerId == pair[1].ReviewedUserId && pair[0].ReviewedUserId == pair[1].ReviewerId &&
        pair[0].LeaseId == pair[1].LeaseId && pair[0].TicketId == pair[1].TicketId && pair[0].Type == pair[1].Type;

    public async Task ProcessExpiredReviewsAsync()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var newlyPublishedReviews = new List<Review>();

        // Find all pairs where at least one review has expired
        var expiredPairIds = await _db.Reviews
            .Where(r => (r.Status == ReviewStatus.Pending || r.Status == ReviewStatus.Submitted)
                && r.ExpiresAt <= now)
            .Select(r => r.PairId)
            .Distinct()
            .ToListAsync();

        foreach (var pairId in expiredPairIds)
        {
            await using var tx = _db.Database.IsNpgsql() && _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync() : null;
            var pair = await LoadPairAsync(pairId);
            if (pair.Count > 1 && !IsReciprocal(pair))
            {
                _logger.LogWarning("Skipping mismatched review pair {PairId}", pairId);
                continue;
            }

            if (pair.FirstOrDefault()?.LeaseId is Guid leaseId && await RentDisputePolicy.PendingAsync(_db, leaseId))
                continue;

            foreach (var review in pair.Where(r => r.Status == ReviewStatus.Pending && r.ExpiresAt <= now))
                review.Status = ReviewStatus.Expired;

            if (!pair.Any(r => r.Status == ReviewStatus.Pending))
            {
                foreach (var review in pair.Where(r => r.Status == ReviewStatus.Submitted &&
                    r.ExpiresAt <= now && r.Rating is >= 1 and <= 5))
                {
                    review.Status = ReviewStatus.Published;
                    review.PublishedAt = now;
                    newlyPublishedReviews.Add(review);
                }
            }

            await _db.SaveReviewsAsync(_scores);
            if (tx != null) await tx.CommitAsync();
        }

        foreach (var review in newlyPublishedReviews)
        {
            await NotifyReviewPublishedAsync(review);
        }
    }

    private async Task NotifyReviewPublishedAsync(Review review)
    {
        var contextLabel = review.Type == ReviewType.TicketReview ? "ticket" : "arrendamento";
        await _notificationService.SendNotificationAsync(
            review.ReviewedUserId,
            "review",
            $"Uma nova avaliação do teu {contextLabel} já está publicada no teu perfil.",
            review.LeaseId ?? review.TicketId);
    }

    private async Task<ReviewResponse> MapToResponseAsync(Review review)
    {
        var reviewer = await _userService.GetProfileAsync(review.ReviewerId);
        var reviewed = await _userService.GetProfileAsync(review.ReviewedUserId);

        return new ReviewResponse
        {
            Id = review.Id,
            ReviewerId = review.ReviewerId,
            ReviewerName = reviewer?.Name ?? "Utilizador",
            ReviewerProfilePictureUrl = reviewer?.ProfilePictureUrl,
            ReviewedUserId = review.ReviewedUserId,
            ReviewedUserName = reviewed?.Name ?? "Utilizador",
            LeaseId = review.LeaseId,
            TicketId = review.TicketId,
            Rating = review.Rating,
            Comment = review.Comment,
            Reply = review.ReplyHidden ? null : review.Reply,
            Type = review.Type.ToString(),
            Status = review.Status.ToString(),
            CreatedAt = review.CreatedAt,
            PublishedAt = review.PublishedAt
        };
    }
}
