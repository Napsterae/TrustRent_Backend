using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Contracts.DTOs;

// PlatformFee/LandlordAmount are role-filtered: null for tenant callers
// (tenants must not see the platform fee), populated for landlord callers.
public record PaymentDto(
    Guid Id,
    Guid LeaseId,
    PaymentType Type,
    decimal Amount,
    decimal? PlatformFee,
    decimal? LandlordAmount,
    decimal RentAmount,
    decimal DepositAmount,
    decimal AdvanceRentAmount,
    string Currency,
    PaymentStatus Status,
    string? FailureReason,
    DateTime? PaidAt,
    DateTime CreatedAt,
    string? StripePaymentIntentId,
    int RetryAttempt,
    DateTime? UpdatedAt,
    string? BillingPeriod,
    bool CollectionHeld = false,
    bool Voluntary = false,
    decimal? ActivationDiscount = null,
    decimal RefundedAmount = 0,
    decimal? FeeRefunded = null,
    decimal? TransferReversed = null,
    string? DisputeStatus = null,
    decimal DisputedAmount = 0,
    bool RequiresReconciliation = false,
    bool IsPayer = false,
    DateOnly? RentDueOn = null,
    DateOnly? FirstAdvanceMonth = null,
    int? AdvanceMonths = null,
    decimal? AmountReceived = null,
    DateTime? InitiatedAt = null,
    DateTime? ProviderConfirmedAt = null,
    DateTime? WebhookReceivedAt = null,
    DateTime? RecordedAt = null,
    decimal RepairOffset = 0
);

// PlatformFee/LandlordReceives are role-filtered: null for tenant callers,
// populated for landlord callers.
public record PaymentBreakdownDto(
    decimal MonthlyRent,
    decimal AdvanceRent,
    int AdvanceRentMonths,
    decimal Deposit,
    decimal? PlatformFee,
    decimal Total,
    decimal? LandlordReceives,
    Guid? ExistingInitialPaymentId = null,
    bool NeedsReview = false
);

public record ServicePricingDto(string Version, decimal SetupFee, decimal MonthlyFee, decimal MonthlyDiscount,
    decimal Used, decimal Reserved, decimal Available, DateTime? PaidAt, DateTime? EndedAt,
    string Conditions, string Consent, DateTime? AcceptedAt, decimal? EstimatedFees = null,
    decimal? EstimatedDiscount = null, int? RegularMonths = null, string? StartRequest = null,
    string? OfferText = null, string? OfferHash = null, ManagementReceiptDto? Acceptance = null,
    ManagementReceiptDto? Withdrawal = null, string? AccountName = null, string? AccountEmail = null,
    bool PaymentStarted = false, decimal? GuaranteeLimit = null, DateOnly? GuaranteeThrough = null, decimal UnusedAtClosure = 0,
    decimal CreditApplied = 0, decimal? AmountDue = null, string? CreditReference = null,
    List<ActivationCreditDto>? Credits = null, bool? PayoutReady = null, string? OwnershipIssue = null);

public record ActivationCreditDto(Guid Id, decimal Amount, string State, DateTime ExpiresAt);

public record ManagementReceiptDto(string Body, string Hash, DateTime RecordedAt, DateTime? SentAt, DateTime? ReviewedAt);

public record CreatePaymentDto(
    string? PaymentMethodId,
    bool SavePaymentMethod
);

public record PaymentClientSecretDto(
    string ClientSecret,
    Guid PaymentId,
    decimal Amount,
    string Currency,
    string? Status = null,
    ManagementReceiptDto? Acceptance = null
);
