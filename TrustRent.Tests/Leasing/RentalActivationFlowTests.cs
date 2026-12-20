using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using TrustRent.Api.Endpoints;
using System.Net.Http.Json;
using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Leasing.Storage;
using TrustRent.Tests.Api;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

public class RentalActivationFlowTests
{
    [Fact]
    public void QuarterlyReviews_UseCalendarAnniversariesAndExcludeClosedManagement()
    {
        var start = new DateTime(2028, 1, 31, 0, 0, 0, DateTimeKind.Utc);
        var lease = new Lease { Status = LeaseStatus.Active, StartDate = start, EndDate = start.AddYears(1) };
        var first = start.AddMonths(3);
        Assert.False(ReviewService.QuarterlyReviewDue(lease, first.AddDays(-1)));
        Assert.True(ReviewService.QuarterlyReviewDue(lease, first));
        Assert.False(ReviewService.QuarterlyReviewDue(lease, first.AddDays(8)));
        Assert.False(ReviewService.QuarterlyReviewDue(lease, lease.EndDate));
        lease.ManagementEndedAt = first;
        Assert.False(ReviewService.QuarterlyReviewDue(lease, first));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task FourParties_OnlyReachActiveAfterConfirmedPayment(bool official, bool guest)
    {
        var folder = Directory.CreateTempSubdirectory("wekaza-flow-");
        try { await RunAsync(folder.FullName, official, guest); }
        finally { folder.Delete(true); }
    }

    private static SigningAcceptance Accept(Lease lease) => new(SigningConvention.Version, lease.ContractFileHash, true, true);

    internal static async Task RunAsync(string path, bool official, bool guest,
        TrustRent.Modules.Leasing.Storage.DocumentArchive? storage = null)
    {
        var catalogOptions = new DbContextOptionsBuilder<CatalogDbContext>();
        var leaseOptions = new DbContextOptionsBuilder<LeasingDbContext>();
        var connection = Environment.GetEnvironmentVariable("WEKAZA_ACTIVATION_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connection))
        {
            catalogOptions.UseInMemoryDatabase(Guid.NewGuid().ToString());
            leaseOptions.UseInMemoryDatabase(Guid.NewGuid().ToString());
        }
        else
        {
            // Only opt into migrations and synthetic writes on an isolated local test database.
            var target = new Npgsql.NpgsqlConnectionStringBuilder(connection);
            if (target.Host is not ("localhost" or "127.0.0.1" or "::1") ||
                target.Database?.StartsWith("wk106_", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("Use a separate local wk106_ database for activation tests.");
            catalogOptions.UseNpgsql(connection);
            leaseOptions.UseNpgsql(connection);
        }

        using var catalog = new CatalogDbContext(catalogOptions.Options);
        using var db = new LeasingDbContext(leaseOptions.Options);
        if (catalog.Database.IsNpgsql())
        {
            await catalog.Database.MigrateAsync();
            await db.Database.MigrateAsync();
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:ContractPath"] = path, ["Stripe:SecretKey"] = "sk_test_fake"
        }).Build();
        var notifications = Mock.Of<INotificationService>();
        var email = Mock.Of<IEmailService>();
        var jobs = Mock.Of<IBackgroundJobClient>();
        var users = new Mock<IUserService>();
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var co = Guid.NewGuid();
        var guarantor = Guid.NewGuid();
        var people = new[] { owner, tenant, co, guarantor };
        foreach (var id in people)
        {
            if (guest && id == guarantor) continue;
            var user = new User { Id = id, Name = "Pessoa " + Array.IndexOf(people, id), Nif = "234567899",
                Email = $"{id:N}@example.test", Address = "Rua do Exemplo", PostalCode = "1000-001" };
            users.Setup(u => u.GetProfileAsync(id)).ReturnsAsync(user);
            users.Setup(u => u.GetProfileDtoAsync(id)).ReturnsAsync(new UserProfileDto(id, user.Name, user.Email,
                user.Nif, null, user.Address, user.PostalCode, null, null, false, null, "email", null, null, null,
                true, false, true, null, true, null, true, null, 0));
        }

        var property = new Property
        {
            Id = Guid.NewGuid(), LandlordId = owner, Title = "Apartamento de teste", IsPublic = true, IsUnderMaintenance = false,
            Street = "Rua do Exemplo", DoorNumber = "1", PostalCode = "1000-001", Municipality = "Lisboa",
            EnergyClass = "B", EnergyCertificateNumber = "SCE-123456", EnergyCertificateExpiryDate = DateTime.UtcNow.AddYears(2),
            UsageLicensePre1951Exempt = true, HasOfficialContract = official, LeaseRegime = LeaseRegime.PermanentHousing,
            Price = 900, Deposit = 900, AdvanceRentMonths = 1
        };
        var evidence = DeclarationEvidence.Capture(property, null);
        property.RentDeclarationId = evidence.Id;
        catalog.AddRange(property, evidence);
        await catalog.SaveChangesAsync();
        using var services = new ServiceCollection().BuildServiceProvider();
        var applications = new ApplicationService(catalog, notifications, Mock.Of<ILeasingAccessService>(),
            users.Object, Mock.Of<IUserRepository>(), services);
        var submitted = await applications.SubmitApplicationAsync(property.Id, tenant, new SubmitApplicationDto
        {
            DurationMonths = 12, TenantNif = "234567899", Message = "Candidatura de teste"
        });
        var app = await catalog.Applications.SingleAsync(a => a.Id == submitted.Id);
        // Precondition: accepted co-tenant and approved guest or registered guarantor.
        app.CoTenantUserId = co;
        app.CoTenantJoinedAt = DateTime.UtcNow;
        app.IsGuarantorRequired = true;
        app.GuarantorRequirementStatus = GuarantorRequirementStatus.Approved;
        app.GuarantorId = guest ? guarantor : Guid.NewGuid();
        catalog.Add(new Guarantor
        {
            Id = app.GuarantorId.Value, ApplicationId = app.Id, InvitedByUserId = tenant, UserId = guest ? null : guarantor,
            GuestEmail = "guest@example.test", GuestName = "Fiador convidado", GuestAddress = "Rua de Teste",
            GuestAccessToken = Guid.NewGuid().ToString(), InviteStatus = GuarantorInviteStatus.Accepted
        });
        await catalog.SaveChangesAsync();
        var chat = new ApplicationStatusValidator(catalog);
        var alternate = await applications.SubmitApplicationAsync(property.Id, Guid.NewGuid(), new SubmitApplicationDto
        {
            DurationMonths = 12, TenantNif = "234567899", Message = "Outra candidatura"
        });
        Assert.True(property.IsPublic);
        Assert.False(await chat.IsApplicationChatLockedAsync(app.Id));
        Assert.False(await chat.IsApplicationChatLockedAsync(alternate.Id));
        await applications.UpdateVisitStatusAsync(app.Id, owner, new UpdateApplicationVisitDto { Action = "Accepted" });
        Assert.False(property.IsPublic);
        Assert.Equal(ApplicationStatus.Rejected, (await catalog.Applications.FindAsync(alternate.Id))!.Status);
        Assert.True(await chat.IsApplicationChatLockedAsync(alternate.Id));
        Assert.False(await chat.IsApplicationChatLockedAsync(app.Id));
        var temporaryStore = new TemporaryDocumentTests.FakeStore();
        config["Storage:KeyId"] = "room";
        config["Storage:Keys:room"] = Convert.ToBase64String(new byte[32]);
        var roomArchive = new DocumentArchive(leaseOptions.Options, temporaryStore, new DocumentKeys(config));
        using var admin = new AdminDbContext(new DbContextOptionsBuilder<AdminDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        admin.PlatformSettings.Add(new PlatformSetting { Key = TrustPolicy.Key,
            Value = JsonSerializer.Serialize(new TrustPolicy { ApplicationDocuments = true }) });
        await admin.SaveChangesAsync();
        var room = new ApplicationDocuments(catalog, db, admin, new TemporaryFiles(db, roomArchive, temporaryStore),
            notifications, NullLogger<ApplicationDocuments>.Instance);
        var deliveryGate = new ApplicationDeliveryGate(admin, db, room);
        var bridge = new CatalogAccessService(catalog);
        var documents = new ContractGenerationService(config, storage);
        var content = new Mock<ICommunicationContentService>();
        content.Setup(s => s.RenderEmailTemplateAsync(It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string?>>(),
            It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RenderedEmailTemplateContent(
                "test", "test", "1", "test", "test", null, false, new Dictionary<string, string>()));
        var leases = new LeaseService(db, bridge, notifications, documents,
            users.Object, content.Object, email, jobs, delivery: deliveryGate);
        var start = DateTime.UtcNow.Date.AddDays(15);
        var proposal = await leases.InitiateLeaseProcedureAsync(app.Id, tenant, new InitiateLeaseProcedureDto { ProposedStartDate = start });
        var lease = await db.Leases.Include(l => l.Signatures).SingleAsync(l => l.Id == proposal.Id);
        Assert.Equal(people, lease.Signatures.OrderBy(s => s.SequenceOrder).Select(s => s.UserId));
        await leases.ConfirmLeaseStartDateAsync(lease.Id, owner, new ConfirmLeaseStartDateDto { StartDate = start });
        Assert.Equal(LeaseStatus.AwaitingServiceActivation, lease.Status);
        Assert.Null(lease.AgreementText);
        var accounts = new Mock<IStripeAccountService>();
        accounts.Setup(x => x.GetAccountForPropertyAsync(property.Id)).ReturnsAsync(
            new StripeAccountDto(Guid.NewGuid(), owner, property.Id, "acct_test", true, true, true, true, DateTime.UtcNow));
        var payments = new TestableStripePaymentService(db, new CatalogLeaseAccessService(db),
            new CatalogLeaseActivationService(db, bridge, notifications), accounts.Object, notifications, config,
            NullLogger<StripePaymentService>.Instance, jobs, emailService: email, userService: users.Object,
            catalogAccess: bridge, leaseService: leases, delivery: deliveryGate);
        var intent = new Stripe.PaymentIntent { Id = "pi_" + lease.Id, Currency = "eur" };
        payments.SetCreateFunc((options, _) =>
        {
            intent.Metadata = options.Metadata;
            intent.AmountReceived = options.Amount!.Value;
            return Task.FromResult(intent);
        });
        payments.SetGetResult(intent);
        // Preserve the plain activation cases and exercise both full credit and a Stripe top-up.
        var priorCents = guest ? 0 : official ? 3000 : 6000;
        if (priorCents > 0)
        {
            var previous = new Lease { Id = Guid.NewGuid(), ApplicationId = Guid.NewGuid(), LandlordId = owner,
                PropertyId = property.Id, TenantId = Guid.NewGuid(), Status = LeaseStatus.Cancelled,
                ServicePaidAt = DateTime.UtcNow.AddDays(-29), ServiceIntentId = "pi_" + Guid.NewGuid(),
                ActivationMode = "Credit", CreditDays = 30, AdvanceAtStart = true, DurationMonths = official ? 6 : 12 };
            db.Leases.Add(previous);
            await new ActivationLedger(db).ReleaseAsync(previous, DateTime.UtcNow.AddDays(-29));
            await db.SaveChangesAsync();
        }
        var offer = await payments.GetServicePricingAsync(lease.Id, owner);
        Assert.Equal(priorCents / 100m, offer.CreditApplied);
        Assert.Equal(60m - priorCents / 100m, offer.AmountDue);
        Task Begin() => payments.BeginActivationAsync(lease.Id, owner, offer.Version, offer.OfferHash!,
            official ? 1800 : null, official ? DateOnly.FromDateTime(start.AddMonths(6)) : null);
        await Assert.ThrowsAsync<RoomConflictException>(Begin);
        var certificate = await room.PublishAsync(app.Id, owner, Purpose.Energy, ApplicationPdfTests.Pdf(),
            null, Mock.Of<IApplicationPdfScanner>(), default);
        foreach (var recipient in new[] { tenant, co })
        {
            await room.OpenAsync(app.Id, certificate, recipient, false, default);
            await Assert.ThrowsAsync<RoomConflictException>(Begin);
            Assert.Null(lease.ServiceIntentId);
            Assert.Null(lease.ServiceAcceptedAt);
            await room.ConfirmAsync(app.Id, certificate, recipient, ApplicationDocuments.StatementVersion, default);
        }
        await Begin();
        if (priorCents == 6000) Assert.Null(lease.ServiceIntentId);
        else
        {
            Assert.Equal(intent.Id, lease.ServiceIntentId);
            Assert.Equal(6000 - priorCents, intent.AmountReceived);
            Assert.Equal(LeaseStatus.AwaitingServiceActivation, lease.Status);
            intent.Status = "succeeded";
            await payments.HandlePaymentSucceededAsync(intent.Id);
        }
        Assert.Equal(priorCents, lease.ActivationCreditCents);
        Assert.Equal(priorCents, await db.ActivationCredits.Where(c => c.LeaseId == lease.Id &&
            c.State == CreditState.Applied).SumAsync(c => c.Cents));
        Assert.NotNull(lease.ServicePaidAt);
        Assert.NotNull((await payments.GetServicePricingAsync(lease.Id, owner)).Acceptance?.SentAt);
        await Assert.ThrowsAsync<InvalidOperationException>(() => payments.CreateInitialPaymentAsync(lease.Id, tenant, null));

        var sandbox = Environment.GetEnvironmentVariable("WEKAZA_SIGNING_TEST_URL");
        var real = Environment.GetEnvironmentVariable("WEKAZA_LOCAL_DOCUMENSO");
        if (official && guest && !string.IsNullOrWhiteSpace(real))
        {
            // Standalone Docker instance only. Never send test contracts to a deployed service.
            var settings = File.ReadAllLines(Path.Combine(real, "settings.env"))
                .Select(line => line.Split('=', 2)).Where(parts => parts.Length == 2)
                .ToDictionary(parts => parts[0], parts => parts[1]);
            config["ElectronicSignature:Documenso:SealSha256"] = settings["SEAL_SHA256"];
            var timestampPin = settings.GetValueOrDefault("WK_TSA_PIN") ?? Environment.GetEnvironmentVariable("WK_TSA_PIN");
            config["ElectronicSignature:Documenso:TimestampSignerSha256"] = timestampPin;
            config["ElectronicSignature:Documenso:WebhookSecret"] = settings["WEBHOOK_SECRET"];
            using var provider = new DocumensoSigningProvider("http://localhost:4311",
                File.ReadAllText(Path.Combine(real, "apikey.txt")).Trim(), NullLogger<DocumensoSigningProvider>.Instance,
                returnOrigin: "http://localhost:5173");
            var job = new ContractGenerationJob(db, bridge, documents, users.Object, notifications, provider);
            await job.GenerateContractAsync(lease.Id);
            var signing = new SigningProviderService(provider, db, bridge, documents,
                new SignedPdfVerificationService(NullLogger<SignedPdfVerificationService>.Instance, config), users.Object,
                config, NullLogger<SigningProviderService>.Instance, delivery: deliveryGate);
            var receiver = WebApplication.CreateSlimBuilder();
            receiver.Logging.ClearProviders();
            receiver.WebHost.UseUrls("http://127.0.0.1:15482");
            receiver.Services.AddSingleton<ISigningProviderService>(signing);
            await using var callback = receiver.Build();
            using var gate = new SemaphoreSlim(1);
            callback.Use(async (ctx, next) =>
            {
                await gate.WaitAsync();
                try { await next(); }
                finally { gate.Release(); }
            });
            callback.MapSigningWebhooks();
            await callback.StartAsync();
            var link = Path.Combine(real, "session.txt");
            try
            {
                foreach (var id in people)
                {
                    await gate.WaitAsync();
                    try
                    {
                        var session = await signing.InitiateEmbeddedSigningAsync(lease.Id, id, Accept(lease));
                        Assert.Equal("http://localhost:5173/assinatura/regresso", session.ReturnUrl);
                        Assert.StartsWith("http://localhost:4311/sign/", session.SigningUrl, StringComparison.Ordinal);
                        await File.WriteAllTextAsync(link, session.SigningUrl);
                    }
                    finally { gate.Release(); }
                    var party = lease.Signatures.Single(s => s.UserId == id);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                    while (true)
                    {
                        await Task.Delay(1000, timeout.Token);
                        await gate.WaitAsync();
                        try
                        {
                            Assert.Null(party.VerificationError);
                            if (party.Signed) break;
                        }
                        finally { gate.Release(); }
                    }
                    if (id != guarantor) Assert.NotEqual(LeaseStatus.AwaitingPayment, lease.Status);
                }
            }
            finally
            {
                File.Delete(link);
                await callback.StopAsync();
            }
            if (!string.IsNullOrWhiteSpace(timestampPin))
                Assert.Contains(lease.History, h => h.EventData?.Contains(timestampPin.Trim().ToUpperInvariant()) == true);
            Assert.Single(lease.History, h => h.Action == "AwaitingPayment");
            Assert.Equal(4, lease.History.Count(h => h.Action == "ProviderSignatureRecorded"));
            Assert.Equal(4, lease.History.Count(h => h.Action == "SigningSessionOpened"));
            Assert.NotNull(lease.ProviderSealCheckedAt);
            var archive = await File.ReadAllTextAsync(lease.ContractFilePath + ".audit.enc");
            Assert.DoesNotContain("DOCUMENT_COMPLETED", archive);
            var audit = TrustRent.Shared.Security.EncryptionHelperV2.Decrypt(archive);
            Assert.Contains("DOCUMENT_COMPLETED", audit);
            Assert.Contains(lease.History, h => h.EventData?.Contains("AuditSha256") == true);
            Assert.All(lease.Signatures, s => Assert.False(s.SignatureVerified));
            var final = await provider.DownloadSignedDocumentAsync(lease.ExternalSigningRequestId!);
            var original = await File.ReadAllBytesAsync(lease.OriginalContractPath!);
            var snapshot = await provider.InspectAsync(lease.ExternalSigningRequestId!);
            var emails = snapshot.Recipients.Select(r => r.Email).ToArray();
            ContractEvidence.RequireSameContract(original, final, lease.ExternalSigningRequestId!, emails, requireCertificate: true);
            Assert.Throws<InvalidOperationException>(() =>
                ContractEvidence.RequireSameContract(original, final, "wrong-envelope", emails));
            emails[0] = "unrelated@example.test";
            Assert.Throws<InvalidOperationException>(() =>
                ContractEvidence.RequireSameContract(original, final, lease.ExternalSigningRequestId!, emails));
            foreach (var id in people) Assert.Equal(final, await leases.GenerateContractAsync(lease.Id, id));
            await CheckDeliveryAsync(db, config, lease, tenant, guarantor, guest, final);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => leases.GenerateContractAsync(lease.Id, Guid.NewGuid()));
            await File.WriteAllBytesAsync(lease.ContractFilePath!, original);
            await Assert.ThrowsAsync<InvalidOperationException>(() => leases.GenerateContractAsync(lease.Id, tenant));
        }
        else if (official && !string.IsNullOrEmpty(sandbox))
        {
            var uri = new Uri(sandbox);
            if (uri.Scheme != "http" || uri.Host != "127.0.0.1")
                throw new InvalidOperationException("Run the simulator on local IPv4 loopback only.");
            using var qa = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = uri };
            var status = await qa.GetFromJsonAsync<JsonElement>("/qa/status");
            Assert.Equal("mock-documenso", status.GetProperty("service").GetString());
            config["ElectronicSignature:Documenso:SealSha256"] = status.GetProperty("sealSha256").GetString();
            config["ElectronicSignature:Documenso:WebhookSecret"] = "fixture";
            using var provider = new DocumensoSigningProvider(sandbox, "fixture", NullLogger<DocumensoSigningProvider>.Instance);
            var job = new ContractGenerationJob(db, bridge, documents, users.Object, notifications, provider);
            await job.GenerateContractAsync(lease.Id);
            var signing = new SigningProviderService(provider, db, bridge, documents,
                new SignedPdfVerificationService(NullLogger<SignedPdfVerificationService>.Instance), users.Object,
                config, NullLogger<SigningProviderService>.Instance, delivery: deliveryGate);
            var callbackPort = int.Parse(Environment.GetEnvironmentVariable("WEKAZA_SIGNING_TEST_CALLBACK_PORT") ?? "15481");
            if (callbackPort is < 1024 or > 65535) throw new InvalidOperationException("Invalid local signing receiver port.");
            var receiver = WebApplication.CreateSlimBuilder();
            receiver.Logging.ClearProviders();
            receiver.WebHost.UseUrls($"http://127.0.0.1:{callbackPort}");
            receiver.Services.AddSingleton<ISigningProviderService>(signing);
            await using var callback = receiver.Build();
            callback.MapSigningWebhooks();
            await callback.StartAsync();
            using var invalid = await qa.PostAsJsonAsync($"http://127.0.0.1:{callbackPort}/api/leases/signature-webhook/documenso", new { });
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, invalid.StatusCode);
            string? request = null;
            foreach (var id in people)
            {
                var session = await signing.InitiateEmbeddedSigningAsync(lease.Id, id, Accept(lease));
                request ??= lease.ExternalSigningRequestId;
                Assert.Equal(request, lease.ExternalSigningRequestId);
                using var page = await qa.GetAsync(session.SigningUrl);
                page.EnsureSuccessStatusCode();
                using var step = await qa.PostAsJsonAsync("/qa/sign-next", new { envelopeId = request, interrupt = id == tenant });
                step.EnsureSuccessStatusCode();
                if (id == tenant)
                {
                    Assert.False(lease.TenantSigned);
                    await signing.RefreshAsync(lease.Id, id);
                }
                Assert.True(lease.Signatures.Single(s => s.UserId == id).Signed);
                using var replay = await qa.PostAsJsonAsync("/qa/replay", new { envelopeId = request });
                replay.EnsureSuccessStatusCode();
                Assert.True(lease.Signatures.Single(s => s.UserId == id).Signed);
                if (id != guarantor) Assert.NotEqual(LeaseStatus.AwaitingPayment, lease.Status);
            }
            await callback.StopAsync();
            Assert.Single(lease.History, h => h.Action == "AwaitingPayment");
            Assert.Equal(4, lease.History.Count(h => h.Action == "ProviderSignatureRecorded"));
            Assert.Equal(4, lease.History.Count(h => h.Action == "SigningSessionOpened"));
            Assert.NotNull(lease.ProviderSealCheckedAt);
            var archive = await File.ReadAllTextAsync(lease.ContractFilePath + ".audit.enc");
            Assert.DoesNotContain("DOCUMENT_COMPLETED", archive);
            var audit = TrustRent.Shared.Security.EncryptionHelperV2.Decrypt(archive);
            Assert.Contains("DOCUMENT_COMPLETED", audit);
            Assert.Contains(lease.History, h => h.EventData?.Contains("AuditSha256") == true);
            Assert.All(lease.Signatures, s => Assert.False(s.SignatureVerified));
            var final = await provider.DownloadSignedDocumentAsync(request!);
            foreach (var id in people) Assert.Equal(final, await leases.GenerateContractAsync(lease.Id, id));
            await CheckDeliveryAsync(db, config, lease, tenant, guarantor, guest, final);
        }
        else if (official)
        {
            Assert.Equal(LeaseStatus.GeneratingContract, lease.Status);
            var provider = new Mock<ISigningProvider>();
            provider.SetupGet(p => p.Name).Returns("Test");
            var job = new ContractGenerationJob(db, bridge, documents, users.Object, notifications, provider.Object);
            await job.GenerateContractAsync(lease.Id);
            await job.GenerateContractAsync(lease.Id);
            var original = await documents.GetContractBytesAsync(lease.Id, lease.ContractFilePath!);
            var locations = SignaturePlacement.Find(original, 4);
            Assert.True(locations[0].Y < locations[2].Y && locations[2].X < locations[3].X);
            Assert.Equal("Test", lease.SignatureProvider);
            Assert.Equal(ApplicationStatus.ContractPendingSignature, app.Status);
            config["ElectronicSignature:Test:WebhookSecret"] = "fixture";
            var recipients = new Dictionary<string, string>();
            provider.Setup(p => p.InitiateSigningAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<List<SignerInfo>>()))
                .ReturnsAsync((byte[] bytes, string _, List<SignerInfo> signers) =>
                {
                    Assert.Equal(original, bytes);
                    Assert.Equal(people, signers.Select(s => s.UserId));
                    if (guest) Assert.Equal("guest@example.test", signers.Last().Email);
                    foreach (var s in signers) recipients.Add(s.Email, s.UserId.ToString());
                    return new InitiateSigningResult(lease.Id.ToString(), DateTime.UtcNow.AddDays(1),
                        signers.ToDictionary(s => s.Email, s => s.UserId.ToString()));
                });
            var signed = new Dictionary<Guid, DateTime>();
            provider.Setup(p => p.GetEmbeddedUrlAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync((string _, string email) => new EmbeddedUrlResult("https://sign.example.test/",
                    DateTime.UtcNow.AddMinutes(10), recipients[email]));
            provider.Setup(p => p.InspectAsync(lease.Id.ToString())).ReturnsAsync(() => new SigningSnapshot(
                lease.Id.ToString(), signed.Count == people.Length ? ProviderSigningStatus.Completed : ProviderSigningStatus.Pending,
                recipients.Select((e, index) => new RecipientEvidence(e.Value, e.Key, index + 1,
                    signed.TryGetValue(Guid.Parse(e.Value), out var at) ? at : null)).ToList(), lease.ContractFileHash));
            var (export, fingerprint) = SigningEvidenceTests.Seal(original);
            config["ElectronicSignature:Test:SealSha256"] = fingerprint;
            provider.Setup(p => p.DownloadSignedDocumentAsync(lease.Id.ToString())).ReturnsAsync(export);
            var signing = new SigningProviderService(provider.Object, db, bridge, documents,
                new SignedPdfVerificationService(NullLogger<SignedPdfVerificationService>.Instance), users.Object,
                config, NullLogger<SigningProviderService>.Instance, storage, deliveryGate);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => signing.InitiateEmbeddedSigningAsync(lease.Id, tenant, Accept(lease)));
            foreach (var id in people)
            {
                await signing.InitiateEmbeddedSigningAsync(lease.Id, id, Accept(lease));
                if (id == owner)
                {
                    await signing.InitiateEmbeddedSigningAsync(lease.Id, id, Accept(lease));
                    provider.Verify(p => p.InitiateSigningAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<List<SignerInfo>>()), Times.Once);
                }
                signed.Add(id, DateTime.UtcNow);
                if (id == guarantor)
                {
                    provider.Setup(p => p.DownloadSignedDocumentAsync(lease.Id.ToString())).ReturnsAsync(original);
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        signing.HandleSignerCompletedAsync(lease.Id.ToString(), "", id.ToString()));
                    Assert.NotEqual(LeaseStatus.AwaitingPayment, lease.Status);
                    var changed = SigningEvidenceTests.Seal(SigningEvidenceTests.Contract("Other rental"));
                    config["ElectronicSignature:Test:SealSha256"] = changed.Fingerprint;
                    provider.Setup(p => p.DownloadSignedDocumentAsync(lease.Id.ToString())).ReturnsAsync(changed.Bytes);
                    await Assert.ThrowsAsync<InvalidOperationException>(() => signing.RefreshAsync(lease.Id, id));
                    Assert.Equal("Review", (await leases.GetSignatureStatusAsync(lease.Id, id))!.SigningIssue);
                    config["ElectronicSignature:Test:SealSha256"] = fingerprint;
                    provider.Setup(p => p.DownloadSignedDocumentAsync(lease.Id.ToString())).ReturnsAsync(export);
                }
                await signing.HandleSignerCompletedAsync(lease.Id.ToString(), "", id.ToString());
                await signing.HandleSignerCompletedAsync(lease.Id.ToString(), "", id.ToString());
                if (id != guarantor) Assert.NotEqual(LeaseStatus.AwaitingPayment, lease.Status);
            }
            Assert.All(lease.Signatures, s => { Assert.True(s.Signed); Assert.False(s.SignatureVerified); });
            Assert.Equal(fingerprint, lease.ProviderSealSha256);
            if (storage != null)
            {
                Assert.StartsWith("wk1/", lease.ContractFilePath);
                Assert.StartsWith("wk1/", lease.OriginalContractPath);
                Assert.False(Directory.EnumerateFiles(path, "*.pdf", SearchOption.AllDirectories).Any());
            }
            foreach (var party in people) Assert.Equal(export, await leases.GenerateContractAsync(lease.Id, party));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => signing.RefreshAsync(lease.Id, Guid.NewGuid()));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => leases.GenerateContractAsync(lease.Id, Guid.NewGuid()));
        }

        else
        {
            Assert.Null(lease.ContractFilePath);
            Assert.Null(lease.GuaranteeLimit);
            Assert.Contains("não constitui uma fiança", lease.AgreementText);
            Assert.Contains("Coarrendatário", lease.AgreementText);
            Assert.Contains("Total inicial", lease.AgreementText);
            Assert.Contains("Segundo mês", lease.AgreementText);
            var hash = TrustRent.Shared.Contracts.DTOs.RentalDeclaration.Hash(lease.AgreementText!);
            var consent = new AcceptLeaseTermsDto { AcceptTerms = true, AcceptedDocumentHash = hash };
            await Assert.ThrowsAsync<InvalidOperationException>(() => leases.AcceptLeaseTermsAsync(lease.Id, guarantor, consent));
            foreach (var id in people)
            {
                await leases.AcceptLeaseTermsAsync(lease.Id, id, consent);
                if (id != guarantor) Assert.Equal(LeaseStatus.AwaitingSignatures, lease.Status);
            }
            var record = await new LeasingAccessService(db).GetLeaseByApplicationIdAsync(app.Id);
            Assert.Equal(4, record!.ManagementConfirmations.Count);
            Assert.All(record.ManagementConfirmations, c => Assert.Equal(hash, c.AcceptedDocumentHash));
            Assert.Equal(4, lease.TermAcceptances.Count);
            Assert.All(lease.TermAcceptances, a => Assert.Equal(hash, a.AcceptedDocumentHash));
            Assert.False(lease.LandlordSigned);
            Assert.False(lease.TenantSigned);
            Assert.All(lease.Signatures, s => { Assert.False(s.Signed); Assert.Null(s.SignedAt); Assert.False(s.SignatureVerified); });
        }

        Assert.Equal(LeaseStatus.AwaitingPayment, lease.Status);
        Assert.Equal(ApplicationStatus.AwaitingPayment, app.Status);
        var initial = "pi_rent_" + lease.Id;
        var rentIntent = new Stripe.PaymentIntent { Id = initial, ClientSecret = "test", Currency = "eur" };
        payments.SetCreateFunc((options, _) =>
        {
            rentIntent.Metadata = options.Metadata;
            rentIntent.Amount = options.Amount!.Value;
            rentIntent.ApplicationFeeAmount = options.ApplicationFeeAmount;
            rentIntent.TransferData = new Stripe.PaymentIntentTransferData { DestinationId = options.TransferData.Destination };
            return Task.FromResult(rentIntent);
        });
        var checkout = await payments.CreateInitialPaymentAsync(lease.Id, tenant, null);
        Assert.Equal(2700, checkout.Amount);
        Assert.Equal(LeaseStatus.AwaitingPayment, lease.Status);
        if (guest)
        {
            // Simulate interruption just after the payment was persisted.
            var paid = await db.Payments.SingleAsync(p => p.StripePaymentIntentId == initial);
            paid.Status = PaymentStatus.Succeeded;
            paid.PaidAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        var received = DateTime.UtcNow;
        received = received.AddTicks(-(received.Ticks % 10)); // PostgreSQL timestamp precision
        var timing = new StripeSuccessTiming(received.AddMinutes(-4), received);
        rentIntent.Status = "succeeded";
        rentIntent.AmountReceived = rentIntent.Amount;
        rentIntent.LatestChargeId = "ch_" + lease.Id;
        payments.SetGetResult(rentIntent);
        payments.ChargeResult = new Stripe.Charge
        {
            Id = rentIntent.LatestChargeId, PaymentIntentId = initial, Paid = true, Currency = "eur",
            Created = received.AddMinutes(-5), Amount = rentIntent.Amount, AmountCaptured = rentIntent.Amount,
            TransferData = new Stripe.ChargeTransferData { DestinationId = "acct_test" },
            Transfer = new Stripe.Transfer { Id = "tr_" + lease.Id, Amount = rentIntent.Amount },
            ApplicationFeeAmount = rentIntent.ApplicationFeeAmount,
            ApplicationFee = new Stripe.ApplicationFee { Id = "fee_" + lease.Id, Amount = rentIntent.ApplicationFeeAmount!.Value }
        };
        await payments.ReconcileIntentAsync(initial, timing);
        if (!guest)
        {
            // Simulate interruption before the catalog acknowledged activation.
            app.Status = ApplicationStatus.AwaitingPayment;
            await catalog.SaveChangesAsync();
        }
        await payments.ReconcileIntentAsync(initial);
        var rentEvidence = await db.Payments.AsNoTracking().SingleAsync(p => p.StripePaymentIntentId == initial);
        Assert.Equal(2700m, rentEvidence.AmountReceived);
        Assert.Equal(rentEvidence.RentAmount + rentEvidence.AdvanceRentAmount + rentEvidence.DepositAmount, rentEvidence.AmountReceived);
        Assert.Equal(DateOnly.FromDateTime(start), rentEvidence.RentDueOn);
        Assert.Equal(new DateOnly(start.Year, start.Month, 1), rentEvidence.BillingMonth);
        Assert.Equal(payments.ChargeResult.Created, rentEvidence.InitiatedAt);
        Assert.Equal(timing.ConfirmedAt, rentEvidence.ProviderConfirmedAt);
        Assert.Equal(timing.ReceivedAt, rentEvidence.WebhookReceivedAt);
        Assert.NotNull(rentEvidence.PaidAt);
        Assert.False(rentEvidence.RequiresReconciliation);
        Assert.Equal(LeaseStatus.Active, lease.Status);
        Assert.Equal(official, lease.ContractSignedAt.HasValue);
        var sessions = await db.LeaseHistories.AsNoTracking()
            .Where(h => h.LeaseId == lease.Id && h.Action == "SigningSessionOpened").ToListAsync();
        if (official)
            Assert.All(lease.Signatures, signer =>
                Assert.Contains(sessions, session => SigningProviderService.HasCurrentConsent(session, lease, signer)));
        else
            Assert.Empty(sessions);
        Assert.Equal(ApplicationStatus.LeaseActive, app.Status);
        Assert.False(property.IsPublic);
        Assert.Equal(tenant, property.TenantId);
        Assert.Single(lease.History, h => h.Action == "LeaseActivatedAfterPayment");

        var clock = new Mock<TimeProvider>();
        var reviews = new ReviewService(db, users.Object, notifications, NullLogger<ReviewService>.Instance, Mock.Of<ITrustScoreService>(), clock: clock.Object);
        var due = new DateTimeOffset(lease.StartDate.AddMonths(3));
        clock.Setup(x => x.GetUtcNow()).Returns(due.AddDays(-1));
        await reviews.CreateLeaseReviewPairAsync(lease.Id);
        Assert.False(await db.Reviews.AnyAsync(r => r.LeaseId == lease.Id));
        clock.Setup(x => x.GetUtcNow()).Returns(due);
        await reviews.CreateLeaseReviewPairAsync(lease.Id);
        var pair = await db.Reviews.Where(r => r.LeaseId == lease.Id).ToListAsync();
        Assert.Equal(2, pair.Count);
        Assert.Single(pair.Select(r => r.PairId).Distinct());
        Assert.Contains(pair, r => r.ReviewerId == owner && r.ReviewedUserId == tenant);
        Assert.Contains(pair, r => r.ReviewerId == tenant && r.ReviewedUserId == owner);
        foreach (var reviewer in new[] { owner, tenant })
            await reviews.SubmitReviewAsync(reviewer, new CreateReviewRequest { PairId = pair[0].PairId, Rating = 5 });
        Assert.All(pair, r => Assert.Equal(ReviewStatus.Published, r.Status));
        var reportedReview = pair.Single(r => r.ReviewedUserId == tenant);
        var report = new ReviewCommand("Report", "Verificar o comentário", false, 0);
        var scores = Mock.Of<ITrustScoreService>();
        Assert.Null(await ReviewCases.ApplyAsync(db, scores, reportedReview.Id, tenant, report));
        Assert.NotNull(await ReviewCases.ApplyAsync(db, scores, reportedReview.Id, tenant, report));
        Assert.Equal("Pending", (await ReviewCases.MineAsync(db, tenant)).Single(r => r.Id == reportedReview.Id).ReportState);
        Assert.Equal(ReviewStatus.Published, reportedReview.Status);
        await reviews.CreateLeaseReviewPairAsync(lease.Id);
        Assert.Equal(2, await db.Reviews.CountAsync(r => r.LeaseId == lease.Id));

        // Check revision ordering against the filtered PostgreSQL index without changing the activation fixture.
        if (db.Database.IsNpgsql())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            lease.Status = LeaseStatus.Expired;
            await db.SaveChangesAsync();
            await DepositPolicy.ChangeAsync(db, lease, owner, "ProposeDeposit", null, "Primeira vistoria",
                [new DepositItem("Dano", 80m, "Recibo A")]);
            await db.SaveChangesAsync();
            var firstProposal = await DepositPolicy.CurrentAsync(db, lease.Id);
            await DepositPolicy.ChangeAsync(db, lease, owner, "ProposeDeposit", firstProposal!.Id, "Revisão",
                [new DepositItem("Dano", 60m, "Recibo B")]);
            await db.SaveChangesAsync();
            Assert.Equal(60m, (await DepositPolicy.CurrentAsync(db, lease.Id))!.Deductions);
            await tx.RollbackAsync();
        }
    }

    private static async Task CheckDeliveryAsync(LeasingDbContext db, IConfiguration config, Lease lease, Guid tenant,
        Guid guarantor, bool guest, byte[] final)
    {
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(final));
        Assert.Equal(lease.ContractSignedAt, await SigningReceipt.MatchAsync(db, digest));
        Assert.Null(await SigningReceipt.MatchAsync(db, new string('0', 64)));
        var queue = await db.SigningDeliveries.Where(d => d.LeaseId == lease.Id).ToListAsync();
        Assert.Equal(7, queue.Count);
        Assert.Equal(4, queue.Count(d => d.Final));
        var sender = new Mock<IEmailService>();
        var attempts = 0;
        sender.Setup(s => s.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<EmailSendOptions>()))
            .Returns(() => ++attempts == 1 ? Task.FromException(new IOException("test")) : Task.CompletedTask);
        var delivery = new SigningDeliveryJob(db, sender.Object, config, NullLogger<SigningDeliveryJob>.Instance);
        await delivery.RetryAsync();
        var failed = await db.SigningDeliveries.SingleAsync(d => d.LeaseId == lease.Id && d.SentAt == null);
        failed.RetryAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        await delivery.RetryAsync();
        await delivery.RetryAsync();
        Assert.True(await db.SigningDeliveries.Where(d => d.LeaseId == lease.Id)
            .AllAsync(d => d.SentAt != null && d.EncryptedEmail == ""));
        sender.Verify(s => s.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<EmailSendOptions>()), Times.Exactly(8));
        if (guest)
            sender.Verify(s => s.SendEmailAsync("guest@example.test", It.IsAny<string>(),
                It.Is<string>(body => body.Contains("convite pessoal") && body.Contains("/verificar") && !body.Contains("/sign/")),
                It.IsAny<EmailSendOptions>()), Times.AtLeastOnce);
        var receipt = await SigningReceipt.CreateAsync(db, lease.Id, tenant);
        Assert.True(receipt.AsSpan().StartsWith("%PDF"u8));
        if (Environment.GetEnvironmentVariable("WK_RENDER_TEST") is string render)
            File.WriteAllBytes(Path.Combine(render, $"receipt-{guest}.pdf"), receipt);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => SigningReceipt.CreateAsync(db, lease.Id, Guid.NewGuid()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => SigningReceipt.CreateAsync(db, lease.Id, tenant, lease.ApplicationId));
        if (guest) Assert.NotEmpty(await SigningReceipt.CreateAsync(db, lease.Id, guarantor, lease.ApplicationId));
    }
}
