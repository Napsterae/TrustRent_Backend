using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Text.Json;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

public class ExitWorkflowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamedPartiesAgreeOnOneSnapshotWithoutGuarantorVeto(bool official)
    {
        var path = Directory.CreateTempSubdirectory("exit-test-");
        try { await RunAsync(path.FullName, official); }
        finally { path.Delete(true); }
    }

    private static async Task RunAsync(string path, bool official)
    {
        var options = new DbContextOptionsBuilder<LeasingDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new LeasingDbContext(options);
        var date = LeaseDecisionPolicy.Today;
        var lease = new Lease
        {
            Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), TenantId = Guid.NewGuid(), CoTenantId = Guid.NewGuid(),
            GuarantorUserId = Guid.NewGuid(), ContractType = official ? "Official" : "Informal",
            Status = LeaseStatus.Active, StartDate = date.AddDays(-3), EndDate = date.AddYears(1),
            MonthlyRent = 900, ContractFileHash = "original", ContractSignedAt = DateTime.UtcNow.AddDays(-4)
        };
        var first = new Payment { Id = Guid.NewGuid(), LeaseId = lease.Id, TenantId = lease.TenantId,
            LandlordId = lease.LandlordId, Type = PaymentType.InitialPayment, Amount = 900, RentAmount = 900,
            Status = PaymentStatus.Succeeded, StripePaymentIntentId = "pi_sample" };
        RentSchedule.SetAllocation(first, lease, lease.StartDate);
        var rule = new AdvanceRentPolicy();
        db.AddRange(lease, first, rule);
        await db.SaveChangesAsync();
        var notices = new Mock<INotificationService>();
        var users = new Mock<IUserService>();
        var provider = new Mock<ISigningProvider>();
        provider.SetupGet(p => p.Name).Returns("Documenso");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:ContractPath"] = path }).Build();
        var signing = new ExitSigning(db, provider.Object, users.Object,
            new SignedPdfVerificationService(NullLogger<SignedPdfVerificationService>.Instance), config);
        using var services = new ServiceCollection().AddSingleton(signing).BuildServiceProvider();
        var workflow = new MutualExitWorkflow(db, notices.Object, Mock.Of<ICatalogAccessService>(), services,
            NullLogger<MutualExitWorkflow>.Instance);
        var people = new[] { lease.LandlordId, lease.TenantId, lease.CoTenantId.Value };
        string[] names = ["Ana Martins", "Miguel Ferreira", "Joana Costa"];
        var emails = people.Select((_, i) => $"person{i}@example.test").ToArray();
        for (int i = 0; i < people.Length; i++)
            users.Setup(u => u.GetProfileDtoAsync(people[i])).ReturnsAsync(new UserProfileDto(people[i], names[i], emails[i],
                null, null, null!, null, null, null, false, null, "email", null, null, null, true, false, true, null, true, null, true, null, 0));
        var through = DateOnly.FromDateTime(date.AddDays(4));
        var quote = MutualExitBilling.Quote(lease, rule, through, null, [first]);
        var propose = new ExitAction("Propose", Hash: ExitSettlement.Fingerprint(lease, quote, [first]), Confirmed: true, Through: through);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.ActAsync(lease.Id, lease.GuarantorUserId.Value, propose));
        await workflow.ActAsync(lease.Id, people[0], propose);
        var exit = await db.MutualExits.SingleAsync();
        ExitAction Command(string action) => new(action, exit.Version, exit.TermsHash, true);
        await workflow.ActAsync(lease.Id, people[1], Command("Decline"));
        Assert.Null(lease.MutualThrough);
        await workflow.ActAsync(lease.Id, people[0], propose);
        exit = await db.MutualExits.SingleAsync(e => e.ClosedAt == null);
        await workflow.ActAsync(lease.Id, people[0], Command("Withdraw"));
        await workflow.ActAsync(lease.Id, people[0], propose);
        exit = await db.MutualExits.SingleAsync(e => e.ClosedAt == null);
        rule.MutualExitMode = "PaidPeriodEnd";
        var stale = Command("Accept");
        await workflow.ActAsync(lease.Id, people[0], stale);
        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.ActAsync(lease.Id, people[1], stale));
        await workflow.ActAsync(lease.Id, people[1], Command("Accept"));
        Assert.Null(lease.MutualThrough);
        await workflow.ActAsync(lease.Id, people[2], Command("Accept"));
        if (official)
        {
            Assert.Null(lease.MutualThrough);
            var original = await workflow.DocumentAsync(lease.Id, people[0], exit.Id);
            Assert.Equal(3, SignaturePlacement.Find(original, 3).Count);
            if (Environment.GetEnvironmentVariable("WK_EXIT_PDF") is string sample) await File.WriteAllBytesAsync(sample, original);
            var (signed, seal) = SigningEvidenceTests.Seal(original);
            config["ElectronicSignature:Documenso:SealSha256"] = seal;
            var ids = emails.ToDictionary(e => e, e => "recipient-" + e);
            provider.Setup(p => p.InitiateSigningAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<List<SignerInfo>>()))
                .ReturnsAsync(new InitiateSigningResult("exit", DateTime.UtcNow.AddDays(1), ids));
            provider.Setup(p => p.DownloadSignedDocumentAsync("exit")).ReturnsAsync(signed);
            var moments = new DateTime?[3];
            provider.Setup(p => p.InspectAsync("exit")).ReturnsAsync(() => new SigningSnapshot("exit",
                moments.All(x => x.HasValue) ? ProviderSigningStatus.Completed : ProviderSigningStatus.PartiallySigned,
                emails.Select((e, i) => new RecipientEvidence(ids[e], e, i + 1, moments[i], names[i])).ToList(), exit.TermsHash));
            for (int i = 0; i < people.Length; i++)
            {
                provider.Setup(p => p.GetEmbeddedUrlAsync("exit", emails[i])).ReturnsAsync(new EmbeddedUrlResult(
                    "https://example.test/sign", DateTime.UtcNow.AddMinutes(10), ids[emails[i]], exit.TermsHash, null, names[i]));
                await signing.OpenAsync(lease, exit, people[i]);
                await db.SaveChangesAsync();
                moments[i] = DateTime.UtcNow;
                await workflow.ProviderEventAsync("exit");
            }
            Assert.Equal(signed, await workflow.DocumentAsync(lease.Id, people[1], exit.Id));
            Assert.Equal("original", lease.ContractFileHash);
            await workflow.ProviderEventAsync("exit");
        }
        Assert.Equal("Agreed", exit.State);
        Assert.Equal(through, lease.MutualThrough);
        Assert.All(exit.Parties, x => Assert.NotEqual(lease.GuarantorUserId, x.UserId));
        notices.Verify(n => n.SendNotificationAsync(lease.GuarantorUserId.Value, "lease",
            It.Is<string>(x => x.Contains("obrigações anteriores")), lease.Id), Times.Once);
        var boundary = new LeaseBoundaryProcessor(db, notices.Object, NullLogger.Instance);
        await boundary.ProcessAsync(date.AddDays(4));
        Assert.Equal(LeaseStatus.Active, lease.Status);
        await boundary.ProcessAsync(date.AddDays(5));
        await boundary.ProcessAsync(date.AddDays(5));
        Assert.Equal(LeaseStatus.TerminatedEarly, lease.Status);
        Assert.Equal("Completed", exit.State);
        Assert.Single(exit.Returns);
        Assert.Equal(lease.TenantId, exit.Returns[0].PayerId);
        Assert.Null(lease.PropertyReleasedAt);
        Assert.Empty(db.Reviews);
        Assert.Single(db.Payments);
    }
}
