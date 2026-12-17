namespace TrustRent.Modules.Leasing.Models;

// Outbox persisted in the same transaction as the verified signing event.
public sealed class SigningDelivery
{
    public Guid Id { get; set; }
    public Guid LeaseId { get; set; }
    public Guid SignerId { get; set; }
    public string EncryptedEmail { get; set; } = "";
    public bool Final { get; set; }
    public DateTime RecordedAt { get; set; }
    public DateTime RetryAt { get; set; }
    public int Attempts { get; set; }
    public DateTime? SentAt { get; set; }
}
