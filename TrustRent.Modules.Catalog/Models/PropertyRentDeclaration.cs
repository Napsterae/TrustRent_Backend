namespace TrustRent.Modules.Catalog.Models;

// Append a new record for every publication attempt. Never edit earlier evidence.
public class PropertyRentDeclaration
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid PropertyId { get; init; }
    public Guid LandlordId { get; init; }
    public DateTime SubmittedAt { get; init; } = DateTime.UtcNow;
    public string? IpAddress { get; init; }
    public required string Version { get; init; }
    public required string Snapshot { get; init; }
    public required string ContentHash { get; init; }
}
