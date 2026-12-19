using Microsoft.EntityFrameworkCore;

namespace TrustRent.Modules.Leasing.Storage;

public enum Purpose { Original, Signed, SigningAudit, Energy, Condominium, Inventory, Instructions }
public enum DocumentState { Writing, Ready, Failed, Removing, Removed }

[Index(nameof(ScopeId), nameof(Purpose))]
[Index(nameof(State), nameof(ExpiresAt))]
public sealed class DocumentRecord
{
    public Guid Id { get; set; }
    // Lease for archived evidence, application for temporary documents.
    public Guid ScopeId { get; set; }
    public Purpose Purpose { get; set; }
    public string KeyId { get; set; } = "";
    public string Digest { get; set; } = "";
    public long Size { get; set; }
    public DocumentState State { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public DateTime? FailedAt { get; set; }
    public DateTime? RestoredAt { get; set; }
    public Guid? RelatedId { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? WarnAt { get; set; }
    public DateTime? WarnedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime? RemovedAt { get; set; }
    public bool Hold { get; set; }
    public int? Slot { get; set; }
    public string? Audience { get; set; }
    public int WarningRecipients { get; set; }
    public int CompletionDays { get; set; }
    public int InactivityDays { get; set; }
    public int WarningHours { get; set; }
    [System.ComponentModel.DataAnnotations.ConcurrencyCheck]
    public Guid Revision { get; set; }

    public Container Area => Purpose switch
    {
        Purpose.Original or Purpose.Signed => Container.Contracts,
        Purpose.SigningAudit => Container.Evidence,
        Purpose.Energy or Purpose.Condominium or Purpose.Inventory or Purpose.Instructions => Container.Temporary,
        _ => throw new InvalidDataException("Unknown document purpose.")
    };
    public string Locator => $"wk1/{Id:N}";
    public string Binding => $"wk1/{ScopeId:N}/{Id:N}/{Purpose}/{RelatedId:N}/{KeyId}" + (Audience == null ? "" : "/" + Audience);
}
