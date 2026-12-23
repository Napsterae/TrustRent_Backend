using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using TrustRent.Shared.Security;

namespace TrustRent.Modules.Leasing.Models;

// Manual observations never create Stripe payments or silently settle the lease.
public sealed class FinanceEntry
{
    public Guid Id { get; set; }
    public Guid LeaseId { get; set; }
    public Guid AuthorId { get; set; }
    public string Category { get; set; } = "";
    public string Description { get; set; } = "";
    public decimal Amount { get; set; }
    public DateOnly OccurredOn { get; set; }
    public DateOnly? RentPeriod { get; set; }
    public Guid? PayerId { get; set; }
    public bool HasProof { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [ConcurrencyCheck] public DateTime? ClosedAt { get; set; }
    public Guid? ClosedBy { get; set; }
    public DateTime? AcceptedAt { get; set; }
    public Guid? AcceptedBy { get; set; }

    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<FinanceEntry>(b =>
        {
            b.HasOne<Lease>().WithMany().HasForeignKey(x => x.LeaseId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.AuthorId, x.OccurredOn });
            b.HasIndex(x => new { x.LeaseId, x.PayerId, x.RentPeriod }).IsUnique()
                .HasFilter("\"RentPeriod\" IS NOT NULL AND \"ClosedAt\" IS NULL");
            b.Property(x => x.Amount).HasPrecision(12, 2);
            b.Property(x => x.Description).HasConversion(v => EncryptionHelperV2.Encrypt(v), v => EncryptionHelperV2.Decrypt(v)!);
            b.Property(x => x.AcceptedAt).IsConcurrencyToken();
            b.HasOne<FinanceEvidence>().WithOne().HasForeignKey<FinanceEvidence>(x => x.Id);
        });
        builder.Entity<FinanceEvidence>().Property(x => x.Content)
            .HasConversion(v => EncryptionHelperV2.Encrypt(v), v => EncryptionHelperV2.Decrypt(v)!);
    }
}

public sealed class FinanceEvidence
{
    public Guid Id { get; set; }
    public string Content { get; set; } = "";
}
