using System.ComponentModel.DataAnnotations;

namespace TrustRent.Modules.Leasing.Models;

public enum LegalStatus { ConflictCheck, AwaitingRelease, Shared, Closed }

public sealed class LegalRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LeaseId { get; set; }
    public Guid RequesterId { get; set; }
    public Guid LawyerId { get; set; }
    public string Topic { get; set; } = "";
    public string Brief { get; set; } = "";
    public LegalStatus Status { get; set; }
    public bool IncludeContract { get; set; }
    public bool IncludePayments { get; set; }
    // A grant for an active tenancy must never become a grant for a past tenancy.
    public bool Historical { get; set; }
    public Guid? PendingConsultationId { get; set; }
    public Guid? PendingFeeId { get; set; }
    public Guid? AgreedFeeId { get; set; }
    public DateTime? ConsultationAtUtc { get; set; }
    public string? Progress { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public DateTime? ClosedAt { get; set; }
    [ConcurrencyCheck] public Guid Revision { get; set; } = Guid.NewGuid();
}

public sealed class LegalAccess
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RequestId { get; set; }
    public Guid ActorId { get; set; }
    public string Action { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class LegalEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RequestId { get; set; }
    public bool FromLawyer { get; set; }
    public string Kind { get; set; } = "";
    public string Content { get; set; } = "";
    public Guid? ProposalId { get; set; }
    public int? FeeCents { get; set; }
    public DateTime? ConsultationAtUtc { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class LegalAttachment
{
    public Guid Id { get; set; }
    public string Content { get; set; } = "";
}
