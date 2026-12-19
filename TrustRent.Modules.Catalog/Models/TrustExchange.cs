namespace TrustRent.Modules.Catalog.Models;

// Only digests are retained. The audience and displayed facts must match on every access.
public sealed class TrustExchange
{
    public Guid ApplicationId { get; set; }
    public bool CoTenant { get; set; }
    public Guid Version { get; set; }
    public string Participants { get; set; } = "";
    public string? OwnerGrant { get; set; }
    public string? ApplicantGrant { get; set; }
    public DateTime RequestedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? ClosedAt { get; set; }
}

public sealed class TrustExchangeEvent
{
    public Guid Id { get; set; }
    public Guid ApplicationId { get; set; }
    public bool CoTenant { get; set; }
    public bool ByOwner { get; set; }
    public string Action { get; set; } = "";
    public DateTime RecordedAt { get; set; }
    public string? Digest { get; set; }
}
