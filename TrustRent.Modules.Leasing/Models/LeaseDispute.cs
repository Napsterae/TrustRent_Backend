namespace TrustRent.Modules.Leasing.Models;

public class LeaseDispute
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LeaseId { get; set; }
    public Guid DecisionId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public Guid OpenedById { get; set; }
    public string? IssueReason { get; set; }
    public decimal? DisputedAmount { get; set; }
    public DateTime OpenedAt { get; set; }
    public DateTime? HoldFrom { get; set; }
    public DateTime? ReferredAt { get; set; }
    public Guid? ProposedById { get; set; }
    public string? Proposal { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? Resolution { get; set; }
    public Guid Version { get; set; } = Guid.NewGuid();
}
