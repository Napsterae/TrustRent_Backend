using Microsoft.EntityFrameworkCore;

namespace TrustRent.Modules.Leasing.Storage;

// Retained evidence is separate from the temporary PDF and its destruction date.
[Index(nameof(ApplicationId), nameof(Purpose))]
public sealed class DocumentDelivery
{
    public Guid Id { get; set; }
    public Guid ApplicationId { get; set; }
    public Guid IssuerId { get; set; }
    public Purpose Purpose { get; set; }
    public string? CertificateBinding { get; set; }
    public DateTime SharedAt { get; set; }
    public DateTime? SupersededAt { get; set; }
    public DateTime? LockedAt { get; set; }
    public Guid? LeaseId { get; set; }
    public DocumentRecord File { get; set; } = null!;
    public List<DocumentReceipt> Receipts { get; set; } = [];
}

[PrimaryKey(nameof(DeliveryId), nameof(UserId))]
public sealed class DocumentReceipt
{
    public Guid DeliveryId { get; set; }
    public Guid UserId { get; set; }
    public DateTime? NotifiedAt { get; set; }
    public DateTime? OpenedAt { get; set; }
    public DateTime? DownloadRequestedAt { get; set; }
    public DateTime? ConfirmedAt { get; set; }
    public string? StatementVersion { get; set; }
}

public interface IDeliveryGate
{
    Task RequireBeforeActivationAsync(Guid applicationId, Guid leaseId, CancellationToken ct = default);
    Task RequireBeforeStartAsync(Guid applicationId, Guid leaseId, CancellationToken ct = default);
}
