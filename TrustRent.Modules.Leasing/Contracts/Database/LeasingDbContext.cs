using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Storage;
using TrustRent.Shared.Security;

namespace TrustRent.Modules.Leasing.Contracts.Database;

public class LeasingDbContext : DbContext
{
    public LeasingDbContext(DbContextOptions<LeasingDbContext> options) : base(options) { }

    public DbSet<DocumentDelivery> Deliveries => Set<DocumentDelivery>();
    public DbSet<DocumentReceipt> DocumentReceipts => Set<DocumentReceipt>();
    public DbSet<DocumentRecord> Documents => Set<DocumentRecord>();
    public DbSet<Ticket> Tickets { get; set; }
    public DbSet<LegalEntry> LegalEntries => Set<LegalEntry>();
    public DbSet<LegalAttachment> LegalAttachments => Set<LegalAttachment>();
    public DbSet<LegalRequest> LegalRequests => Set<LegalRequest>();
    public DbSet<LegalAccess> LegalAccesses => Set<LegalAccess>();
    public DbSet<RepairPartner> RepairPartners => Set<RepairPartner>();
    public DbSet<RepairInvitation> RepairInvitations => Set<RepairInvitation>();
    public DbSet<RepairEvent> RepairEvents => Set<RepairEvent>();
    public DbSet<RepairPdf> RepairPdfs => Set<RepairPdf>();
    public DbSet<TicketComment> TicketComments { get; set; }
    public DbSet<TicketAttachment> TicketAttachments { get; set; }
    public DbSet<Payment> Payments { get; set; }
    public DbSet<StripeAccount> StripeAccounts { get; set; }
    public DbSet<TenantPaymentMethod> TenantPaymentMethods { get; set; }
    public DbSet<ActivationCredit> ActivationCredits => Set<ActivationCredit>();
    public DbSet<AdvanceRentPolicy> AdvanceRentPolicies => Set<AdvanceRentPolicy>();
    public DbSet<ManagementDocument> ManagementDocuments => Set<ManagementDocument>();
    public DbSet<Lease> Leases { get; set; }
    public DbSet<LeaseDispute> LeaseDisputes { get; set; }
    public DbSet<LeaseHistory> LeaseHistories { get; set; }
    public DbSet<MutualExit> MutualExits => Set<MutualExit>();
    public DbSet<DepositSettlement> DepositSettlements => Set<DepositSettlement>();
    public DbSet<Review> Reviews { get; set; }
    public DbSet<LeaseRenewalNotification> LeaseRenewalNotifications { get; set; }
    public DbSet<NoticeDelivery> NoticeDeliveries { get; set; }
    public DbSet<LegalCommunicationLog> LegalCommunicationLogs { get; set; }
    public DbSet<LeaseTerminationRequest> LeaseTerminationRequests { get; set; }
    public DbSet<RentIncreaseRequest> RentIncreaseRequests { get; set; }
    public DbSet<SigningDelivery> SigningDeliveries { get; set; }
    public DbSet<LeaseSignature> LeaseSignatures { get; set; }
    public DbSet<LeaseTermAcceptance> LeaseTermAcceptances { get; set; }

