using Microsoft.EntityFrameworkCore;

namespace TrustRent.Modules.Catalog.Models;

[PrimaryKey(nameof(UserId), nameof(PropertyId))]
[Index(nameof(PropertyId), nameof(SavedAt))]
public sealed class SavedHome
{
    public Guid UserId { get; set; }
    public Guid PropertyId { get; set; }
    [System.ComponentModel.DataAnnotations.ConcurrencyCheck]
    public DateTime SavedAt { get; set; }
    public DateTime? UnavailableSince { get; set; }
}

[PrimaryKey(nameof(PropertyId), nameof(UserId), nameof(Day))]
[Index(nameof(Day))]
public sealed class ListingVisit
{
    public Guid PropertyId { get; set; }
    public Guid UserId { get; set; }
    public DateOnly Day { get; set; }
    public DateTime ViewedAt { get; set; }
}

public sealed class DiscoveryPreference
{
    public Guid Id { get; set; }
    public DateTime? StatisticsConsentAt { get; set; }
    public DateTime? LastDigestAt { get; set; }
    public DateTime? LastFailureAt { get; set; }
}

[Index(nameof(UserId), nameof(FilterKey), IsUnique = true)]
[Index(nameof(ExpiresAt))]
public sealed class SavedSearch
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public string FilterKey { get; set; } = "";
    public byte[] ProtectedFilters { get; set; } = [];
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public string Frequency { get; set; } = "off";
    public DateTime? OptedInAt { get; set; }
    public DateTime? PausedAt { get; set; }
    public DateTime? LastCheckedAt { get; set; }
    [System.ComponentModel.DataAnnotations.ConcurrencyCheck]
    public Guid Revision { get; set; } = Guid.NewGuid();
}

[PrimaryKey(nameof(UserId), nameof(PropertyId), nameof(PublishedAt))]
[Index(nameof(ClaimedAt))]
public sealed class DigestMatch
{
    public Guid UserId { get; set; }
    public Guid PropertyId { get; set; }
    public DateTime PublishedAt { get; set; }
    public DateTime ClaimedAt { get; set; }
    public DateTime? SentAt { get; set; }
}
