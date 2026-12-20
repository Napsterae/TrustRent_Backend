using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace TrustRent.Modules.Leasing.Models;

public enum CreditState { Choice, Available, Reserved, Applied, RefundPending, Refunded, Review }

// Each part stays bound to its original Stripe charge and its first cancellation deadline.
[Index(nameof(LandlordId), nameof(PropertyId), nameof(State))]
[Index(nameof(State), nameof(ExpiresAt))]
[Index(nameof(ReservedFor))]
[Index(nameof(SourceLeaseId))]
[Index(nameof(RefundId), IsUnique = true)]
public sealed class ActivationCredit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SourceLeaseId { get; set; }
    public Guid LeaseId { get; set; }
    public Guid LandlordId { get; set; }
    public Guid PropertyId { get; set; }
    public Guid? ReservedFor { get; set; }
    public int Cents { get; set; }
    public CreditState State { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? RefundStartedAt { get; set; }
    public string? RefundId { get; set; }
    public string? ReviewReason { get; set; }
    [ConcurrencyCheck] public Guid Version { get; set; } = Guid.NewGuid();

    public void Move(CreditState state, DateTime now, string? reason = null)
    {
        State = state;
        UpdatedAt = now;
        Version = Guid.NewGuid();
        ReviewReason = reason;
    }
}
