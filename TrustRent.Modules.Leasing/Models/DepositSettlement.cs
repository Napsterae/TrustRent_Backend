namespace TrustRent.Modules.Leasing.Models;

public record DepositItem(string Description, decimal Amount, string Evidence);

public sealed class DepositSettlement
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LeaseId { get; set; }
    public Guid PaymentId { get; set; }
    public Guid TenantId { get; set; }
    public Guid? CoTenantId { get; set; }
    public decimal Opening { get; set; }
    public decimal Deductions { get; set; }
    public string Inspection { get; set; } = "";
    public string ItemsJson { get; set; } = "[]";
    public DateTime ProposedAt { get; set; } = DateTime.UtcNow;
    public DateTime? TenantAcceptedAt { get; set; }
    public DateTime? CoTenantAcceptedAt { get; set; }
    public DateTime? SupersededAt { get; set; }
    public DateTime? RetentionConfirmedAt { get; set; }
}
