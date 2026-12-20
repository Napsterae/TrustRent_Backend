using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Services;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Models.ReferenceData;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Jobs;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Catalog;

public class DataRetentionJobRejectedApplicantTests
{
    private static (
        DataRetentionJob Job,
        CatalogDbContext CatalogDb,
        IdentityDbContext IdentityDb,
        AdminDbContext AdminDb) CreateHarness(int? retentionDays = null)
    {
        var suffix = Guid.NewGuid().ToString();
        var catalogDb = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase($"catalog-retention-{suffix}")
            .Options);
        var identityDb = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase($"identity-retention-{suffix}")
            .Options);
        var adminDb = new AdminDbContext(new DbContextOptionsBuilder<AdminDbContext>()
            .UseInMemoryDatabase($"admin-retention-{suffix}")
            .Options);

        var configValues = new Dictionary<string, string?>();
        if (retentionDays.HasValue)
            configValues[RejectedApplicantRetentionService.RetentionConfigKey] = retentionDays.Value.ToString();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var systemAudit = new SystemAuditLogService(new AuditLogService(adminDb));
        var retentionService = new RejectedApplicantRetentionService(
            catalogDb,
            NullLogger<RejectedApplicantRetentionService>.Instance,
            configuration,
            systemAudit);

        var job = new DataRetentionJob(
            identityDb,
            NullLogger<DataRetentionJob>.Instance,
            retentionService);

        return (job, catalogDb, identityDb, adminDb);
    }

    private static (Property Property, SalaryRange Range) SeedPropertyAndSalaryRange(CatalogDbContext db)
    {
        var property = new Property
        {
            Id = Guid.NewGuid(),
            LandlordId = Guid.NewGuid(),
            Title = "Apartamento T2 Lisboa",
            Municipality = "Lisboa",
            District = "Lisboa",
            Price = 1200m
        };
        var salaryRange = new SalaryRange
        {
            Id = Guid.NewGuid(),
            Code = "2000_3000",
            Label = "2.000€ – 3.000€",
            MinAmount = 2000m,
            MaxAmount = 3000m
        };
        db.Properties.Add(property);
        db.SalaryRanges.Add(salaryRange);
        return (property, salaryRange);
    }

    [Fact]
    public async Task CleanupUsesPendingPhoneAgeAndGivesUnknownLegacyDatesOneWindow()
    {
        var (job, _, db, _) = CreateHarness();
        var now = DateTime.UtcNow;
        var fresh = new TrustRent.Modules.Identity.Models.User
        {
            Id = Guid.NewGuid(), Email = "fresh@example.test", PhoneNumber = "active", IsPhoneNumberVerified = true,
            PhoneNumberVerifiedAt = now.AddYears(-1), PendingPhoneNumber = "new", PendingPhoneSince = now.AddDays(-1)
        };
        var old = new TrustRent.Modules.Identity.Models.User
        {
            Id = Guid.NewGuid(), Email = "stale@example.test", PendingPhoneNumber = "unused", PendingPhoneCountryCode = "+351",
            PendingPhoneSince = now.AddDays(-31), PendingPhoneContactPlatform = "telegram",
            TelegramPendingExpectedPhoneNumber = "unused", TelegramPendingVerificationToken = "private"
        };
        var unknown = new TrustRent.Modules.Identity.Models.User
        {
            Id = Guid.NewGuid(), Email = "unknown@example.test", PendingPhoneNumber = "legacy"
        };
        db.Users.AddRange(fresh, old, unknown);
        await db.SaveChangesAsync();
        await job.RunCleanupAsync();
        Assert.Equal("new", fresh.PendingPhoneNumber);
        Assert.Equal("active", fresh.PhoneNumber);
        Assert.Null(old.PendingPhoneSince);
        Assert.Null(old.PendingPhoneNumber);
        Assert.Null(old.PendingPhoneCountryCode);
        Assert.Null(old.PendingPhoneContactPlatform);
        Assert.Null(old.TelegramPendingExpectedPhoneNumber);
        Assert.Null(old.TelegramPendingVerificationToken);
        Assert.Equal("legacy", unknown.PendingPhoneNumber);
        var started = unknown.PendingPhoneSince;
        Assert.NotNull(started);
        await job.RunCleanupAsync();
        Assert.Equal(started, unknown.PendingPhoneSince);
        unknown.PendingPhoneSince = now.AddDays(-31);
        await db.SaveChangesAsync();
        await job.RunCleanupAsync();
        Assert.Null(unknown.PendingPhoneNumber);
    }

    [Fact]
    public async Task RunCleanupAsync_RejectedApplicationPastWindow_PurgesDocumentsAndPii_KeepsSkeleton_AndWritesAudit()
    {
        var (job, catalogDb, _, adminDb) = CreateHarness(); // default 30 days
        var (property, range) = SeedPropertyAndSalaryRange(catalogDb);

        var tenantId = Guid.NewGuid();
        var coTenantId = Guid.NewGuid();
        var rejectedAt = DateTime.UtcNow.AddDays(-35);

        var app = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = tenantId,
            TenantNif = "123456789",
            Message = "Olá, trabalho na Acme e ganho bem.",
            ShareProfile = true,
            WantsVisit = true,
            DurationMonths = 12,
            TenantProposedDates = "[\"2026-10-01\"]",
            LandlordProposedDate = DateTime.UtcNow.AddDays(-40),
            FinalVisitDate = DateTime.UtcNow.AddDays(-38),
            Status = ApplicationStatus.Rejected,
            CreatedAt = DateTime.UtcNow.AddDays(-45),
            UpdatedAt = rejectedAt,
            RejectedAt = rejectedAt,
            IsIncomeValidationRequested = true,
            IncomeValidationRequestedAt = DateTime.UtcNow.AddDays(-39),
            IncomeRangeId = range.Id,
            IncomeValidatedAt = DateTime.UtcNow.AddDays(-37),
            EmploymentType = EmploymentType.Employee,
            IncomeValidationMethod = IncomeValidationMethod.Payslips,
            PayslipsProvidedCount = 3,
            EmployerName = "Acme Portugal Lda",
            EmployerNif = "500999888",
            EmploymentStartDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            CoTenantUserId = coTenantId,
            CoTenantJoinedAt = DateTime.UtcNow.AddDays(-42),
            CoTenantIncomeRangeId = range.Id,
            CoTenantIncomeValidatedAt = DateTime.UtcNow.AddDays(-37),
            CoTenantEmploymentType = EmploymentType.SelfEmployed,
            CoTenantIncomeValidationMethod = IncomeValidationMethod.ActivityWithGreenReceipts,
            CoTenantPayslipsProvidedCount = 2,
            CoTenantEmployerName = "62010 - Programação",
            CoTenantEmployerNif = "501222333",
            CoTenantEmploymentStartDate = new DateTime(2021, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            GuarantorRequestNote = "Preciso de fiador com NIF PT."
        };

        var guarantorId = Guid.NewGuid();
        app.GuarantorId = guarantorId;
        app.Guarantors.Add(new Guarantor
        {
            Id = guarantorId,
            ApplicationId = app.Id,
            UserId = Guid.NewGuid(),
            InvitedByUserId = tenantId,
            GuestEmail = "fiador@test.pt",
            GuestEmailBlindIndex = "blind-idx",
            GuestName = "António Fiador",
            GuestPhoneNumber = "+351911222333",
            GuestAddress = "Rua da Liberdade 10",
            GuestPostalCode = "1000-001",
            GuestAccessToken = "raw-or-hashed-token",
            CreatedFromIp = "hash-ip",
            IdentityMatchEvidenceHash = "evidence-hash",
            InviteStatus = GuarantorInviteStatus.Accepted,
            IncomeRangeId = range.Id,
            EmployerName = "Empresa Fiador SA",
            EmployerNif = "509888777",
            LandlordRequestNote = "Nota do senhorio"
        });

        app.CoTenantInvites.Add(new ApplicationCoTenantInvite
        {
            Id = Guid.NewGuid(),
            ApplicationId = app.Id,
            InviterUserId = tenantId,
            InviteeEmail = "cotenant@test.pt",
            InviteeUserId = coTenantId,
            Status = CoTenantInviteStatus.Accepted,
            CreatedFromIp = "hash-ip"
        });

        app.History.Add(new ApplicationHistory
        {
            Id = Guid.NewGuid(),
            ApplicationId = app.Id,
            ActorId = tenantId,
            Action = "Criada",
            Message = "Texto de apresentação pessoal",
            EventData = "[\"2026-10-01\"]",
            CreatedAt = app.CreatedAt
        });
        app.History.Add(new ApplicationHistory
        {
            Id = Guid.NewGuid(),
            ApplicationId = app.Id,
            ActorId = property.LandlordId,
            Action = "Candidatura Rejeitada",
            Message = "Rejeitada",
            CreatedAt = rejectedAt
        });

        catalogDb.Applications.Add(app);
        await catalogDb.SaveChangesAsync();

        await job.RunCleanupAsync();

        var purged = await catalogDb.Applications
            .Include(a => a.History)
            .Include(a => a.Guarantors)
            .Include(a => a.CoTenantInvites)
            .FirstAsync(a => a.Id == app.Id);

        // Minimal audit skeleton preserved
        Assert.Equal(app.Id, purged.Id);
        Assert.Equal(property.Id, purged.PropertyId);
        Assert.Equal(ApplicationStatus.Rejected, purged.Status);
        Assert.Equal(rejectedAt, purged.RejectedAt);
        Assert.NotNull(purged.DataPurgedAt);

        // PII and income-validation artifacts purged
        Assert.Equal(Guid.Empty, purged.TenantId);
        Assert.Null(purged.TenantNif);
        Assert.Equal(string.Empty, purged.Message);
        Assert.Equal(string.Empty, purged.TenantProposedDates);
        Assert.Null(purged.LandlordProposedDate);
        Assert.Null(purged.FinalVisitDate);
        Assert.Null(purged.IncomeRangeId);
        Assert.Null(purged.IncomeValidatedAt);
        Assert.Null(purged.EmployerName);
        Assert.Null(purged.EmployerNif);
        Assert.Null(purged.PayslipsProvidedCount);
        Assert.Null(purged.CoTenantUserId);
        Assert.Null(purged.CoTenantIncomeRangeId);
        Assert.Null(purged.CoTenantEmployerName);
        Assert.Null(purged.CoTenantEmployerNif);
        Assert.Null(purged.GuarantorId);
        Assert.Null(purged.GuarantorRequestNote);

        // Guarantor PII scrubbed & token revoked
        var purgedGuarantor = Assert.Single(purged.Guarantors);
        Assert.Null(purgedGuarantor.UserId);
        Assert.Null(purgedGuarantor.GuestName);
        Assert.Null(purgedGuarantor.GuestPhoneNumber);
        Assert.Null(purgedGuarantor.GuestAddress);
        Assert.Null(purgedGuarantor.GuestEmailBlindIndex);
        Assert.Null(purgedGuarantor.EmployerName);
        Assert.Null(purgedGuarantor.IncomeRangeId);
        Assert.Matches("^[0-9a-f]{64}$", purgedGuarantor.GuestAccessToken);
        Assert.NotEqual("raw-or-hashed-token", purgedGuarantor.GuestAccessToken);
        Assert.StartsWith("purged-", purgedGuarantor.GuestEmail);

        // Co-tenant invite PII scrubbed
        var purgedInvite = Assert.Single(purged.CoTenantInvites);
        Assert.Null(purgedInvite.InviteeUserId);
        Assert.Null(purgedInvite.CreatedFromIp);
        Assert.StartsWith("purged-", purgedInvite.InviteeEmail);

        // History scrubbed + GDPR purge audit entry appended
        Assert.Equal(3, purged.History.Count);
        Assert.Contains(purged.History, h => h.Action == "Dados Pessoais Purgados (RGPD)" && h.ActorId == Guid.Empty);
        var originalCreatedHistory = purged.History.First(h => h.Action == "Criada");
        Assert.Equal(Guid.Empty, originalCreatedHistory.ActorId);
        Assert.Null(originalCreatedHistory.Message);
        Assert.Null(originalCreatedHistory.EventData);

        // Admin audit log entry written
        var adminAudit = await adminDb.AuditLogs.SingleAsync(a =>
            a.Action == "application.gdpr_purge"
            && a.EntityType == "Application"
            && a.EntityId == app.Id.ToString());
        Assert.Equal(Guid.Empty, adminAudit.AdminUserId);
        Assert.Contains("GDPR art. 5(1)(e)", adminAudit.Reason!);

        // Idempotent re-run: does not duplicate audit entries
        var secondRunCount = await job.PurgeRejectedApplicantsAsync();
        Assert.Equal(0, secondRunCount);
        Assert.Equal(1, await adminDb.AuditLogs.CountAsync());
    }

    [Fact]
    public async Task RunCleanupAsync_RejectedApplicationWithinWindow_RemainsUntouched()
    {
        var (job, catalogDb, _, adminDb) = CreateHarness(retentionDays: 30);
        var (property, range) = SeedPropertyAndSalaryRange(catalogDb);

        var tenantId = Guid.NewGuid();
        var app = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = tenantId,
            TenantNif = "123456789",
            Message = "Candidato recente",
            Status = ApplicationStatus.Rejected,
            CreatedAt = DateTime.UtcNow.AddDays(-20),
            UpdatedAt = DateTime.UtcNow.AddDays(-10),
            RejectedAt = DateTime.UtcNow.AddDays(-10),
            IncomeRangeId = range.Id,
            EmployerName = "Empresa Recente Lda"
        };
        catalogDb.Applications.Add(app);
        await catalogDb.SaveChangesAsync();

        await job.RunCleanupAsync();

        var reloaded = await catalogDb.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Null(reloaded.DataPurgedAt);
        Assert.Equal(tenantId, reloaded.TenantId);
        Assert.Equal("123456789", reloaded.TenantNif);
        Assert.Equal("Candidato recente", reloaded.Message);
        Assert.Equal(range.Id, reloaded.IncomeRangeId);
        Assert.Equal("Empresa Recente Lda", reloaded.EmployerName);
        Assert.Empty(await adminDb.AuditLogs.ToListAsync());
    }

    [Fact]
    public async Task RunCleanupAsync_NonRejectedOldApplications_RemainUntouched()
    {
        var (job, catalogDb, _, adminDb) = CreateHarness(retentionDays: 14);
        var (property, range) = SeedPropertyAndSalaryRange(catalogDb);

        var oldAccepted = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = Guid.NewGuid(),
            TenantNif = "234567899",
            Message = "Contrato ativo há meses",
            Status = ApplicationStatus.LeaseActive,
            CreatedAt = DateTime.UtcNow.AddDays(-90),
            UpdatedAt = DateTime.UtcNow.AddDays(-80),
            IncomeRangeId = range.Id,
            EmployerName = "Empresa Ativa SA"
        };
        var oldPending = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = Guid.NewGuid(),
            TenantNif = "299999998",
            Message = "Pendente",
            Status = ApplicationStatus.Pending,
            CreatedAt = DateTime.UtcNow.AddDays(-45),
            UpdatedAt = DateTime.UtcNow.AddDays(-45)
        };
        catalogDb.Applications.AddRange(oldAccepted, oldPending);
        await catalogDb.SaveChangesAsync();

        await job.RunCleanupAsync();

        var acceptedAfter = await catalogDb.Applications.FirstAsync(a => a.Id == oldAccepted.Id);
        var pendingAfter = await catalogDb.Applications.FirstAsync(a => a.Id == oldPending.Id);

        Assert.Null(acceptedAfter.DataPurgedAt);
        Assert.Equal("234567899", acceptedAfter.TenantNif);
        Assert.Equal("Contrato ativo há meses", acceptedAfter.Message);
        Assert.Equal(range.Id, acceptedAfter.IncomeRangeId);

        Assert.Null(pendingAfter.DataPurgedAt);
        Assert.Equal("299999998", pendingAfter.TenantNif);
        Assert.Equal("Pendente", pendingAfter.Message);
        Assert.Empty(await adminDb.AuditLogs.ToListAsync());
    }

    [Fact]
    public async Task GetRetentionDays_ZeroConfigured_FallsBackToDefault30AndDoesNotPurgeRecentRejection()
    {
        var (job, catalogDb, _, adminDb) = CreateHarness(retentionDays: 0);
        var (property, _) = SeedPropertyAndSalaryRange(catalogDb);

        var service = new RejectedApplicantRetentionService(
            catalogDb,
            NullLogger<RejectedApplicantRetentionService>.Instance,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [RejectedApplicantRetentionService.RetentionConfigKey] = "0"
                })
                .Build());
        Assert.Equal(RejectedApplicantRetentionService.DefaultRetentionDays, service.GetRetentionDays());

        var app = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = property.Id,
            TenantId = Guid.NewGuid(),
            TenantNif = "123456789",
            Message = "Rejeitada hoje",
            Status = ApplicationStatus.Rejected,
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            UpdatedAt = DateTime.UtcNow.AddDays(-1),
            RejectedAt = DateTime.UtcNow.AddDays(-1)
        };
        catalogDb.Applications.Add(app);
        await catalogDb.SaveChangesAsync();

        await job.RunCleanupAsync();

        var reloaded = await catalogDb.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Null(reloaded.DataPurgedAt);
        Assert.Equal("123456789", reloaded.TenantNif);
        Assert.Empty(await adminDb.AuditLogs.ToListAsync());
    }
}
