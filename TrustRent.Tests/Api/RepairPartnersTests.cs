using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;
using System.Net.Http.Json;
using TrustRent.Api.Endpoints;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Models.ReferenceData;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TrustRent.Api.Services;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;
using static TrustRent.Modules.Leasing.Models.RepairStage;

namespace TrustRent.Tests.Api;

public sealed partial class RepairPartnersTests : IDisposable
{
    private static DbContextOptions<T> Options<T>() where T : DbContext =>
        new DbContextOptionsBuilder<T>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static DbContextOptions<LeasingDbContext> LeasingOptions()
    {
        if (Environment.GetEnvironmentVariable("WK_REPAIRS_DB") is not { Length: > 0 } cs)
            return Options<LeasingDbContext>();
        var target = new Npgsql.NpgsqlConnectionStringBuilder(cs);
        Assert.Equal("127.0.0.1", target.Host);
        Assert.Equal("wk_repairs", target.Database);
        return new DbContextOptionsBuilder<LeasingDbContext>().UseNpgsql(cs).Options;
    }
    private readonly DbContextOptions<LeasingDbContext> options = LeasingOptions();
    private readonly IdentityDbContext users = new(Options<IdentityDbContext>());
    private readonly CatalogDbContext catalog = new(Options<CatalogDbContext>());
    private readonly LeasingDbContext db;
    private readonly RepairPartners service;
    private readonly Guid owner = Guid.NewGuid(), resident = Guid.NewGuid(), a = Guid.NewGuid(), b = Guid.NewGuid();
    private readonly Ticket ticket;
    private readonly Mock<IApplicationPdfScanner> scanner = new();
    private readonly Mock<IEmailService> sender = new();
    private readonly Mock<INotificationService> alerts = new();
    private readonly IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Partners:LegalEnabled"] = "true", ["Frontend:BaseUrl"] = "https://example.org" }).Build();
    private RepairPartners Create(LeasingDbContext store) => new(store, catalog, users,
        new RepairMail(users, sender.Object, config, NullLogger<RepairMail>.Instance, notifications: alerts.Object), config);

    public RepairPartnersTests()
    {
        db = new LeasingDbContext(options);
        foreach (var id in new[] { owner, resident, a, b })
            users.Users.Add(new User { Id = id, Email = id + "@example.org" });
        users.SaveChanges();
        var home = new Property { Id = Guid.NewGuid(), LandlordId = owner, District = "Braga",
            Municipality = "Braga", Latitude = 41.55, Longitude = -8.42, Street = "Morada privada" };
        catalog.Properties.Add(home);
        catalog.SaveChanges();
        var lease = new Lease { Id = Guid.NewGuid(), ApplicationId = Guid.NewGuid(), PropertyId = home.Id, Status = LeaseStatus.Active,
            LandlordId = owner, TenantId = resident };
        db.Leases.Add(lease);
        ticket = new Ticket { Id = Guid.NewGuid(), TenantId = resident, LandlordId = owner, LeaseId = lease.Id,
            Description = "Dados pessoais", Attachments = [new TicketAttachment { Id = Guid.NewGuid(), StorageUrl = "private.jpg" }] };
        db.Tickets.Add(ticket);
        foreach (var id in new[] { a, b })
            db.RepairPartners.Add(new RepairPartner { Id = id, Name = id == a ? "Perto" : "Longe",
                Trades = ["Canalização"], Status = PartnerStatus.Approved, District = id == a ? "Braga" : "Faro",
                Latitude = id == a ? 41.55 : 37.02, Longitude = -8.42, RadiusKm = 2 });
        db.SaveChanges();
        service = Create(db);
    }

    private Task Invite() => service.InviteAsync(ticket.Id, owner, new([a,b], "Canalização", "Sifão partido", []), default);
    private Task Upload(RepairInvitation job, Guid actor, RepairFileKind kind, decimal total, Guid? expected = null) =>
        service.UploadAsync(job.Id, actor, kind, total, "Detalhes", expected,
            () => Task.FromResult(new byte[] { 1, 2, 3 }), scanner.Object, default);
    private Task Decide(RepairInvitation job, Guid actor, string action, Guid? expected = null) =>
        service.DecideAsync(job.Id, actor, new(action, expected), default);

