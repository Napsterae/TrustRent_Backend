using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Moq;
using TrustRent.Api.Services;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Api;

public sealed partial class RepairPartnersTests
{
    [Fact]
    public async Task SharedRentHistorySeparatesAdvanceAndRefundWithoutRevealingServiceFees()
    {
        var row = await SharedRequestAsync();
        db.Payments.Add(new Payment { Id = Guid.NewGuid(), LeaseId = row.LeaseId, LandlordId = owner,
            StripePaymentIntentId = "pi_" + Guid.NewGuid().ToString("N"), TenantId = resident,
            RentAmount = 900, AdvanceRentAmount = 1800, FirstAdvanceMonth = new(2026, 3, 1),
            AdvanceMonths = 2, DepositAmount = 400, RefundedAmount = 400, PlatformFee = 35,
            Amount = 3100, Type = PaymentType.InitialPayment, Status = PaymentStatus.PartiallyRefunded });
        await db.SaveChangesAsync();
        var result = JsonSerializer.SerializeToElement(await service.LegalViewAsync(row.Id, a, default));
        var paid = result.GetProperty("details").GetProperty("payments")[0];
        Assert.Equal(1800, paid.GetProperty("AdvanceRentAmount").GetDecimal());
        Assert.Equal("2026-03-01", paid.GetProperty("FirstAdvanceMonth").GetString());
        Assert.Equal(2, paid.GetProperty("AdvanceMonths").GetInt32());
        Assert.Equal(400, paid.GetProperty("RefundedAmount").GetDecimal());
        Assert.False(paid.TryGetProperty("PlatformFee", out _));
    }

    private async Task<LegalRequest> SharedRequestAsync()
    {
        var lawyer = db.RepairPartners.Single(p => p.Id == a);
        lawyer.IsLawyer = true;
        lawyer.Trades = ["Caução"];
        lawyer.Registration = "2001P";
        lawyer.Revision = Guid.NewGuid();
        lawyer.ListedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await service.InviteLawyerAsync(ticket.LeaseId, resident,
            new(lawyer.Revision, "Caução", "Devolução da caução", true), default);
        var row = await db.LegalRequests.SingleAsync(r => r.LeaseId == ticket.LeaseId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.WorkspaceAsync(row.Id, a, 0, default));
        await service.DecideLegalAsync(row.Id, a, new("clear", row.Revision), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.WorkspaceAsync(row.Id, resident, 0, default));
        await service.DecideLegalAsync(row.Id, resident, new("release", row.Revision, Payments: true), default);
        return row;
    }

