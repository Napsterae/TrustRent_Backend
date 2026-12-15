namespace TrustRent.Modules.Leasing.Models;

// Each correction is a new revision. A sender's declaration is never a verified receipt.
public sealed class NoticeDelivery
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid CommunicationId { get; init; }
    public Guid ActorId { get; init; }
    public Guid RecipientId { get; init; }
    public int Revision { get; init; }
    public DateTime RecordedAt { get; init; }
    public DateOnly ServedOn { get; init; }
    public required string Method { get; init; }
    public required string Reference { get; init; }
    public required string DeliveredContent { get; init; }
    public required string ContentHash { get; init; }
    public required string Declaration { get; init; }
    public string? RecipientDeclaration { get; init; }
    public string? CorrectionReason { get; init; }
    public LegalCommunicationLog Communication { get; init; } = null!;
}