    private async Task<(RepairInvitation First, RepairInvitation Second)> Quotes()
    {
        await Invite();
        var first = db.RepairInvitations.Single(j => j.PartnerId == a);
        var second = db.RepairInvitations.Single(j => j.PartnerId == b);
        await Upload(first, a, RepairFileKind.Quote, 120);
        await Upload(second, b, RepairFileKind.Quote, 85);
        return (first, second);
    }

    [Fact]
    public async Task OnlyLandlordCanCompareAndAwardCurrentVersion()
    {
        var before = System.Text.Json.JsonSerializer.Serialize(await service.BoardAsync(ticket.Id, owner, default));
        Assert.True(before.IndexOf("Perto", StringComparison.Ordinal) < before.IndexOf("Longe", StringComparison.Ordinal));
        var (first, second) = await Quotes();
        var view = System.Text.Json.JsonSerializer.Serialize(await service.PartnerViewAsync(first.Id, a, default));
        Assert.DoesNotContain("private.jpg", view);
        Assert.DoesNotContain("Morada privada", view);
        Assert.DoesNotContain("Dados pessoais", view);
        Assert.DoesNotContain(second.QuoteId.ToString()!, view);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PartnerViewAsync(first.Id, b, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.DownloadAsync(first.Id, second.QuoteId!.Value, a, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Decide(first, resident, "award", first.QuoteId));
        var previous = first.QuoteId;
        await Decide(first, owner, "revision", previous);
        await Upload(first, a, RepairFileKind.Quote, 95);
        await Assert.ThrowsAsync<RepairRuleException>(() => Decide(first, owner, "award", previous));
        await Decide(first, owner, "award", first.QuoteId);
        Assert.Equal(NotSelected, second.Stage);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PartnerViewAsync(second.Id, b, default));
        Assert.Equal(first.Id, ticket.AwardedInvitationId);
        Assert.Equal(2, first.Files.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyConfirmedWorkAllowsInvoiceAndDirectPayment(bool partnerReports)
    {
        var (first, _) = await Quotes();
        await Decide(first, owner, "award", first.QuoteId);
        await Decide(first, resident, partnerReports ? "share" : "mediate");
        Assert.Equal(partnerReports, RepairWorkflow.CanSeeContact(first));
        await Assert.ThrowsAsync<RepairRuleException>(() => Decide(first, a, "scheduled"));
        await service.DecideAsync(first.Id, a, new("proposeVisit", null, DateTimeOffset.UtcNow.AddDays(2)), default);
        var firstOffer = first.VisitRevision;
        await Assert.ThrowsAsync<RepairRuleException>(() => service.DecideAsync(first.Id, a, new("acceptVisit", null, null, firstOffer), default));
        var counter = DateTimeOffset.UtcNow.AddDays(3);
        await service.DecideAsync(first.Id, resident, new("proposeVisit", null, counter, firstOffer), default);
        await Assert.ThrowsAsync<RepairRuleException>(() => service.DecideAsync(first.Id, a, new("acceptVisit", null, null, firstOffer), default));
        await service.DecideAsync(first.Id, a, new("acceptVisit", null, null, first.VisitRevision), default);
        Assert.Equal(counter.UtcDateTime, first.ScheduledAtUtc);
        foreach (var actor in new[] { resident, owner, a })
            alerts.Verify(n => n.SendNotificationAsync(actor, It.IsAny<string>(),
                It.Is<string>(msg => msg.Contains("confirmada")), It.IsAny<Guid?>()), Times.Once);
        sender.Verify(m => m.SendEmailAsync(a + "@example.org", It.IsAny<string>(),
            It.Is<string>(html => html.Contains("/parceiros?pedido=" + first.Id) && html.Contains("confirmada"))), Times.Once);
        if (partnerReports)
        {
            await Decide(first, a, "done");
            await Assert.ThrowsAsync<RepairRuleException>(() => Upload(first, a, RepairFileKind.Invoice, 120));
            await Assert.ThrowsAsync<RepairRuleException>(() => Decide(first, resident, "confirm"));
            await Decide(first, owner, "verify");
        }
        else await Decide(first, resident, "confirm");
        Assert.False(RepairWorkflow.CanSeeContact(first));
        Assert.Equal(TicketStatus.Resolved, ticket.Status);
        await Assert.ThrowsAsync<RepairRuleException>(() => Upload(first, a, RepairFileKind.Invoice, 140));
        await Upload(first, a, RepairFileKind.Invoice, 120);
        await Upload(first, owner, RepairFileKind.Proof, 120, first.InvoiceId);
        await Decide(first, a, "received", first.ProofId);
        Assert.Equal(TicketStatus.Closed, ticket.Status);
        Assert.False(await db.Payments.AnyAsync(p => p.LeaseId == ticket.LeaseId));
        Assert.Equal(new byte[] { 1, 2, 3 }, await service.DownloadAsync(first.Id, first.InvoiceId!.Value, owner, default));
    }

    [Fact]
    public async Task ConcurrentSelectionsCannotProduceTwoWinners()
    {
        var (first, second) = await Quotes();
        using var concurrent = new LeasingDbContext(options);
        var other = Create(concurrent);
        await other.BoardAsync(ticket.Id, owner, default);
        await Decide(first, owner, "award", first.QuoteId);
        var error = await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
            other.DecideAsync(second.Id, owner, new("award", second.QuoteId), default));
        Assert.True(error is DbUpdateConcurrencyException || error.InnerException is Npgsql.PostgresException { SqlState: "23505" });
        using var check = new LeasingDbContext(options);
        Assert.Equal(first.Id, check.RepairInvitations.Single(j => j.TicketId == ticket.Id && j.AwardedAt != null).Id);
    }

    [Fact]
    public async Task AdminReviewRequiresCurrentRevisionBeforePublication()
    {
        var id = Guid.NewGuid();
        users.Users.Add(new User { Id = id, Email = id + "@example.org" });
        await users.SaveChangesAsync();
        catalog.Municipalities.Add(new Municipality { Name = "Braga", District = new District { Name = "Braga" } });
        await catalog.SaveChangesAsync();
        var input = new PartnerApplication("Equipa local", "123456789", ["Pintura"], "Braga", "Braga",
            41.55, -8.42, 30, "Visita gratuita", true, "+351212345678", "Equipa local");
        await service.ApplyAsync(id, input, default);
        var partner = db.RepairPartners.Single(p => p.Id == id);
        var old = partner.Revision;
        await service.ReviewAsync(id, new(old, "ChangesRequested", "Confirmar horários"), default);
        await service.ApplyAsync(id, input with { Revision = partner.Revision, Terms = "Visita gratuita aos sábados" }, default);
        await Assert.ThrowsAsync<RepairRuleException>(() => service.ReviewAsync(id, new(old, "Approved", null), default));
        async Task<string> Board() => System.Text.Json.JsonSerializer.Serialize(await service.BoardAsync(ticket.Id, owner, default));
        Assert.DoesNotContain("Equipa local", await Board());
        await service.ReviewAsync(id, new(partner.Revision, "Approved", null), default);
        Assert.Contains("Equipa local", await Board());
        Assert.DoesNotContain("123456789", await Board());
        await service.ReviewAsync(id, new(partner.Revision, "Suspended", "Verificação"), default);
        Assert.DoesNotContain("Equipa local", await Board());
    }

    [Fact]
    public async Task SharedPhotoNeedsActiveInvitationAndNeverExposesOriginalLink()
    {
        var photo = ticket.Attachments.Single().Id;
        await service.InviteAsync(ticket.Id, owner, new([a], "Canalização", "Sifão partido", [photo]), default);
        var bid = db.RepairInvitations.Single(j => j.PartnerId == a);
        var json = System.Text.Json.JsonSerializer.Serialize(await service.PartnerViewAsync(bid.Id, a, default));
        Assert.Contains(photo.ToString(), json);
        Assert.DoesNotContain("private.jpg", json);
        Assert.Equal("private.jpg", await service.PhotoSourceAsync(bid.Id, photo, a, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PhotoSourceAsync(bid.Id, photo, b, default));
        await Decide(bid, owner, "decline");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PhotoSourceAsync(bid.Id, photo, a, default));
    }

    [Fact]
    public async Task SuggestionIsPrivateAndReopeningNeverRestoresAccess()
    {
        await service.InviteAsync(ticket.Id, resident, new([a], "Canalização", null, []), default);
        var bid = db.RepairInvitations.Single(j => j.PartnerId == a);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.PartnerViewAsync(bid.Id, a, default));
        await Invite();
        await service.PartnerViewAsync(bid.Id, a, default);
        ticket.Status = TicketStatus.Resolved;
        await db.CloseRepairBidsAsync(ticket);
        await db.SaveChangesAsync();
        ticket.Status = TicketStatus.Open;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PartnerViewAsync(bid.Id, a, default));
    }

    [Fact]
    public async Task HttpUploadChecksScannerBeforePersistingProposal()
    {
        await Invite();
        var bid = db.RepairInvitations.Single(j => j.PartnerId == a);
        await using var app = TestApp(a);
        await app.StartAsync();
        using var client = app.GetTestClient();
        var path = $"/api/repair-jobs/{bid.Id}";
        using var detail = await client.GetAsync(path);
        detail.EnsureSuccessStatusCode();
        Assert.True(detail.Headers.CacheControl?.NoStore);
        scanner.Setup(s => s.InspectAsync(It.IsAny<byte[]>(), null, It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new("application/pdf");
        form.Add(content, "file", "estimate.pdf");
        client.DefaultRequestHeaders.Add("X-WeKaza-Document", "1");
        client.DefaultRequestHeaders.Add("X-Repair-Note", Uri.EscapeDataString("Substituição do sifão"));
        var result = await client.PostAsync(path + "/repair-pdf?kind=Quote&total=70.05", form);
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, result.StatusCode);
        db.ChangeTracker.Clear();
        Assert.Equal(Invited, db.RepairInvitations.Single(i => i.Id == bid.Id).Stage);
        Assert.Empty(db.RepairInvitations.Include(j => j.Files).Single(i => i.Id == bid.Id).Files);

        scanner.Setup(s => s.InspectAsync(It.IsAny<byte[]>(), null, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        using var success = await client.PostAsync(path + "/repair-pdf?kind=Quote&total=70.05", form);
        success.EnsureSuccessStatusCode();
        db.ChangeTracker.Clear();
        var proposal = db.RepairInvitations.Include(j => j.Files).Single(i => i.Id == bid.Id);
        Assert.Equal(Quoted, proposal.Stage);
        var file = Assert.Single(proposal.Files);
        Assert.Equal(70.05m, file.Total);
        Assert.Equal("Substituição do sifão", file.Note);
        Assert.Equal(new byte[] { 1, 2, 3 }, await client.GetByteArrayAsync(path + "/files/" + file.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateLegalRequestRequiresConflictCheckExplicitReleaseAndLiveAccess(bool includeContract)
    {
        var client = includeContract ? owner : resident;
        var other = includeContract ? resident : owner;
        var lawyer = db.RepairPartners.Single(p => p.Id == a);
        lawyer.IsLawyer = true;
        lawyer.ListedAt = DateTime.UtcNow;
        lawyer.Trades = ["Renovação"];
        lawyer.Registration = "1234L";
        lawyer.Status = PartnerStatus.Pending;
        var lease = db.Leases.Single(l => l.Id == ticket.LeaseId);
        lease.ContractFilePath = "private.pdf";
        lease.ContractSignedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<RepairRuleException>(() => service.ReviewAsync(a, new(lawyer.Revision, "Approved", null), default));
        await service.ReviewAsync(a, new(lawyer.Revision, "Approved", null, true), default);
        var contracts = new Mock<TrustRent.Modules.Leasing.Contracts.Interfaces.ILeaseService>();
        contracts.Setup(x => x.GenerateContractAsync(lease.Id, client)).ReturnsAsync(new byte[] { 1, 2 });
        sender.Invocations.Clear();
        var input = new LegalInvitation(lawyer.Revision, "Renovação", "Confidencial", true);
        await service.InviteLawyerAsync(lease.Id, client, input, default);
        var row = db.LegalRequests.Single(r => r.LeaseId == lease.Id);
        var before = System.Text.Json.JsonSerializer.Serialize(await service.LegalViewAsync(row.Id, a, default));
        Assert.DoesNotContain("Confidencial", before);
        Assert.DoesNotContain("Renova", before);
        Assert.DoesNotContain(row.Id.ToString(), System.Text.Json.JsonSerializer.Serialize(await service.CasesAsync(lease.Id, other, default)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.LegalViewAsync(row.Id, other, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.LegalViewAsync(row.Id, b, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.DecideLegalAsync(row.Id, client, new("release", row.Revision), default));
        await service.DecideLegalAsync(row.Id, a, new("clear", row.Revision), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.LegalContractAsync(row.Id, a, contracts.Object, default));
        await service.DecideLegalAsync(row.Id, client, new("release", row.Revision, includeContract, !includeContract), default);
        var body = System.Text.Json.JsonSerializer.Serialize(await service.LegalViewAsync(row.Id, a, default));
        Assert.Contains("Confidencial", body);
        Assert.Equal(!includeContract, body.Contains("\"payments\":[]"));
        if (includeContract) Assert.Equal(new byte[] { 1, 2 }, await service.LegalContractAsync(row.Id, a, contracts.Object, default));
        else await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.LegalContractAsync(row.Id, a, contracts.Object, default));
        await service.DecideLegalAsync(row.Id, client, new("close", row.Revision), default);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.LegalViewAsync(row.Id, a, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.LegalContractAsync(row.Id, a, contracts.Object, default));
        sender.Verify(s => s.SendEmailAsync(other + "@example.org", It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        Assert.True(db.LegalAccesses.Count(x => x.RequestId == row.Id) >= 6);
    }

    [Fact]
    public async Task PartnerTemplatesKeepAuthenticatedUrlAfterSeeding()
    {
        using var messages = new TrustRent.Modules.Communications.Contracts.Database.CommunicationsDbContext(
            Options<TrustRent.Modules.Communications.Contracts.Database.CommunicationsDbContext>());
        using var admin = new TrustRent.Modules.Admin.Contracts.Database.AdminDbContext(
            Options<TrustRent.Modules.Admin.Contracts.Database.AdminDbContext>());
        var content = new CommunicationContentService(messages, admin, config);
        await TrustRent.Modules.Communications.Seeds.CommunicationsSeeder.SeedAsync(messages);
        var templates = TrustRent.Shared.Communications.CommunicationCatalog.EmailTemplates
            .Where(t => t.Key.StartsWith("partners.")).ToArray();
        Assert.Equal(6, templates.Length);
        foreach (var template in templates)
        {
            var url = "https://example.org/parceiros?pedido=" + ticket.Id;
            var rendered = await content.RenderEmailTemplateAsync(template.Key,
                new Dictionary<string, string?> { ["PartnerMessage"] = "Teste de aviso", ["PartnerUrl"] = url });
            Assert.Contains(url, rendered.BodyHtml);
            Assert.Contains("Teste de aviso", rendered.BodyHtml);
            Assert.DoesNotContain("{{", rendered.BodyHtml);
        }
    }

    [Fact]
    public async Task ApprovedProfileEditsKeepIdentityAndReviewIntact()
    {
        catalog.Municipalities.Add(new Municipality { Name = "Braga", District = new District { Name = "Braga" } });
        await catalog.SaveChangesAsync();
        var profile = db.RepairPartners.Single(p => p.Id == a);
        profile.CompanyName = "Empresa de Braga";
        profile.TaxNumber = "123456789";
        await db.SaveChangesAsync();
        var form = new PartnerApplication(profile.Name, profile.TaxNumber, ["Pintura"], "Braga", "Braga",
            41.55, -8.42, 30, "Visita gratuita", true, "+351212345678", profile.CompanyName,
            "https://example.org", Revision: profile.Revision);
        await Assert.ThrowsAsync<RepairRuleException>(() => service.ApplyAsync(a, form with { Phone = "" }, default));
        await Assert.ThrowsAsync<RepairRuleException>(() => service.ApplyAsync(a, form with { Website = "http://example.org" }, default));
        await Assert.ThrowsAsync<RepairRuleException>(() => service.ApplyAsync(a, form with { TaxNumber = "123456780" }, default));
        await service.ApplyAsync(a, form, default);
        Assert.Equal(PartnerStatus.Approved, profile.Status);
        Assert.Equal(form.Phone, profile.Phone);
        Assert.Equal(form.Website, profile.Website);
        Assert.NotEqual(form.Revision, profile.Revision);
        await Assert.ThrowsAsync<RepairRuleException>(() => service.ApplyAsync(a, form, default));
    }

    [Fact]
    public async Task DirectoryLimitsPublicationAndRechecksSelectionBeforeSending()
    {
        var lawyer = db.RepairPartners.Single(p => p.Id == a);
        var lease = db.Leases.Single(l => l.Id == ticket.LeaseId);
        lawyer.IsLawyer = true;
        lawyer.Trades = ["Caução"];
        lawyer.Name = "Carolina Lima";
        lawyer.TaxNumber = "123456789";
        lawyer.Registration = "2001P";
        lawyer.ReviewNote = "Internal only";
        lawyer.Revision = Guid.NewGuid();
        await db.SaveChangesAsync();

        async Task<string> List(Guid actor) => System.Text.Json.JsonSerializer.Serialize(await service.CasesAsync(lease.Id, actor, default));
        var selection = new LegalInvitation(lawyer.Revision, "Caução", "Devolução da caução", true);
        Task InviteLegal(LegalInvitation request) => service.InviteLawyerAsync(lease.Id, resident, request, default);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => List(b));
        Assert.DoesNotContain("Carolina Lima", await List(owner));
        await Assert.ThrowsAsync<RepairRuleException>(() => InviteLegal(selection));
        lawyer.ListedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        var directory = await List(resident);
        Assert.Contains("Carolina Lima", directory);
        Assert.Contains(lawyer.Revision.ToString(), directory);
        Assert.DoesNotContain("Internal only", directory);
        Assert.DoesNotContain("123456789", directory);
        Assert.DoesNotContain("Longe", directory);
        Assert.DoesNotContain("Latitude", directory);
        await Assert.ThrowsAsync<RepairRuleException>(() => InviteLegal(selection with { Confirmed = false }));
        await Assert.ThrowsAsync<RepairRuleException>(() => InviteLegal(selection with { Topic = "Renovação" }));
        lease.GuarantorUserId = a;
        await db.SaveChangesAsync();
        Assert.DoesNotContain("Carolina Lima", await List(owner));
        await Assert.ThrowsAsync<RepairRuleException>(() => InviteLegal(selection));
        lease.GuarantorUserId = null;
        lawyer.Status = PartnerStatus.Suspended;
        await db.SaveChangesAsync();
        Assert.DoesNotContain("Carolina Lima", await List(resident));
        await Assert.ThrowsAsync<RepairRuleException>(() => InviteLegal(selection));
        lawyer.Status = PartnerStatus.Approved;
        lawyer.Revision = Guid.NewGuid();
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<RepairRuleException>(() => InviteLegal(selection));
        var account = users.Users.Single(u => u.Id == a);
        account.IsSuspended = true;
        await users.SaveChangesAsync();
        Assert.DoesNotContain("Carolina Lima", await List(resident));
        var current = selection with { ListingId = lawyer.Revision };
        await Assert.ThrowsAsync<RepairRuleException>(() => InviteLegal(current));
        sender.Verify(x => x.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        account.IsSuspended = false;
        await users.SaveChangesAsync();
        await InviteLegal(current);
        await Assert.ThrowsAsync<RepairRuleException>(() => InviteLegal(current));
        Assert.Contains("\"hasRequest\":true", await List(resident));
        Assert.Contains("\"hasRequest\":false", await List(owner));
        Assert.DoesNotContain("Devolu", await List(owner));
        var expired = Assert.Single(await db.LegalRequests.Where(r => r.LeaseId == lease.Id).ToListAsync());
        expired.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        Assert.Contains("\"hasRequest\":false", await List(resident));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.LegalViewAsync(expired.Id, a, default));
        await using var app = TestApp(resident);
        await app.StartAsync();
        using var client = app.GetTestClient();
        var board = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/leases/{lease.Id}/legal-requests");
        Assert.Equal("Closed", board.GetProperty("requests")[0].GetProperty("status").GetString());
        sender.Verify(x => x.SendEmailAsync(a + "@example.org", It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    private WebApplication TestApp(Guid actor)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
        builder.Services.AddAuthorization();
        builder.Services.AddHttpClient();
        builder.Services.AddSingleton(Mock.Of<TrustRent.Modules.Leasing.Contracts.Interfaces.ILeaseService>());
        builder.Services.AddSingleton(service);
        builder.Services.AddSingleton(scanner.Object);
        builder.Services.AddSingleton(Mock.Of<IAuditLogService>());
        var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, actor.ToString())], "test"));
            await next();
        });
        app.UseAuthorization();
        app.MapRepairEndpoints();
        return app;
    }

    [Fact]
    public async Task HttpClientCanChooseAReviewedListingWithoutTypingCredentials()
    {
        var user = Guid.NewGuid();
        users.Users.Add(new User { Id = user, Email = "office@example.org" });
        await users.SaveChangesAsync();
        catalog.Municipalities.Add(new Municipality { Name = "Porto", District = new District { Name = "Porto" } });
        await catalog.SaveChangesAsync();
        var input = new PartnerApplication("Ana Reis", "123456789", ["Renovação"], "Porto", "Porto", 0, 0, 0,
            "Atendimento por marcação", true, "+351212345678", "Reis e Associados",
            IsLawyer: true, Registration: "9123P", ListInDirectory: true);
        await service.ApplyAsync(user, input, default);
        var lawyer = db.RepairPartners.Single(p => p.Id == user);
        await using var app = TestApp(owner);
        await app.StartAsync();
        using var client = app.GetTestClient();
        var url = $"/api/leases/{ticket.LeaseId}/legal-requests";
        async Task<System.Text.Json.JsonElement> Board() => await client.GetFromJsonAsync<System.Text.Json.JsonElement>(url);

        Assert.Equal(0, (await Board()).GetProperty("lawyers").GetArrayLength());
        await service.ReviewAsync(user, new(lawyer.Revision, "Approved", null, true), default);
        var card = (await Board()).GetProperty("lawyers")[0];
        Assert.Equal(input.CompanyName, card.GetProperty("companyName").GetString());
        Assert.False(card.TryGetProperty("taxNumber", out _));
        Assert.False(card.TryGetProperty("id", out _));
        var selection = new { listingId = card.GetProperty("listingId").GetGuid(), topic = "Renovação",
            brief = "Consultar o advogado.", confirmed = true };
        using var response = await client.PostAsJsonAsync(url, selection);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, response.StatusCode);
        var active = (await Board()).GetProperty("requests")[0];
        Assert.Equal("ConflictCheck", active.GetProperty("status").GetString());
        await service.ApplyAsync(user, input with { Revision = lawyer.Revision, ListInDirectory = false }, default);
        Assert.Equal(0, (await Board()).GetProperty("lawyers").GetArrayLength());
        var id = active.GetProperty("id").GetGuid();
        await service.LegalViewAsync(id, user, default);
        await service.DecideLegalAsync(id, owner, new("close", active.GetProperty("revision").GetGuid()), default);
        using var stale = await client.PostAsJsonAsync(url, selection);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, stale.StatusCode);
    }

    public void Dispose() { db.Dispose(); catalog.Dispose(); users.Dispose(); }
}