    [Fact]
    public async Task PrivateWorkspaceOnlyAcceptsCurrentOffersByTheOtherParty()
    {
        var row = await SharedRequestAsync();
        Task Act(Guid actor, LegalUpdate input) => service.UpdateWorkspaceAsync(row.Id, actor, input, default);
        var time = DateTimeOffset.UtcNow.AddDays(1);
        await Act(a, new(row.Revision, "consultation", "No escritório", Consultation: time));
        var proposed = row.PendingConsultationId;
        await Assert.ThrowsAsync<RepairRuleException>(() => Act(a, new(row.Revision, "acceptConsultation", ProposalId: proposed)));
        await Act(resident, new(row.Revision, "consultation", "Por telefone", Consultation: time.AddDays(1)));
        await Assert.ThrowsAsync<RepairRuleException>(() => Act(a, new(row.Revision, "acceptConsultation", ProposalId: proposed)));
        await Act(a, new(row.Revision, "acceptConsultation", ProposalId: row.PendingConsultationId));
        Assert.Equal(time.AddDays(1).ToUnixTimeSeconds(), new DateTimeOffset(row.ConsultationAtUtc!.Value).ToUnixTimeSeconds());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Act(resident, new(row.Revision, "fee", "Consulta", 3000)));
        await Act(a, new(row.Revision, "fee", "Consulta", 3000));
        var fee = row.PendingFeeId;
        await Act(a, new(row.Revision, "fee", "Consulta + parecer", 6000));
        var accepted = row.PendingFeeId;
        await Assert.ThrowsAsync<RepairRuleException>(() => Act(resident, new(row.Revision, "acceptFee", ProposalId: fee, Confirmed: true)));
        await Act(resident, new(row.Revision, "acceptFee", ProposalId: accepted, Confirmed: true));
        Assert.Equal(accepted, row.AgreedFeeId);
        Assert.False(await db.Payments.AnyAsync(p => p.LeaseId == row.LeaseId));
        await Act(a, new(row.Revision, "progress", "Em preparação"));
        Assert.Equal("Em preparação", row.Progress);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.WorkspaceAsync(row.Id, owner, 0, default));
    }

    [Fact]
    public async Task PrivateMessagesAndScannedFilesAreRevokedTogether()
    {
        var row = await SharedRequestAsync();
        await using var app = TestApp(resident);
        await app.StartAsync();
        using var client = app.GetTestClient();
        var url = $"/api/legal-requests/{row.Id}/workspace";
        var message = new LegalUpdate(row.Revision, "message", "Segue o comprovativo.");
        using var response = await client.PostAsJsonAsync(url, message);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        using var stale = await client.PostAsJsonAsync(url, message);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var thread = await client.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal(message.Content, thread.GetProperty("entries")[0].GetProperty("content").GetString());
        var bytes = new byte[] { 1, 2, 3 };
        Task UploadFile() => service.UploadLegalAsync(row.Id, resident, row.Revision, "Comprovativo",
            () => Task.FromResult(bytes), scanner.Object, default);
        scanner.SetupSequence(s => s.InspectAsync(bytes, null, default))
            .ThrowsAsync(new InvalidDataException()).Returns(Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidDataException>(UploadFile);
        Assert.False(await db.LegalEntries.AnyAsync(e => e.RequestId == row.Id && e.Kind == "document"));
        await UploadFile();
        var document = await db.LegalEntries.SingleAsync(e => e.RequestId == row.Id && e.Kind == "document");
        Assert.Equal(bytes, await service.DownloadLegalAsync(row.Id, a, document.Id, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.DownloadLegalAsync(row.Id, owner, document.Id, default));
        var other = new LegalRequest { LeaseId = row.LeaseId, RequesterId = resident, LawyerId = b,
            Status = LegalStatus.Shared, ExpiresAt = DateTime.UtcNow.AddDays(1), Brief = "Outra consulta" };
        var secondLawyer = db.RepairPartners.Single(p => p.Id == b);
        secondLawyer.IsLawyer = true;
        db.LegalRequests.Add(other);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.DownloadLegalAsync(other.Id, b, document.Id, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.DownloadLegalAsync(other.Id, resident, document.Id, default));
        await service.DecideLegalAsync(row.Id, resident, new("close", row.Revision), default);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.DownloadLegalAsync(row.Id, a, document.Id, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.WorkspaceAsync(row.Id, a, 0, default));
    }

    [Fact]
    public async Task ConsentRevocationWhileScanningPreventsPublication()
    {
        var row = await SharedRequestAsync();
        async Task<byte[]> Read()
        {
            await using var revoked = new TrustRent.Modules.Leasing.Contracts.Database.LeasingDbContext(options);
            await Create(revoked).DecideLegalAsync(row.Id, resident, new("close", row.Revision), default);
            return [1, 2, 3];
        }
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.UploadLegalAsync(row.Id, a, row.Revision,
            "Parecer", Read, scanner.Object, default));
        Assert.False(await db.LegalEntries.AnyAsync(e => e.RequestId == row.Id));
    }

    [Fact]
    public async Task IntakePauseAndRenewalRespectExistingConsent()
    {
        var row = await SharedRequestAsync();
        var profile = await db.RepairPartners.SingleAsync(p => p.Id == a);
        await service.SetIntakeAsync(a, new(profile.Revision, true), default);
        await Assert.ThrowsAsync<RepairRuleException>(() => service.InviteLawyerAsync(row.LeaseId, owner,
            new(profile.Revision, "Caução", "Outro pedido", true), default));
        await service.WorkspaceAsync(row.Id, a, 0, default);
        var expiry = DateTime.UtcNow.AddDays(1);
        row.ExpiresAt = expiry;
        await db.SaveChangesAsync();
        Task Renew(Guid actor) => service.UpdateWorkspaceAsync(row.Id, actor,
            new(row.Revision, "renew", Confirmed: true), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Renew(a));
        await Renew(resident);
        Assert.Equal(expiry.AddDays(30), row.ExpiresAt);
        Assert.True(row.IncludePayments);
        Assert.False(row.IncludeContract);
        await Assert.ThrowsAsync<RepairRuleException>(() => Renew(resident));
    }

    [Theory]
    [InlineData(LeaseStatus.TerminatedEarly)]
    [InlineData(LeaseStatus.Expired)]
    public async Task HistoricalLeaseRequiresFreshInvitationAndConsent(LeaseStatus status)
    {
        var row = await SharedRequestAsync();
        var lease = await db.Leases.SingleAsync(l => l.Id == row.LeaseId);
        lease.Status = status;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.WorkspaceAsync(row.Id, a, 0, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.LegalViewAsync(row.Id, a, default));
        var profile = await db.RepairPartners.SingleAsync(p => p.Id == a);
        var invite = new LegalInvitation(profile.Revision, "Caução", "Novo pedido", true);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.InviteLawyerAsync(row.LeaseId, resident, invite, default));
        await service.InviteLawyerAsync(row.LeaseId, resident, invite with { Historical = true }, default);
        var fresh = await db.LegalRequests.SingleAsync(r => r.LeaseId == lease.Id && r.ClosedAt == null);
        Assert.True(fresh.Historical);
        Assert.Equal(LegalStatus.ConflictCheck, fresh.Status);
        Assert.False(fresh.IncludePayments);
        Assert.False(fresh.IncludeContract);
        if (status != LeaseStatus.TerminatedEarly) return;
        var effective = DateTime.UnixEpoch.AddYears(55);
        db.LeaseTerminationRequests.Add(new LeaseTerminationRequest { LeaseId = lease.Id,
            Status = "Completed", ProposedTerminationDate = effective, RequestedById = resident });
        await db.SaveChangesAsync();
        await service.DecideLegalAsync(fresh.Id, a, new("clear", fresh.Revision), default);
        await service.DecideLegalAsync(fresh.Id, resident, new("release", fresh.Revision, false, true), default);
        var data = System.Text.Json.JsonSerializer.SerializeToElement(await service.LegalViewAsync(fresh.Id, a, default));
        Assert.Equal(effective, data.GetProperty("details").GetProperty("endDate").GetDateTime());
    }
}
