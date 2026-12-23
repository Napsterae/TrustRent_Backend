using System.ComponentModel.DataAnnotations;

namespace TrustRent.Modules.Leasing.Models;

public enum PartnerStatus { Pending, Approved, ChangesRequested, Suspended, Rejected }

public sealed class RepairPartner
{
    // One professional profile per verified WeKaza account.
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public DateTime? ListedAt { get; set; }
    public bool LegalIntakePaused { get; set; }
    public bool IsLawyer { get; set; }
    public string Registration { get; set; } = "";
    public string Phone { get; set; } = "";
    public string CompanyName { get; set; } = "";
    public string Website { get; set; } = "";
    public string Logo { get; set; } = "";
    public string TaxNumber { get; set; } = "";
    public string[] Trades { get; set; } = [];
    public string District { get; set; } = "";
    public string Municipality { get; set; } = "";
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public int RadiusKm { get; set; }
    public string Terms { get; set; } = "";
    public DateTime AppliedAt { get; set; }
    public PartnerStatus Status { get; set; }
    public string ReviewNote { get; set; } = "";
    [ConcurrencyCheck] public Guid Revision { get; set; }
}

public enum RepairStage
{
    Suggested, Invited, Quoted, Declined, NotSelected, AwaitingContact, Scheduling,
    Working, AwaitingVerification, Confirmed, Invoiced, PaymentReported, Settled, Cancelled, AwaitingTenantPayment
}

public sealed class RepairInvitation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TicketId { get; set; }
    public Guid PartnerId { get; set; }
    public string Trade { get; set; } = "";
    public RepairStage Stage { get; set; }
    public string Brief { get; set; } = "";
    public Guid[] PhotoIds { get; set; } = [];
    public DateTime UpdatedAt { get; set; }
    public DateTime? InvitedAt { get; set; }
    public Guid? QuoteId { get; set; }
    public Guid? InvoiceId { get; set; }
    public Guid? ProofId { get; set; }
    public DateTime? ProposedAtUtc { get; set; }
    public bool ProposedByPartner { get; set; }
    public DateTime? ScheduledAtUtc { get; set; }
    public Guid? VisitRevision { get; set; }
    public bool ShareContact { get; set; }
    public DateTime? AwardedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public DateTime? RemindedAt { get; set; }
    public int MissedVisits { get; set; }
    public DateTime? IssueOpenedAt { get; set; }
    public Guid? IssueOpenedBy { get; set; }
    public string? Issue { get; set; }
    public DateOnly? WarrantyUntil { get; set; }
    public int? TenantRating { get; set; }
    public int? LandlordRating { get; set; }
    public bool TenantPays { get; set; }
    public decimal RentCredit { get; set; }
    public Guid? ConfirmedBy { get; set; }
    public List<RepairFile> Files { get; set; } = [];
}

public enum RepairFileKind { Quote, Invoice, Proof }

// Separate the encrypted PDF payload from the metadata loaded by the comparison.
public sealed class RepairFile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid InvitationId { get; set; }
    public RepairFileKind Kind { get; set; }
    public decimal Total { get; set; }
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public sealed class RepairPdf
{
    public Guid Id { get; set; }
    public string Content { get; set; } = "";
}

public sealed class RepairEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid InvitationId { get; set; }
    public Guid ActorId { get; set; }
    public string? Note { get; set; }
    public string Action { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public Guid? FileId { get; set; }
}
