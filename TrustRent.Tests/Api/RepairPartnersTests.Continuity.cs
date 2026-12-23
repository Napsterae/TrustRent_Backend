using Microsoft.EntityFrameworkCore;
using TrustRent.Api.Services;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using static TrustRent.Modules.Leasing.Models.RepairStage;

namespace TrustRent.Tests.Api;

public sealed partial class RepairPartnersTests
{
    private Task Follow(RepairInvitation job, Guid actor, string action, string? note = null, int? stars = null,
        DateOnly? warranty = null) => service.DecideAsync(job.Id, actor,
        new(action, job.InvoiceId, VisitRevision: job.VisitRevision, Revision: ticket.RepairVersion,
            Note: note, Rating: stars, WarrantyUntil: warranty), default);

    private async Task<RepairInvitation> BookAsync()
    {
        var (job, _) = await Quotes();
        await Decide(job, owner, "award", job.QuoteId);
        await Decide(job, resident, "share");
        await service.DecideAsync(job.Id, a, new("proposeVisit", null, DateTimeOffset.UtcNow.AddDays(1)), default);
        await service.DecideAsync(job.Id, resident, new("acceptVisit", null, null, job.VisitRevision), default);
        return job;
    }

    [Fact]
    public void ReachingFileLimitCannotInvalidateCurrentProofOrBlockAnotherKind()
    {
        var job = new RepairInvitation { TicketId = ticket.Id, PartnerId = a, Stage = PaymentReported };
        ticket.AwardedInvitationId = job.Id;
        for (var i = 0; i < 30; i++)
            job.Files.Add(new RepairFile { Kind = RepairFileKind.Proof, InvitationId = job.Id });
        var proof = job.Files.Last().Id;
        job.ProofId = proof;
        RepairWorkflow.CheckVersionCapacity(job, RepairFileKind.Invoice);
        Assert.Throws<RepairRuleException>(() =>
            RepairWorkflow.Proceed(ticket, job, a, "checkProof", proof, DateTime.UtcNow));
        Assert.Equal(PaymentReported, job.Stage);
        Assert.Equal(proof, job.ProofId);
    }

    [Fact]
    public async Task PhotoCannotBeReturnedOnceAnotherSessionRevokesAccess()
    {
        var photo = ticket.Attachments.Single().Id;
        await service.InviteAsync(ticket.Id, owner, new([a], "Canalização", "Sifão partido", [photo]), default);
        var bid = db.RepairInvitations.Single(j => j.PartnerId == a);
        await service.PhotoSourceAsync(bid.Id, photo, a, default);
        await using var other = new LeasingDbContext(options);
        await Create(other).DecideAsync(bid.Id, owner, new("decline", null), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PhotoSourceAsync(bid.Id, photo, a, default));
    }

