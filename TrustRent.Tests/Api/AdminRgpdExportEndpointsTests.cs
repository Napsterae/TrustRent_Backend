using TrustRent.Modules.Communications.Contracts.Database;
using TrustRent.Modules.Communications.Models;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustRent.Modules.Admin;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Admin.Endpoints;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Admin.Services;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Models.ReferenceData;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Storage;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public class AdminRgpdExportEndpointsTests
{
    [Fact]
    public async Task Export_WithSeededDataAcrossModules_ReturnsAllSectionsAndWritesAudit()
    {
        await using var harness = await RgpdHarness.CreateAsync();
        var userId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();

        harness.IdentityDb.Users.Add(new User
        {
            Id = userId,
            Name = "Ana Teste",
            Email = "ana@example.com",
            PasswordHash = "hash",
            Nif = "123456789",
            NifBlindIndex = "blind-nif-value",
            EmailBlindIndex = "blind-email-value",
            PhoneNumberBlindIndex = "blind-phone-value",
            PhoneCountryCode = "+351",
            PhoneNumber = "912345678",
            IsIdentityVerified = true,
            IsNoDebtVerified = true,
            TrustScore = 77,
            CreatedAt = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        });

        var salaryRange = new SalaryRange
        {
            Id = Guid.NewGuid(),
            Code = "R_1000_2000",
            Label = "1.000 - 2.000 EUR",
            DisplayOrder = 1
        };
        harness.CatalogDb.SalaryRanges.Add(salaryRange);
        var appId = Guid.NewGuid();
        harness.CatalogDb.Applications.Add(new Application
        {
            Id = appId,
            PropertyId = propertyId,
            TenantId = userId,
            Status = ApplicationStatus.Accepted,
            IncomeRangeId = salaryRange.Id,
            IncomeRange = salaryRange,
            DurationMonths = 12,
            CreatedAt = new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc)
        });
        harness.CatalogDb.Properties.Add(new Property
        {
            Id = propertyId,
            LandlordId = userId,
            Title = "T1 Lisboa",
            Price = 900m,
            CreatedAt = new DateTime(2025, 1, 15, 0, 0, 0, DateTimeKind.Utc)
        });

        harness.LeasingDb.Leases.Add(new Lease
        {
            Id = leaseId,
            PropertyId = propertyId,
            TenantId = userId,
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Active,
            MonthlyRent = 900m,
            StartDate = new DateTime(2025, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            DurationMonths = 12,
            LateSince = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2025, 2, 20, 0, 0, 0, DateTimeKind.Utc)
        });
        harness.LeasingDb.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = leaseId,
            TenantId = userId,
            LandlordId = landlordId,
            Type = PaymentType.MonthlyRent,
            Status = PaymentStatus.Succeeded,
            Amount = 900m,
            PlatformFee = 90m,
            LandlordAmount = 810m,
            RentAmount = 900m,
            Currency = "eur",
            CreatedAt = new DateTime(2025, 3, 5, 0, 0, 0, DateTimeKind.Utc),
            PaidAt = new DateTime(2025, 3, 5, 12, 0, 0, DateTimeKind.Utc)
        });

        harness.CatalogDb.TrustExchanges.Add(new TrustExchange
        {
            ApplicationId = appId, Participants = TrustExchange.Audience(appId, propertyId, userId, userId, false),
            ApplicantGrant = "secret-grant"
        });
        harness.CatalogDb.TrustExchangeEvents.Add(new TrustExchangeEvent
        {
            Id = Guid.NewGuid(), ApplicationId = appId, Action = "request", Digest = "private-digest"
        });
        harness.LeasingDb.Reviews.AddRange(
            new Review { ReviewerId = landlordId, ReviewedUserId = userId, Comment = "blind-comment", Status = ReviewStatus.Submitted },
            new Review { ReviewerId = userId, ReviewedUserId = landlordId, Comment = "my-comment", Reply = "private-reply", Status = ReviewStatus.Hidden });
        harness.LeasingDb.LeaseSignatures.AddRange(
            new LeaseSignature { LeaseId = leaseId, UserId = userId, SigningIp = "192.0.2.1", ChallengeId = "secret-challenge" },
            new LeaseSignature { LeaseId = leaseId, UserId = landlordId, SigningIp = "192.0.2.2", SequenceOrder = 2 });
        harness.LeasingDb.LeaseTerminationRequests.Add(new LeaseTerminationRequest
        {
            Id = Guid.NewGuid(),
            LeaseId = leaseId,
            RequestedById = userId,
            TerminationType = "EarlyTermination",
            Reason = "Mudanca de cidade",
            RequestedAt = new DateTime(2025, 10, 1, 0, 0, 0, DateTimeKind.Utc),
            EarliestTerminationDate = new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            ProposedTerminationDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            OneThirdDate = new DateTime(2025, 7, 1, 0, 0, 0, DateTimeKind.Utc),
            Status = "Pending"
        });

        foreach (var actor in new[] { userId, landlordId })
        {
            var log = new LegalCommunicationLog
            {
                LeaseId = leaseId, SenderId = actor, RecipientId = actor == userId ? landlordId : userId,
                CommunicationType = "NonRenewalResponse"
            };
            harness.LeasingDb.LegalCommunicationLogs.Add(log);
            harness.LeasingDb.NoticeDeliveries.Add(new NoticeDelivery
            {
                CommunicationId = log.Id, ActorId = actor, RecipientId = log.RecipientId, Revision = 1,
                Reference = actor == userId ? "my-reference" : "private-reference",
                DeliveredContent = "letter", ContentHash = "hash", Method = "RegisteredPost", Declaration = "statement"
            });
        }

        harness.CommunicationsDb.PlatformTermsAcceptances.AddRange(
            new PlatformTermsAcceptance { UserId = userId, Version = "1.1.0", BodyHtml = "Original", ContentHash = "mine", AcceptedAt = DateTime.UtcNow },
            new PlatformTermsAcceptance { UserId = Guid.NewGuid(), Version = "1.1.1", BodyHtml = "Other", ContentHash = "other", AcceptedAt = DateTime.UtcNow });
        await harness.CommunicationsDb.SaveChangesAsync();

        harness.AdminDb.ConsentRecords.Add(new ConsentRecord
        {
            Id = Guid.NewGuid(),
            OpenedByUserId = userId,
            ConsentStatus = "granted",
            PurposesJson = "{}",
            Mechanism = "accept_all",
            CreatedAt = new DateTime(2025, 1, 1, 10, 0, 0, DateTimeKind.Utc)
        });
        harness.AdminDb.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            AdminUserId = Guid.NewGuid(),
            Action = "user.suspend", Reason = "internal-audit",
            EntityType = "User",
            EntityId = userId.ToString(),
            CreatedAt = new DateTime(2025, 4, 1, 0, 0, 0, DateTimeKind.Utc)
        });

        await harness.IdentityDb.SaveChangesAsync();
        await harness.CatalogDb.SaveChangesAsync();
        await harness.LeasingDb.SaveChangesAsync();
        await harness.AdminDb.SaveChangesAsync();

        var adminId = Guid.NewGuid();
        var response = await harness.SendAdminAsync(
            $"/api/admin/users/{userId}/rgpd-export", adminId, PermissionCodes.UsersRgpdExport);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("trustrent-rgpd-export/v2", payload.GetProperty("format").GetString());
        var evidence = payload.GetProperty("rentalEvidence");
        Assert.Single(evidence.GetProperty("exchanges").EnumerateArray());
        Assert.Single(evidence.GetProperty("reviews").EnumerateArray());
        Assert.Contains("my-comment", evidence.GetRawText());
        Assert.Contains("192.0.2.1", evidence.GetRawText());
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("payments")[0].GetProperty("platformFee").ValueKind);
        foreach (var restricted in new[] { "private-reply", "blind-comment", "192.0.2.2", "internal-audit",
                     "secret-challenge", "secret-grant", "private-digest", landlordId.ToString() })
            Assert.DoesNotContain(restricted, payload.GetRawText());
        Assert.Equal(userId, payload.GetProperty("subject").GetProperty("id").GetGuid());
        Assert.Equal("Ana Teste", payload.GetProperty("profile").GetProperty("name").GetString());
        Assert.Equal("123456789", payload.GetProperty("profile").GetProperty("nif").GetString());
        Assert.Equal(1, payload.GetProperty("applications").GetArrayLength());
        Assert.Equal("1.000 - 2.000 EUR", payload.GetProperty("applications")[0].GetProperty("incomeRangeLabel").GetString());
        Assert.Equal(1, payload.GetProperty("properties").GetArrayLength());
        Assert.Equal(1, payload.GetProperty("leases").GetArrayLength());
        Assert.Equal(1, payload.GetProperty("payments").GetArrayLength());
        Assert.Equal(1, payload.GetProperty("terminationRequests").GetArrayLength());
        var deliveries = payload.GetProperty("noticeDeliveries");
        Assert.Equal(2, deliveries.GetArrayLength());
        Assert.Contains("my-reference", deliveries.GetRawText());
        Assert.DoesNotContain("private-reference", deliveries.GetRawText());
        var accepted = Assert.Single(payload.GetProperty("platformTermsAcceptances").EnumerateArray());
        Assert.Equal("mine", accepted.GetProperty("contentHash").GetString());
        Assert.Equal(1, payload.GetProperty("consents").GetArrayLength());
        Assert.Equal(1, payload.GetProperty("adminAuditEntries").GetArrayLength());

        // Blind-indexed values are never exposed raw; only "indexed": true markers.
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("blind-nif-value", body);
        Assert.DoesNotContain("blind-email-value", body);
        Assert.DoesNotContain("blind-phone-value", body);
        Assert.Contains('"' + "nifIndexed" + '"' + ":true", body);
        Assert.Contains('"' + "emailIndexed" + '"' + ":true", body);
        Assert.Contains('"' + "phoneIndexed" + '"' + ":true", body);

        var audit = await harness.AdminDb.AuditLogs.FirstOrDefaultAsync(a =>
            a.AdminUserId == adminId
            && a.Action == "user.rgpd_export"
            && a.EntityId == userId.ToString());
        Assert.NotNull(audit);
    }

    
    [Fact]
    public async Task Export_WithoutPermission_ReturnsForbiddenAndWritesNoAudit()
    {
        await using var harness = await RgpdHarness.CreateAsync();
        var userId = Guid.NewGuid();
        harness.IdentityDb.Users.Add(new User
        {
            Id = userId,
            Name = "Bruno Teste",
            Email = "bruno@example.com",
            PasswordHash = "hash"
        });
        await harness.IdentityDb.SaveChangesAsync();

        // Admin authenticated but without the users.rgpd_export permission claim.
        var response = await harness.SendAdminAsync($"/api/admin/users/{userId}/rgpd-export", Guid.NewGuid());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await harness.AdminDb.AuditLogs
            .Where(a => a.Action == "user.rgpd_export")
            .ToListAsync());
    }

    [Fact]
    public async Task Export_ForCoTenantOnly_ExcludesPrimaryApplicantPiiAndOtherAuthoredTerminationReason()
    {
        await using var harness = await RgpdHarness.CreateAsync();
        var primaryTenantId = Guid.NewGuid();
        var coTenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        harness.IdentityDb.Users.Add(new User
        {
            Id = coTenantId,
            Name = "Carlos CoInquilino",
            Email = "carlos@example.com",
            PasswordHash = "hash",
            Nif = "299888777",
            CreatedAt = new DateTime(2025, 1, 5, 0, 0, 0, DateTimeKind.Utc)
        });

        var primaryRange = new SalaryRange
        {
            Id = Guid.NewGuid(),
            Code = "R_PRIMARY",
            Label = "3.000 - 4.000 EUR",
            DisplayOrder = 1
        };
        var coTenantRange = new SalaryRange
        {
            Id = Guid.NewGuid(),
            Code = "R_COTENANT",
            Label = "1.500 - 2.000 EUR",
            DisplayOrder = 2
        };
        harness.CatalogDb.SalaryRanges.AddRange(primaryRange, coTenantRange);
        harness.CatalogDb.Applications.Add(new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = propertyId,
            TenantId = primaryTenantId,
            CoTenantUserId = coTenantId,
            Status = ApplicationStatus.Accepted,
            DurationMonths = 12,
            TenantNif = "111222333",
            Message = "Mensagem privada do candidato principal",
            ShareProfile = true,
            IncomeRangeId = primaryRange.Id,
            IncomeRange = primaryRange,
            IsIncomeValidationRequested = true,
            IncomeValidatedAt = new DateTime(2025, 2, 2, 0, 0, 0, DateTimeKind.Utc),
            EmploymentType = EmploymentType.Employee,
            EmployerName = "Empresa Confidencial SA",
            EmployerNif = "500111222",
            CoTenantIncomeRangeId = coTenantRange.Id,
            CoTenantIncomeRange = coTenantRange,
            IsCoTenantIncomeValidationRequested = true,
            CoTenantIncomeValidatedAt = new DateTime(2025, 2, 3, 0, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc)
        });

        harness.LeasingDb.Leases.Add(new Lease
        {
            Id = leaseId,
            PropertyId = propertyId,
            TenantId = primaryTenantId,
            CoTenantId = coTenantId,
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid(),
            Status = LeaseStatus.Active,
            MonthlyRent = 1100m,
            StartDate = new DateTime(2025, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            DurationMonths = 12,
            CreatedAt = new DateTime(2025, 2, 20, 0, 0, 0, DateTimeKind.Utc)
        });

        harness.LeasingDb.LeaseTerminationRequests.Add(new LeaseTerminationRequest
        {
            Id = Guid.NewGuid(),
            LeaseId = leaseId,
            RequestedById = primaryTenantId,
            TerminationType = "EarlyTermination",
            Reason = "Motivo pessoal do inquilino principal",
            RequestedAt = new DateTime(2025, 9, 1, 0, 0, 0, DateTimeKind.Utc),
            EarliestTerminationDate = new DateTime(2025, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            ProposedTerminationDate = new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            OneThirdDate = new DateTime(2025, 7, 1, 0, 0, 0, DateTimeKind.Utc),
            Status = "Pending"
        });

        await harness.IdentityDb.SaveChangesAsync();
        await harness.CatalogDb.SaveChangesAsync();
        await harness.LeasingDb.SaveChangesAsync();

        var response = await harness.SendAdminAsync(
            $"/api/admin/users/{coTenantId}/rgpd-export", Guid.NewGuid(), PermissionCodes.UsersRgpdExport);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("111222333", body);
        Assert.DoesNotContain("Mensagem privada do candidato principal", body);
        Assert.DoesNotContain("Empresa Confidencial SA", body);
        Assert.DoesNotContain("500111222", body);
        Assert.DoesNotContain("3.000 - 4.000 EUR", body);
        Assert.DoesNotContain("Motivo pessoal do inquilino principal", body);

        var payload = JsonDocument.Parse(body).RootElement;
        var app = payload.GetProperty("applications")[0];
        Assert.Equal("CoTenant", app.GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Null, app.GetProperty("tenantNif").ValueKind);
        Assert.Equal(JsonValueKind.Null, app.GetProperty("message").ValueKind);
        Assert.Equal(JsonValueKind.Null, app.GetProperty("shareProfile").ValueKind);
        Assert.Equal(JsonValueKind.Null, app.GetProperty("incomeRangeLabel").ValueKind);
        Assert.Equal(JsonValueKind.Null, app.GetProperty("employerName").ValueKind);
        Assert.Equal(JsonValueKind.Null, app.GetProperty("employmentType").ValueKind);
        Assert.Equal("1.500 - 2.000 EUR", app.GetProperty("coTenantIncomeRangeLabel").GetString());

        var term = payload.GetProperty("terminationRequests")[0];
        Assert.False(term.GetProperty("requestedByMe").GetBoolean());
        Assert.Equal(JsonValueKind.Null, term.GetProperty("reason").ValueKind);
    }

    [Fact]
    public async Task Export_UnknownUser_ReturnsNotFound()
    {
        await using var harness = await RgpdHarness.CreateAsync();
        var response = await harness.SendAdminAsync(
            $"/api/admin/users/{Guid.NewGuid()}/rgpd-export", Guid.NewGuid(), PermissionCodes.UsersRgpdExport);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("Active")]
    [InlineData("CoTenant")]
    [InlineData("Guarantor")]
    [InlineData("Dispute")]
    [InlineData("Refund")]
    [InlineData("Deposit")]
    [InlineData("Credit")]
    [InlineData("Exit")]
    public async Task AccountRemovalRoutesOpenObligationsToOneInternalCase(string reason)
    {
        await using var harness = await RgpdHarness.CreateAsync();
        var id = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var lease = new Lease
        {
            Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), TenantId = Guid.NewGuid(),
            Status = reason is "Active" or "CoTenant" or "Guarantor" ? LeaseStatus.Active : LeaseStatus.Expired
        };
        if (reason == "Guarantor") lease.GuarantorUserId = id;
        else if (reason == "CoTenant") lease.CoTenantId = id;
        else lease.LandlordId = id;
        harness.IdentityDb.Users.Add(new User { Id = id, Email = "person@example.test", Name = "Private name" });
        await harness.IdentityDb.SaveChangesAsync();
        var db = harness.LeasingDb;
        db.Add(lease);
        if (reason == "Dispute") db.Add(new LeaseDispute { LeaseId = lease.Id, Kind = "Deposit" });
        if (reason is "Refund" or "Deposit") db.Add(new Payment
        {
            LeaseId = lease.Id, LandlordId = id, TenantId = lease.TenantId,
            Type = reason == "Refund" ? PaymentType.DepositRefund : PaymentType.InitialPayment,
            Status = reason == "Refund" ? PaymentStatus.Processing : PaymentStatus.Succeeded, DepositAmount = 100
        });
        if (reason == "Credit") db.Add(new ActivationCredit { LandlordId = id, State = CreditState.RefundPending });
        if (reason == "Exit") db.Add(new MutualExit { LeaseId = lease.Id, State = "Completed",
            ReturnsJson = JsonSerializer.Serialize(new[] { new ExitReturn(Guid.NewGuid(), lease.TenantId, 20, true) }) });
        await db.SaveChangesAsync();

        for (var i = 0; i < 2; i++)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/users/{id}/anonymize")
            {
                Content = JsonContent.Create(new { reason = "case" })
            };
            req.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
            req.Headers.Add(TestAuthHandler.UserIdHeader, admin.ToString());
            req.Headers.Add(TestAuthHandler.PermsHeader, PermissionCodes.UsersAnonymize);
            var response = await harness.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("review_required", await response.Content.ReadAsStringAsync());
        }
        var original = await harness.IdentityDb.Users.AsNoTracking().SingleAsync();
        Assert.Null(original.AnonymizedAt);
        Assert.False(original.IsSuspended);
        Assert.Equal("person@example.test", original.Email);
        var ticket = await harness.AdminDb.SupportTickets.Include(x => x.Messages).SingleAsync();
        Assert.Null(ticket.OpenedByUserId);
        Assert.True(Assert.Single(ticket.Messages).IsInternalNote);
        Assert.Equal("user.removal_review", (await harness.AdminDb.AuditLogs.SingleAsync()).Action);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuspensionNeedsReasonAndOnlySharesAnExplicitNotice(bool shareReason)
    {
        await using var harness = await RgpdHarness.CreateAsync();
        var id = Guid.NewGuid();
        var admin = Guid.NewGuid();
        harness.IdentityDb.Users.Add(new User { Id = id, Email = "subject@example.test", Name = "Private name" });
        await harness.IdentityDb.SaveChangesAsync();

        Task<HttpResponseMessage> Decide(string reason, bool restore = false)
        {
            var action = restore ? "unsuspend" : "suspend";
            var req = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/users/{id}/{action}")
            {
                Content = JsonContent.Create(new { reason, shareReason })
            };
            req.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
            req.Headers.Add(TestAuthHandler.UserIdHeader, admin.ToString());
            req.Headers.Add(TestAuthHandler.PermsHeader, restore ? PermissionCodes.UsersUnsuspend : PermissionCodes.UsersSuspend);
            return harness.Client.SendAsync(req);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await Decide(" ")).StatusCode);
        (await Decide("Notice")).EnsureSuccessStatusCode();
        var account = await harness.IdentityDb.Users.AsNoTracking().SingleAsync();
        Assert.Equal(shareReason ? "Notice" : null, account.SuspensionNotice);
        (await Decide("", true)).EnsureSuccessStatusCode();
        Assert.Null((await harness.IdentityDb.Users.AsNoTracking().SingleAsync()).SuspensionNotice);
    }

    [Fact]
    public async Task ProfileRemovalRequiresPermissionAndDoesNotCopyIdentityIntoAudit()
    {
        await using var harness = await RgpdHarness.CreateAsync();
        var id = Guid.NewGuid();
        var admin = Guid.NewGuid();
        harness.IdentityDb.Users.Add(new User { Id = id, Email = "subject@example.test", Name = "Private name",
            Nif = "123456789", PhoneNumber = "912345678" });
        await harness.IdentityDb.SaveChangesAsync();

        Task<HttpResponseMessage> Remove(string reason, string permission)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/users/{id}/anonymize")
            {
                Content = JsonContent.Create(new { reason })
            };
            req.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
            req.Headers.Add(TestAuthHandler.UserIdHeader, admin.ToString());
            req.Headers.Add(TestAuthHandler.PermsHeader, permission);
            return harness.Client.SendAsync(req);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await Remove("case", PermissionCodes.UsersRgpdExport)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Remove("   ", PermissionCodes.UsersAnonymize)).StatusCode);
        Assert.Empty(await harness.AdminDb.AuditLogs.ToListAsync());
        Assert.Equal(HttpStatusCode.OK, (await Remove("case", PermissionCodes.UsersAnonymize)).StatusCode);
        var audit = await harness.AdminDb.AuditLogs.SingleAsync();
        Assert.Equal("user.anonymize", audit.Action);
        Assert.Equal("case", audit.Reason);
        foreach (var value in new[] { "subject@example.test", "Private name", "123456789", "912345678" })
            Assert.DoesNotContain(value, JsonSerializer.Serialize(audit));
        var cleared = await harness.IdentityDb.Users.AsNoTracking().SingleAsync();
        Assert.True(cleared.IsSuspended);
        Assert.Null(cleared.PhoneNumber);
        Assert.Null(cleared.Nif);
    }

    [Fact]
    public async Task StorageReportProtectsMetadataAndAuditsHolds()
    {
        await using var harness = await RgpdHarness.CreateAsync();
        var file = new DocumentRecord { Id = Guid.NewGuid(), ScopeId = Guid.NewGuid(), Purpose = Purpose.Energy,
            Revision = Guid.NewGuid(), Digest = "private-data", KeyId = "secret-id", Audience = "private-group",
            Slot = 1, State = DocumentState.Ready, ExpiresAt = DateTime.UtcNow.AddDays(1) };
        harness.LeasingDb.Documents.Add(file);
        await harness.LeasingDb.SaveChangesAsync();
        var actor = Guid.NewGuid();
        const string url = "/api/admin/settings/storage";
        Assert.Equal(HttpStatusCode.Forbidden, (await harness.SendAdminAsync(url, actor)).StatusCode);
        var report = await harness.SendAdminAsync(url, actor, PermissionCodes.SettingsRead);
        var json = await report.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        Assert.Contains(file.Id.ToString(), json);
        Assert.DoesNotContain(file.ScopeId.ToString(), json);
        Assert.DoesNotContain(file.Digest, json);
        Assert.DoesNotContain(file.KeyId, json);
        Assert.DoesNotContain(file.Audience, json);

        Task<HttpResponseMessage> Hold(string reason, params string[] permissions)
        {
            var req = new HttpRequestMessage(HttpMethod.Put, $"{url}/{file.Id}/hold")
            {
                Content = JsonContent.Create(new { preserve = true, file.Revision, reason })
            };
            req.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
            req.Headers.Add(TestAuthHandler.UserIdHeader, actor.ToString());
            req.Headers.Add(TestAuthHandler.PermsHeader, string.Join(",", permissions));
            return harness.Client.SendAsync(req);
        }
        var both = new[] { PermissionCodes.SettingsRead, PermissionCodes.SettingsEdit };
        Assert.Equal(HttpStatusCode.Forbidden, (await Hold("case", PermissionCodes.SettingsRead)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Hold("", both)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Hold("case", both)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Hold("case", both)).StatusCode);
        Assert.True((await harness.LeasingDb.Documents.AsNoTracking().SingleAsync()).Hold);
        Assert.Equal("storage.hold", (await harness.AdminDb.AuditLogs.SingleAsync()).Action);
    }

    private sealed class RgpdHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly IServiceScope _scope;

        private RgpdHarness(WebApplication app, IServiceScope scope)
        {
            _app = app;
            _scope = scope;
            Client = app.GetTestClient();
            IdentityDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            CatalogDb = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            LeasingDb = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
            CommunicationsDb = scope.ServiceProvider.GetRequiredService<CommunicationsDbContext>();
            AdminDb = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
        }

        public HttpClient Client { get; }
        public IdentityDbContext IdentityDb { get; }
        public CatalogDbContext CatalogDb { get; }
        public LeasingDbContext LeasingDb { get; }
        public CommunicationsDbContext CommunicationsDb { get; }
        public AdminDbContext AdminDb { get; }

        public Task<HttpResponseMessage> SendAdminAsync(string url, Guid adminId, params string[] grantedPermissions)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
            request.Headers.Add(TestAuthHandler.UserIdHeader, adminId.ToString());
            if (grantedPermissions.Length != 0)
                request.Headers.Add(TestAuthHandler.PermsHeader, string.Join(",", grantedPermissions));
            return Client.SendAsync(request);
        }

        public static async Task<RgpdHarness> CreateAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Development
            });
            builder.WebHost.UseTestServer();

            var dbSuffix = Guid.NewGuid().ToString();
            builder.Services.AddDbContext<LeasingDbContext>(o => o.UseInMemoryDatabase($"leasing-{dbSuffix}"));
            builder.Services.AddDbContext<CatalogDbContext>(o => o.UseInMemoryDatabase($"catalog-{dbSuffix}"));
            builder.Services.AddDbContext<CommunicationsDbContext>(o => o.UseInMemoryDatabase($"communications-{dbSuffix}"));
            builder.Services.AddDbContext<AdminDbContext>(o => o.UseInMemoryDatabase($"admin-{dbSuffix}"));
            builder.Services.AddDbContext<IdentityDbContext>(o => o.UseInMemoryDatabase($"identity-{dbSuffix}"));

            builder.Services.AddScoped<IAuditLogService, AuditLogService>();

            builder.Services
                .AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.PublicScheme;
                    options.DefaultChallengeScheme = TestAuthHandler.PublicScheme;
                })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.PublicScheme, _ => { })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(AdminModuleExtensions.AuthScheme, _ => { });

            builder.Services.AddAuthorization(options =>
            {
                foreach (var permission in PermissionCodes.Catalog.Select(c => c.Code))
                {
                    options.AddPolicy(
                        AdminAuthorizationExtensions.PolicyName(permission),
                        policy =>
                        {
                            policy.AuthenticationSchemes = new[] { AdminModuleExtensions.AuthScheme };
                            policy.RequireAuthenticatedUser();
                            policy.RequireClaim(TestAuthHandler.PermissionClaimType, permission);
                        });
                }
            });

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapAdminUsersPublicEndpoints();
            app.MapAdminStorageEndpoints();
            await app.StartAsync();

            var scope = app.Services.CreateScope();
            return new RgpdHarness(app, scope);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            _scope.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string PublicScheme = "TestPublic";
        public const string SchemeHeader = "X-Test-Scheme";
        public const string UserIdHeader = "X-Test-UserId";
        public const string PermsHeader = "X-Test-Perms";
        public const string PermissionClaimType = "permission";

        public TestAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(SchemeHeader, out var schemeValues)
                || schemeValues.ToString() != Scheme.Name
                || !Request.Headers.TryGetValue(UserIdHeader, out var userIdValues)
                || !Guid.TryParse(userIdValues.ToString(), out var userId))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim> { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) };
            if (Request.Headers.TryGetValue(PermsHeader, out var permsValues))
            {
                foreach (var code in permsValues.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries))
                    claims.Add(new Claim(PermissionClaimType, code.Trim()));
            }

            var identity = new ClaimsIdentity(claims, Scheme.Name);
            var principal = new ClaimsPrincipal(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
