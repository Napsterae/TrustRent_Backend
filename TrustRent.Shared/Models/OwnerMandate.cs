namespace TrustRent.Shared.Models;

// Each holder signs a separate, immutable property document. Never serialize this entity to clients.
public sealed class OwnerMandate
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PropertyId { get; set; }
    public Guid ManagerId { get; set; }
    public Guid Revision { get; set; }
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string Nif { get; set; } = "";
    public DateTime IssuedAt { get; set; } = DateTime.UtcNow;
    public DateTime InviteUntil { get; set; }
    public string OriginalLocator { get; set; } = "";
    public string TermsHash { get; set; } = "";
    public string? EnvelopeId { get; set; }
    public string? Recipient { get; set; }
    public DateTime? OpenedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public string? ConventionVersion { get; set; }
    public DateTime? SignedAt { get; set; }
    public string? SignedLocator { get; set; }
    public string? SignedHash { get; set; }
    public string? AuditHash { get; set; }
    public DateTime? ClosedAt { get; set; }
    public string? ClosedBy { get; set; }

    public bool Current(Guid revision, DateTime now) =>
        revision == Revision && ClosedAt == null && (SignedAt != null || InviteUntil > now);
}