    [Fact]
    public async Task QuoteIsRejectedIfProfessionalLosesApprovalDuringUpload()
    {
        await Invite();
        var job = await db.RepairInvitations.SingleAsync(j => j.PartnerId == a);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.UploadAsync(job.Id, a, RepairFileKind.Quote, 90, "Reparação", null, async () =>
            {
                await using var other = new LeasingDbContext(options);
                (await other.RepairPartners.SingleAsync(p => p.Id == a)).Status = PartnerStatus.Suspended;
                await other.SaveChangesAsync();
                return new byte[] { 1 };
            }, scanner.Object, default));
        Assert.False(await db.RepairInvitations.AsNoTracking().AnyAsync(j => j.Id == job.Id && j.QuoteId != null));
    }

    [Fact]
    public async Task ReschedulingRemindsTheOtherParticipantBeforeTheOriginalVisit()
    {
        if (!db.Database.IsRelational()) return;
        var job = await BookAsync();
        await service.DecideAsync(job.Id, resident, new("proposeVisit", null, DateTimeOffset.UtcNow.AddDays(4), job.VisitRevision), default);
        job.UpdatedAt = DateTime.UtcNow.AddDays(-3);
        await db.SaveChangesAsync();
        alerts.Invocations.Clear();
        await service.RemindAsync(default);
        Assert.Single(alerts.Invocations, i => i.Arguments.Contains(a));
        Assert.DoesNotContain(alerts.Invocations, i => i.Arguments.Contains(resident));
    }

    [Fact]
    public async Task ReminderClaimsOnlyStaleInvitationsOnceOnPostgres()
    {
        if (!db.Database.IsRelational()) return;
        await Invite();
        var stale = await db.RepairInvitations.SingleAsync(j => j.PartnerId == a);
        stale.UpdatedAt = DateTime.UtcNow.AddDays(-3);
        await db.SaveChangesAsync();
        alerts.Invocations.Clear();
        await service.RemindAsync(default);
        await service.RemindAsync(default);
        await db.Entry(stale).ReloadAsync();
        Assert.NotNull(stale.RemindedAt);
        Assert.Null(await db.RepairInvitations.Where(j => j.PartnerId == b)
            .Select(j => j.RemindedAt).SingleAsync());
        Assert.Single(alerts.Invocations, i => i.Arguments.Contains(a));
    }

    [Fact]
    public async Task MissedVisitCanBeRebookedOrReplacedWithoutRestoringOldAccess()
    {
        var job = await BookAsync();
        await Assert.ThrowsAsync<RepairRuleException>(() => Follow(job, resident, "missed"));
        job.ScheduledAtUtc = DateTime.UtcNow.AddHours(-2);
        await db.SaveChangesAsync();
        await Follow(job, resident, "missed");
        Assert.Equal(Scheduling, job.Stage);
        Assert.Equal(1, job.MissedVisits);
        var old = ticket.RepairVersion;
        await Follow(job, resident, "dispute", "Sem resposta");
        Assert.False(RepairWorkflow.CanSeeContact(job));
        await Assert.ThrowsAsync<RepairRuleException>(() => Follow(job, a, "resolve", "Resolvido"));
        await Assert.ThrowsAsync<RepairRuleException>(() => service.DecideAsync(job.Id, owner,
            new("cancelAward", null, Revision: old, Note: "Não compareceu"), default));
        await Follow(job, resident, "resolve", "Ficou combinado procurar outro parceiro");
        await Assert.ThrowsAsync<RepairRuleException>(() => Follow(job, resident, "cancelAward", "Sem resposta"));
        await Follow(job, owner, "cancelAward", "Sem resposta");
        Assert.Null(ticket.AwardedInvitationId);
        Assert.False(job.ShareContact);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PartnerViewAsync(job.Id, a, default));
        await service.InviteAsync(ticket.Id, owner, new([b], "Canalização", "Novo convite", []), default);
        var other = await db.RepairInvitations.SingleAsync(j => j.PartnerId == b);
        Assert.Null(other.QuoteId);
        await Upload(other, b, RepairFileKind.Quote, 87);
        await Decide(other, owner, "award", other.QuoteId);
        Assert.Equal(other.Id, ticket.AwardedInvitationId);
        Assert.NotNull(job.AwardedAt);
        Assert.NotNull(job.CancelledAt);
    }

    [Fact]
    public async Task CreditRequiresCurrentApprovedInvoiceAndConfirmedTenantPayment()
    {
        var job = await BookAsync();
        await Decide(job, resident, "confirm");
        await Follow(job, a, "warranty", warranty: DateOnly.FromDateTime(DateTime.UtcNow.AddYears(1)));
        await Upload(job, a, RepairFileKind.Invoice, 90);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.DownloadAsync(job.Id, job.InvoiceId!.Value, resident, default));
        await Assert.ThrowsAsync<RepairRuleException>(() => Follow(job, owner, "cancelAward", "Erro no documento"));
        await Follow(job, owner, "offerOffset");
        await Assert.ThrowsAsync<RepairRuleException>(() => Follow(job, owner, "acceptOffset"));
        await Follow(job, owner, "withdrawOffset");
        await Assert.ThrowsAsync<RepairRuleException>(() => Follow(job, resident, "acceptOffset"));
        await Follow(job, owner, "offerOffset");
        await Follow(job, resident, "declineOffset");
        await Follow(job, owner, "offerOffset");
        await Follow(job, resident, "acceptOffset");
        await Assert.ThrowsAsync<RepairRuleException>(() => Follow(job, owner, "returnOffset"));
        await Follow(job, resident, "returnOffset");
        Assert.False(job.TenantPays);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.DownloadAsync(job.Id, job.InvoiceId!.Value, resident, default));
        await Follow(job, owner, "offerOffset");
        await Follow(job, resident, "acceptOffset");
        Assert.NotEmpty(await service.DownloadAsync(job.Id, job.InvoiceId!.Value, resident, default));
        await Assert.ThrowsAsync<RepairRuleException>(() => Upload(job, owner, RepairFileKind.Proof, 90, job.InvoiceId));
        await Upload(job, resident, RepairFileKind.Proof, 90, job.InvoiceId);
        await Assert.ThrowsAsync<RepairRuleException>(() => Follow(job, resident, "returnOffset"));
        Assert.Equal(0m, job.RentCredit);
        await Decide(job, a, "received", job.ProofId);
        Assert.Equal(90m, job.RentCredit);
        var lease = await db.Leases.SingleAsync(l => l.Id == ticket.LeaseId);
        foreach (var actor in new[] { resident, owner })
        {
            var statement = await FinanceLedger.ReadAsync(db, [lease], actor, actor == owner,
                LeaseDecisionPolicy.Today.Year, default);
            Assert.Equal(90m, Assert.Single(statement.Balances).Available);
            Assert.Equal(90m, Assert.Single(statement.Lines, line => line.Id == job.Id).Expense);
        }
        Assert.Equal(60m, await RepairCredit.ForCollectionAsync(db, ticket.LeaseId, resident, 60));
        Assert.Equal(0m, await RepairCredit.ForCollectionAsync(db, ticket.LeaseId, owner, 100));
        await Follow(job, owner, "rate", stars: 4);
        await Assert.ThrowsAsync<RepairRuleException>(() => Follow(job, owner, "rate", stars: 1));
        await Follow(job, resident, "rate", stars: 5);
        var profile = System.Text.Json.JsonSerializer.Serialize(await service.ProfileAsync(a, default));
        Assert.Contains("4.5", profile);
    }
}