    // Closing a ticket outside the partner workflow permanently ends outstanding access.
    public async Task CloseRepairBidsAsync(Ticket ticket)
    {
        if (ticket.RepairVersion == null || ticket.AwardedInvitationId != null ||
            ticket.Status is not (TicketStatus.Resolved or TicketStatus.Closed)) return;
        var bids = await RepairInvitations.Where(j => j.TicketId == ticket.Id &&
            (j.Stage == RepairStage.Suggested || j.Stage == RepairStage.Invited || j.Stage == RepairStage.Quoted))
            .ToListAsync();
        foreach (var bid in bids)
        {
            bid.Stage = RepairStage.NotSelected;
            bid.UpdatedAt = DateTime.UtcNow;
        }
        if (bids.Count > 0) ticket.RepairVersion = Guid.NewGuid();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("leasing");
        FinanceEntry.Configure(modelBuilder);
        modelBuilder.Entity<LegalEntry>(b =>
        {
            b.HasOne<LegalRequest>().WithMany().HasForeignKey(e => e.RequestId);
            b.Property(e => e.Content).HasConversion(v => EncryptionHelperV2.Encrypt(v), v => EncryptionHelperV2.Decrypt(v)!);
            b.HasIndex(e => new { e.RequestId, e.CreatedAt });
        });
        modelBuilder.Entity<LegalAttachment>(b =>
        {
            b.HasOne<LegalEntry>().WithOne().HasForeignKey<LegalAttachment>(a => a.Id);
            b.Property(a => a.Content).HasConversion(v => EncryptionHelperV2.Encrypt(v), v => EncryptionHelperV2.Decrypt(v)!);
        });
        modelBuilder.Entity<Payment>().Property(p => p.RepairOffset).HasPrecision(12, 2);
        modelBuilder.Entity<LegalRequest>(b =>
        {
            b.HasOne<Lease>().WithMany().HasForeignKey(x => x.LeaseId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<RepairPartner>().WithMany().HasForeignKey(x => x.LawyerId).OnDelete(DeleteBehavior.Restrict);
            b.Property(x => x.Status).HasConversion<string>();
            b.Property(x => x.Brief).HasConversion(v => EncryptionHelperV2.Encrypt(v), v => EncryptionHelperV2.Decrypt(v)!);
            b.HasIndex(x => new { x.LeaseId, x.LawyerId }).IsUnique().HasFilter("\"ClosedAt\" IS NULL");
        });
        modelBuilder.Entity<LegalAccess>().HasOne<LegalRequest>().WithMany().HasForeignKey(x => x.RequestId);
        modelBuilder.Entity<RepairPartner>(b =>
        {
            b.Property(p => p.Status).HasConversion<string>();
            b.Property(p => p.TaxNumber).HasConversion(v => EncryptionHelperV2.Encrypt(v), v => EncryptionHelperV2.Decrypt(v)!);
            b.HasIndex(p => p.Status);
            b.HasIndex(p => p.Revision).IsUnique().HasFilter("\"ListedAt\" IS NOT NULL");
        });
        modelBuilder.Entity<RepairInvitation>(b =>
        {
            b.Property(i => i.Stage).HasConversion<string>();
            b.Property(i => i.RentCredit).HasPrecision(12, 2);
            b.Property(i => i.Issue).HasConversion(v => EncryptionHelperV2.Encrypt(v), v => EncryptionHelperV2.Decrypt(v)!);
            b.HasIndex(i => new { i.Stage, i.UpdatedAt });
            b.HasOne<Ticket>().WithMany().HasForeignKey(i => i.TicketId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<RepairPartner>().WithMany().HasForeignKey(i => i.PartnerId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(i => new { i.TicketId, i.PartnerId }).IsUnique();
            b.HasIndex(i => i.TicketId).IsUnique().HasFilter("\"AwardedAt\" IS NOT NULL AND \"CancelledAt\" IS NULL");
            b.HasMany(i => i.Files).WithOne().HasForeignKey(f => f.InvitationId);
        });
        modelBuilder.Entity<RepairEvent>().Property(e => e.Note)
            .HasConversion(v => EncryptionHelperV2.Encrypt(v), v => EncryptionHelperV2.Decrypt(v)!);
        modelBuilder.Entity<RepairEvent>().HasOne<RepairInvitation>().WithMany().HasForeignKey(e => e.InvitationId);
        modelBuilder.Entity<RepairFile>(b =>
        {
            b.Property(f => f.Total).HasPrecision(12, 2);
            b.Property(f => f.Kind).HasConversion<string>();
            b.HasOne<RepairPdf>().WithOne().HasForeignKey<RepairPdf>(p => p.Id);
        });
        modelBuilder.Entity<RepairPdf>().Property(p => p.Content)
            .HasConversion(v => EncryptionHelperV2.Encrypt(v), v => EncryptionHelperV2.Decrypt(v)!);
        modelBuilder.Entity<MutualExit>(b =>
        {
            b.HasIndex(x => x.EnvelopeId).IsUnique();
            b.HasIndex(x => x.LeaseId).IsUnique().HasFilter("\"ClosedAt\" IS NULL");
            b.HasOne<Lease>().WithMany().HasForeignKey(x => x.LeaseId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<Payment>().HasIndex(p => p.ExitOriginalId).IsUnique()
            .HasFilter("\"FailedRefundVerifiedAt\" IS NULL");
        modelBuilder.Entity<Lease>().Property(l => l.FinalRent).HasPrecision(12, 2);
        modelBuilder.Entity<DepositSettlement>(b =>
        {
            b.HasIndex(x => x.LeaseId).IsUnique().HasFilter("\"SupersededAt\" IS NULL");
            b.Property(x => x.Deductions).HasPrecision(12, 2);
            b.Property(x => x.Opening).HasPrecision(12, 2);
            b.Property(x => x.Inspection).HasMaxLength(2000);
            b.HasOne<Lease>().WithMany().HasForeignKey(x => x.LeaseId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Payment>().WithMany().HasForeignKey(x => x.PaymentId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<DocumentDelivery>(b =>
        {
            b.HasOne(d => d.File).WithOne().HasForeignKey<DocumentDelivery>(d => d.Id).OnDelete(DeleteBehavior.Restrict);
            b.HasMany(d => d.Receipts).WithOne().HasForeignKey(r => r.DeliveryId);
            b.Property(d => d.Purpose).HasConversion<string>().HasMaxLength(30);
            b.Property(d => d.SupersededAt).IsConcurrencyToken();
            b.Property(d => d.LockedAt).IsConcurrencyToken();
            b.HasIndex(d => new { d.ApplicationId, d.Purpose }).IsUnique().HasFilter("\"SupersededAt\" IS NULL");
        });
        modelBuilder.Entity<DocumentRecord>(b =>
        {
            b.Property(d => d.State).HasConversion<string>().HasMaxLength(20);
            b.Property(d => d.Purpose).HasConversion<string>().HasMaxLength(30);
            b.Property(d => d.KeyId).HasMaxLength(48);
            b.Property(d => d.Digest).HasMaxLength(64);
            b.HasIndex(d => d.RelatedId);
            b.Property(d => d.Audience).HasMaxLength(64);
            b.HasIndex(d => new { d.ScopeId, d.Slot }).IsUnique();
        });
        modelBuilder.Entity<ActivationCredit>(b =>
        {
            b.Property(c => c.State).HasConversion<string>().HasMaxLength(30);
            b.HasOne<Lease>().WithMany().HasForeignKey(c => c.SourceLeaseId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Lease>().WithMany().HasForeignKey(c => c.LeaseId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Lease>().WithMany().HasForeignKey(c => c.ReservedFor).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<AdvanceRentPolicy>().Property(p => p.Id).ValueGeneratedNever();
        modelBuilder.Entity<AdvanceRentPolicy>().Property(p => p.MutualExitMode).HasMaxLength(20).HasDefaultValue("Prorate");
        modelBuilder.Entity<AdvanceRentPolicy>().Property(p => p.PermanentOwnershipStage).HasMaxLength(16).HasDefaultValue("Optional");
        modelBuilder.Entity<AdvanceRentPolicy>().Property(p => p.TemporaryOwnershipStage).HasMaxLength(16).HasDefaultValue("Optional");
        modelBuilder.Entity<AdvanceRentPolicy>().Property(p => p.OwnershipEvidence).HasMaxLength(16).HasDefaultValue("Either");
        modelBuilder.Entity<AdvanceRentPolicy>().Property(p => p.OwnershipValidityDays).HasDefaultValue(180);
        modelBuilder.Entity<AdvanceRentPolicy>().HasData(new AdvanceRentPolicy());

        modelBuilder.Entity<ManagementDocument>(b =>
        {
            b.HasKey(d => new { d.LeaseId, d.Kind });
            b.HasOne<Lease>().WithMany().HasForeignKey(d => d.LeaseId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(d => new { d.SentAt, d.RetryAt });
            b.HasIndex(d => new { d.Kind, d.ReviewedAt, d.RecordedAt });
            b.Property(d => d.Attempts).IsConcurrencyToken();
            b.Property(d => d.ReviewedAt).IsConcurrencyToken();
            b.Property(d => d.ReviewReference).HasMaxLength(120);
            foreach (var name in new[] { "LandlordId", "RecordedAt", "Body", "Hash", "QuoteJson" })
                b.Property(name).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw);
        });

        modelBuilder.Entity<LeaseDispute>(b =>
        {
            b.HasOne<Lease>().WithMany(l => l.Disputes).HasForeignKey(d => d.LeaseId);
            b.Property(d => d.IssueReason).HasMaxLength(40);
            b.Property(d => d.DisputedAmount).HasPrecision(12, 2);
            b.Property(d => d.Version).IsConcurrencyToken();
            b.HasIndex(d => d.DecisionId).IsUnique().HasFilter("\"ResolvedAt\" IS NULL");
        });

        // Ticket entity configuration
        modelBuilder.Entity<Ticket>(builder =>
        {
            builder.HasKey(t => t.Id);
            builder.Property(t => t.RepairVersion).IsConcurrencyToken();
            builder.Property(t => t.Status).IsConcurrencyToken();

            builder.Property(t => t.Title)
                   .IsRequired()
                   .HasMaxLength(200);

            builder.Property(t => t.Description)
                   .IsRequired()
                   .HasMaxLength(2000);

            builder.Property(t => t.Priority)
                   .HasConversion<string>()
                   .HasMaxLength(50);

            builder.Property(t => t.Status)
                   .HasConversion<string>()
                   .HasMaxLength(50);

            // Foreign keys
            builder.Property(t => t.LeaseId).IsRequired();
            builder.Property(t => t.TenantId).IsRequired();
            builder.Property(t => t.LandlordId).IsRequired();

            // Navigation properties
            builder.HasMany(t => t.Comments)
                   .WithOne(c => c.Ticket)
                   .HasForeignKey(c => c.TicketId)
                   .OnDelete(DeleteBehavior.Cascade);

            builder.HasMany(t => t.Attachments)
                   .WithOne(a => a.Ticket)
                   .HasForeignKey(a => a.TicketId)
                   .OnDelete(DeleteBehavior.Cascade);

            // Indexes
            builder.HasIndex(t => t.LeaseId);
            builder.HasIndex(t => t.Status);
            builder.HasIndex(t => t.Priority);
        });

        // TicketComment entity configuration
        modelBuilder.Entity<TicketComment>(builder =>
        {
            builder.HasKey(c => c.Id);

            builder.Property(c => c.Content)
                   .IsRequired()
                   .HasMaxLength(2000);

            builder.Property(c => c.TicketId).IsRequired();
            builder.Property(c => c.AuthorId).IsRequired();

            builder.HasIndex(c => c.TicketId);
        });

        // TicketAttachment entity configuration
        modelBuilder.Entity<TicketAttachment>(builder =>
        {
            builder.HasKey(a => a.Id);

            builder.Property(a => a.StorageUrl)
                   .IsRequired()
                   .HasMaxLength(500);

            builder.Property(a => a.FileName)
                   .IsRequired()
                   .HasMaxLength(255);

            builder.Property(a => a.TicketId).IsRequired();

            builder.HasIndex(a => a.TicketId);
        });

        // Payment entity configuration
        modelBuilder.Entity<Payment>(builder =>
        {
            builder.HasKey(p => p.Id);
            builder.Property(p => p.StripePaymentIntentId).IsRequired().HasMaxLength(200);
            builder.Property(p => p.StripeTransferId).HasMaxLength(200);
            builder.Property(p => p.StripeDestination).HasMaxLength(200);
            builder.Property(p => p.RefundedAmount).HasPrecision(18, 2);
            builder.Property(p => p.TransferReversed).HasPrecision(18, 2);
            builder.Property(p => p.FeeRefunded).HasPrecision(18, 2);
            builder.Property(p => p.DisputeStatus).HasMaxLength(60);
            builder.Property(p => p.DisputedAmount).HasPrecision(18, 2);
            builder.Property(p => p.DisputeDebits).HasPrecision(18, 2);
            builder.Property(p => p.UpdatedAt).IsConcurrencyToken();
            builder.Property(p => p.Type).HasConversion<string>().HasMaxLength(50);
            builder.Property(p => p.Status).HasConversion<string>().HasMaxLength(50);
            builder.Property(p => p.Currency).HasMaxLength(10);
            builder.Property(p => p.Amount).HasPrecision(18, 2);
            builder.Property(p => p.ProcessorCost).HasPrecision(18, 2);
            builder.Property(p => p.PlatformFee).HasPrecision(18, 2);
            builder.Property(p => p.LandlordAmount).HasPrecision(18, 2);
            builder.Property(p => p.RentAmount).HasPrecision(18, 2);
            builder.Property(p => p.AmountReceived).HasPrecision(18, 2);
            builder.HasIndex(p => new { p.LeaseId, p.TenantId, p.BillingMonth });
            builder.Property(p => p.DepositAmount).HasPrecision(18, 2);
            builder.Property(p => p.AdvanceRentAmount).HasPrecision(18, 2);
            builder.Property(p => p.FailureReason).HasMaxLength(500);
            builder.Property(p => p.IdempotencyKey).HasMaxLength(200);
            builder.HasIndex(p => p.IdempotencyKey).IsUnique();
            builder.HasIndex(p => p.LeaseId);
            builder.HasIndex(p => p.StripePaymentIntentId).IsUnique();
            builder.HasIndex(p => p.TenantId);
        });

        // StripeAccount entity configuration
        modelBuilder.Entity<StripeAccount>(builder =>
        {
            builder.HasKey(s => s.Id);
            builder.Property(s => s.StripeAccountId).IsRequired().HasMaxLength(200);
            builder.HasIndex(s => s.StripeAccountId).IsUnique();
            builder.HasIndex(s => new { s.UserId, s.PropertyId }).IsUnique();
            builder.HasIndex(s => s.UserId);
        });

        // TenantPaymentMethod entity configuration
        modelBuilder.Entity<TenantPaymentMethod>(builder =>
        {
            builder.HasKey(t => t.Id);
            builder.Property(t => t.StripePaymentMethodId).IsRequired().HasMaxLength(200);
            builder.Property(t => t.Type).IsRequired().HasMaxLength(50).HasDefaultValue("card");
            builder.Property(t => t.DisplayName).HasMaxLength(200);
            builder.Property(t => t.CardBrand).HasMaxLength(50);
            builder.Property(t => t.CardLast4).HasMaxLength(4);
            builder.HasIndex(t => t.StripePaymentMethodId).IsUnique();
            builder.HasIndex(t => t.UserId);
        });

        // Lease entity configuration
        modelBuilder.Entity<Lease>(builder =>
        {
            builder.HasKey(l => l.Id);
            // The legacy column recorded document submissions, never direct AT verification.
            builder.Property(l => l.TaxDocumentSubmitted).HasColumnName("IsRegisteredWithTaxAuthority").IsConcurrencyToken();
            builder.Property(l => l.TaxDeclaredAt).IsConcurrencyToken();
            builder.Property(l => l.InitialMonthlyRent).HasPrecision(12, 2);

            builder.HasMany(l => l.History)
                   .WithOne(h => h.Lease)
                   .HasForeignKey(h => h.LeaseId)
                   .OnDelete(DeleteBehavior.Cascade);

            builder.Property(l => l.Status).HasConversion<string>().HasMaxLength(50);
            builder.Property(l => l.TenantNif).HasMaxLength(9);
            builder.Property(l => l.ContractType).HasMaxLength(50);
            // LeaseRegime e HousingPurpose como string na BD (sem alteração de schema)
            builder.Property(l => l.LeaseRegime).HasConversion<string>().HasMaxLength(100);
            builder.Property(l => l.HousingPurpose).HasConversion<string>().HasMaxLength(100);
            builder.Property(l => l.AdvanceRentMonths).HasDefaultValue(0);
            builder.Property(l => l.ContractFilePath).HasMaxLength(500);
            builder.Property(l => l.OriginalContractPath).HasMaxLength(500);
            builder.Property(l => l.ProviderSealSha256).HasMaxLength(64);
            builder.Property(l => l.LandlordSignatureRef).HasMaxLength(200);
            builder.Property(l => l.TenantSignatureRef).HasMaxLength(200);
            builder.Property(l => l.SignatureProvider).HasMaxLength(50);
            builder.Property(l => l.ExternalSigningRequestId).HasMaxLength(200);
            builder.HasIndex(l => new { l.SignatureProvider, l.ExternalSigningRequestId })
                .IsUnique().HasFilter("\"ExternalSigningRequestId\" IS NOT NULL");
            builder.Property(l => l.TenantSharePercentage).HasPrecision(5, 2);

            builder.HasIndex(l => l.ApplicationId);
            builder.HasIndex(l => l.PropertyId);
            builder.HasIndex(l => l.CoTenantId);
            builder.HasIndex(l => l.GuarantorUserId);
        });

        // LeaseHistory entity configuration
        modelBuilder.Entity<LeaseHistory>(builder =>
        {
            builder.HasKey(h => h.Id);
            builder.Property(h => h.Action).IsRequired().HasMaxLength(100);
        });

        modelBuilder.Entity<ReviewAction>(builder =>
        {
            builder.HasKey(a => new { a.ReviewId, a.Sequence });
            builder.Property(a => a.Kind).HasMaxLength(24);
            builder.Property(a => a.Text).HasMaxLength(1000);
        });

        // Review entity configuration
        modelBuilder.Entity<Review>(builder =>
        {
            builder.HasKey(r => r.Id);

            builder.Property(r => r.Rating).IsRequired();
            builder.Property(r => r.Comment).HasMaxLength(2000);
            builder.Property(r => r.Type).HasConversion<string>().HasMaxLength(50);
            builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(50);

            builder.HasIndex(r => r.ReviewerId);
            builder.HasIndex(r => r.ReviewedUserId);
            builder.HasIndex(r => r.LeaseId);
            builder.HasIndex(r => r.TicketId);
            builder.Property(r => r.Reply).HasMaxLength(1000);
            builder.HasIndex(r => r.NeedsModeration);
            builder.HasMany(r => r.Actions).WithOne().HasForeignKey(a => a.ReviewId).OnDelete(DeleteBehavior.Restrict);
            builder.HasIndex(r => r.PairId);
            builder.HasIndex(r => r.Status);
        });

        // LeaseRenewalNotification entity configuration
        modelBuilder.Entity<LeaseRenewalNotification>(builder =>
        {
            builder.HasKey(n => n.Id);

            builder.Property(n => n.LandlordResponse).HasMaxLength(20);
            builder.Property(n => n.TenantResponse).HasMaxLength(20);

            builder.HasIndex(n => n.LeaseId);
            builder.HasIndex(n => n.Processed);
        });

        modelBuilder.Entity<RentIncreaseRequest>(builder =>
        {
            builder.Property(r => r.Status).IsConcurrencyToken();
            builder.Property(r => r.DeliveryId).IsConcurrencyToken();
            builder.HasOne<NoticeDelivery>().WithMany().HasForeignKey(r => r.DeliveryId)
                .OnDelete(DeleteBehavior.Restrict);
            builder.HasIndex(r => r.LeaseId).IsUnique()
                .HasFilter("\"Status\" IN ('AwaitingDelivery', 'Scheduled')")
                .HasDatabaseName("UX_RentIncrease_Open");
        });
        modelBuilder.Entity<Lease>().Property(l => l.GuaranteeLimit).HasPrecision(12, 2);
        modelBuilder.Entity<Lease>().HasIndex(l => l.ServiceIntentId).IsUnique();
        modelBuilder.Entity<Lease>().Property(l => l.LifecycleVersion).IsConcurrencyToken();
        modelBuilder.Entity<Lease>().Property(l => l.BillingVersion).IsConcurrencyToken();
        modelBuilder.Entity<Payment>().Property(p => p.ActivationDiscount).HasPrecision(12, 2);
        modelBuilder.Entity<Lease>().Property(l => l.MonthlyRent).IsConcurrencyToken();

        modelBuilder.Entity<Lease>().Property(l => l.EndDate).IsConcurrencyToken();
        modelBuilder.Entity<Lease>().Property(l => l.Status).IsConcurrencyToken();
        modelBuilder.Entity<LeaseRenewalNotification>(b =>
        {
            b.Property(n => n.DecisionVersion).IsConcurrencyToken();
            b.Property(n => n.Processed).IsConcurrencyToken();
            b.HasIndex(n => new { n.LeaseId, n.TermEnd }).IsUnique();
        });
        modelBuilder.Entity<LeaseTerminationRequest>(b =>
        {
            b.Property(r => r.DecisionVersion).IsConcurrencyToken();
            b.Property(r => r.Status).IsConcurrencyToken();
        });

        modelBuilder.Entity<NoticeDelivery>(builder =>
        {
            builder.HasOne(d => d.Communication).WithMany().HasForeignKey(d => d.CommunicationId)
                .OnDelete(DeleteBehavior.Restrict);
            builder.HasIndex(d => new { d.CommunicationId, d.Revision }).IsUnique()
                .HasDatabaseName("UX_NoticeDelivery_Revision");
            builder.Property(d => d.Method).HasMaxLength(40);
            builder.Property(d => d.Reference).HasMaxLength(160);
            builder.Property(d => d.DeliveredContent).HasMaxLength(20000);
            builder.Property(d => d.ContentHash).HasMaxLength(64);
            builder.Property(d => d.CorrectionReason).HasMaxLength(500);
        });

        // LegalCommunicationLog entity configuration
        modelBuilder.Entity<LegalCommunicationLog>(builder =>
        {
            builder.HasKey(l => l.Id);
            builder.Property(l => l.CommunicationType).IsRequired().HasMaxLength(100);
            builder.Property(l => l.Content).IsRequired();
            builder.Property(l => l.SenderIpAddress).IsRequired().HasMaxLength(128);
            builder.Property(l => l.SenderUserAgent).HasMaxLength(500);
            builder.Property(l => l.ViewerIpAddress).HasMaxLength(128);
            builder.Property(l => l.ViewerUserAgent).HasMaxLength(500);
            builder.Property(l => l.AcknowledgerIpAddress).HasMaxLength(128);
            builder.Property(l => l.EmailRecipientAddress).HasMaxLength(320);
            builder.Property(l => l.ContentHash).HasMaxLength(64);
            builder.HasIndex(l => l.LeaseId);
            builder.HasIndex(l => l.SenderId);
            builder.HasIndex(l => l.RecipientId);
            builder.HasIndex(l => l.CommunicationType);
            builder.HasIndex(l => l.SentAt);
        });

        modelBuilder.Entity<SigningDelivery>(builder =>
        {
            builder.ToTable("SigningDeliveries", "leasing");
            builder.HasKey(d => d.Id);
            builder.HasOne<Lease>().WithMany().HasForeignKey(d => d.LeaseId);
            builder.HasIndex(d => new { d.LeaseId, d.SignerId, d.Final }).IsUnique();
            builder.HasIndex(d => new { d.SentAt, d.RetryAt });
            builder.Property(d => d.Attempts).IsConcurrencyToken();
        });

        // ===== LeaseSignature (assinaturas multi-parte) =====
        modelBuilder.Entity<LeaseSignature>(builder =>
        {
            builder.ToTable("LeaseSignatures", "leasing");
            builder.HasKey(s => s.Id);
            builder.Property(s => s.Role).HasConversion<int>();
            builder.Property(s => s.SignatureRef).HasMaxLength(200);
            builder.Property(s => s.SignedFilePath).HasMaxLength(500);
            builder.Property(s => s.SignedFileHash).HasMaxLength(128);
            builder.HasIndex(s => s.SignedFileHash);
            builder.Property(s => s.CertificateSha256).HasMaxLength(64);
            builder.Property(s => s.SignatureCertSubject).HasMaxLength(500);
            builder.Property(s => s.SigningIp).HasMaxLength(128);
            builder.Property(s => s.SigningUserAgent).HasMaxLength(500);
            builder.Property(s => s.ChallengeId).HasMaxLength(100);
            builder.Property(s => s.VerificationError).HasMaxLength(500);
            builder.Property(s => s.ExternalSignerId).HasMaxLength(200);

            builder.HasOne(s => s.Lease)
                   .WithMany(l => l.Signatures)
                   .HasForeignKey(s => s.LeaseId)
                   .OnDelete(DeleteBehavior.Cascade);

            builder.HasIndex(s => new { s.LeaseId, s.UserId, s.Role }).IsUnique();
            builder.HasIndex(s => new { s.LeaseId, s.SequenceOrder }).IsUnique();
            builder.HasIndex(s => s.SignatureRef).IsUnique().HasFilter("\"SignatureRef\" IS NOT NULL");
            builder.HasIndex(s => new { s.LeaseId, s.SignedFileHash })
                   .IsUnique()
                   // A provider can return the same completed PDF for multiple recipients.
                   // Individually verified uploads must still be distinct revisions.
                   .HasFilter("\"SignedFileHash\" IS NOT NULL AND \"SignatureVerified\"");
        });

        // ===== LeaseTermAcceptance (aceitação multi-parte) =====
        modelBuilder.Entity<LeaseTermAcceptance>(builder =>
        {
            builder.ToTable("LeaseTermAcceptances", "leasing");
            builder.HasKey(t => t.Id);
            builder.Property(t => t.Role).HasConversion<int>();
            builder.Property(t => t.AcceptedDocumentHash).HasMaxLength(128);
            builder.Property(t => t.IpAddress).HasMaxLength(128);
            builder.Property(t => t.UserAgent).HasMaxLength(500);

            builder.HasOne(t => t.Lease)
                   .WithMany(l => l.TermAcceptances)
                   .HasForeignKey(t => t.LeaseId)
                   .OnDelete(DeleteBehavior.Cascade);

            builder.HasIndex(t => new { t.LeaseId, t.UserId }).IsUnique();
        });
    }
}
