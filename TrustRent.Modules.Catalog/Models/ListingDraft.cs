using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace TrustRent.Modules.Catalog.Models;

[Index(nameof(OwnerId), nameof(ExpiresAt))]
[Index(nameof(ExpiresAt))]
public sealed class ListingDraft
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    [ConcurrencyCheck] public Guid Revision { get; set; }
    public DateTime SavedAt { get; set; }
    public DateTime WarnAt { get; set; }
    public DateTime? WarnedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public byte[] ProtectedData { get; set; } = [];

    public void Touch(DateTime utc, int days, int warningDays)
    {
        Revision = Guid.NewGuid();
        SavedAt = utc;
        WarnedAt = null;
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon");
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
        DateTime At(int offset)
        {
            var date = local.AddDays(offset);
            return TimeZoneInfo.ConvertTimeToUtc(zone.IsInvalidTime(date) ? date.AddHours(1) : date, zone);
        }
        ExpiresAt = At(days);
        WarnAt = At(days - warningDays);
    }
}

// Detached rows journal pending uploads and retryable object deletion.
[Index(nameof(DraftId), nameof(CleanupAfter))]
public sealed class DraftBlob
{
    public Guid Id { get; set; }
    public Guid? DraftId { get; set; }
    public DateTime CleanupAfter { get; set; }
    public string KeyId { get; set; } = "";
}
