namespace TrustRent.Modules.Leasing.Models;

/// <summary>
/// Registo de cada pagamento processado pelo Stripe.
/// </summary>
public class Payment
{
    public Guid Id { get; set; }
    public Guid LeaseId { get; set; }
    public Guid TenantId { get; set; }
    public Guid LandlordId { get; set; }

    // Stripe IDs
    public string StripePaymentIntentId { get; set; } = string.Empty;
    public string? StripeTransferId { get; set; }

    // Provider totals are snapshots of the original charge, never additional receipts.
    public string? StripeDestination { get; set; }
    public decimal RefundedAmount { get; set; }
    // The processor cost is unknown until Stripe provides the charge's balance transaction.
    public decimal? ProcessorCost { get; set; }
    public decimal FeeRefunded { get; set; }
    public decimal TransferReversed { get; set; }
    public string? DisputeStatus { get; set; }
    public decimal DisputedAmount { get; set; }
    public decimal DisputeDebits { get; set; }
    public Guid? ExitOriginalId { get; set; }
    public DateTime? FailedRefundVerifiedAt { get; set; }
    public bool RequiresReconciliation { get; set; }

    // Tipo de pagamento
    public PaymentType Type { get; set; }

    // Immutable rent allocation. RentAmount is the expected current share, not the gross checkout.
    public DateOnly? BillingMonth { get; set; }
    public DateOnly? RentDueOn { get; set; }
    public DateOnly? FirstAdvanceMonth { get; set; }
    public int? AdvanceMonths { get; set; }
    public decimal? AmountReceived { get; set; }

    // Valores (em euros)
    // Verified repair costs offset against this share, excluded from Stripe cash totals.
    public decimal RepairOffset { get; set; }
    public decimal Amount { get; set; }          // Total cobrado ao inquilino
    public decimal ActivationDiscount { get; set; }
    public decimal PlatformFee { get; set; }     // Taxa da plataforma
    public decimal LandlordAmount { get; set; }  // Valor recebido pelo proprietário
    public decimal RentAmount { get; set; }       // Parcela de renda corrente
    public decimal DepositAmount { get; set; }    // Parcela de caução
    public decimal AdvanceRentAmount { get; set; } // Parcela de renda antecipada
    public string Currency { get; set; } = "eur";

    // Estado
    public PaymentStatus Status { get; set; } = PaymentStatus.Pending;
    public string? FailureReason { get; set; }
    public string? Metadata { get; set; } // JSON com breakdown para referência

    // Idempotency — prevents duplicate charges if connection drops between Stripe call and DB save
    public string? IdempotencyKey { get; set; }

    // Retry tracking — 0 = initial attempt, 1-3 = retry attempts
    public int RetryAttempt { get; set; } = 0;

    // Legacy marker only. A failed attempt cannot establish personal lateness.
    public DateTime? MarkedLateAt { get; set; }

    // The attempt start (or verified charge creation) is distinct from callback delivery.
    public DateTime? InitiatedAt { get; set; }
    public DateTime? ProviderConfirmedAt { get; set; }
    public DateTime? WebhookReceivedAt { get; set; }

    // First local success recording for rent. Never use callback latency to infer lateness.
    public DateTime? PaidAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public enum PaymentType
{
    InitialPayment,    // Pagamento inicial (renda + antecipada + caução)
    MonthlyRent,       // Renda mensal recorrente
    DepositRefund,     // Reembolso de caução
    MonthlyRentRefund, // Reembolso de renda mensal
    MutualExitRefund
}

public enum PaymentStatus
{
    Pending,
    Processing,
    Succeeded,
    Failed,
    Refunded,
    PartiallyRefunded
}
