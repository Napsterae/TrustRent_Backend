using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Shared.Communications;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Catalog;

public class GuarantorServiceTests
{
    private readonly Mock<IUserRepository> _userRepoMock = new();
    private readonly Mock<IUserService> _userServiceMock = new();
    private readonly Mock<INotificationService> _notificationMock = new();
    private readonly Mock<ICommunicationContentService> _communicationContentMock = new();
    private readonly Mock<IEmailService> _emailMock = new();

    // Captured by the RenderEmailTemplateAsync mock so tests can assert the exact
    // variables the send site (InviteGuarantorAsync) resolves into the template.
    private IReadOnlyDictionary<string, string?>? _lastEmailVariables;

    private (GuarantorService Service, CatalogDbContext Db, Application App, Property Prop) Setup(bool acceptsGuarantor = true, bool officialContract = true)
    {
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var db = new CatalogDbContext(options);

        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var prop = new Property
        {
            Id = Guid.NewGuid(), LandlordId = landlordId, Title = "Test", Description = "d",
            Price = 800m, PropertyType = "Apartment", Typology = "T2", Area = 80m, Rooms = 2, Bathrooms = 1,
            Floor = "1", District = "Lx", Municipality = "Lx", Parish = "P", DoorNumber = "1", Street = "R",
            PostalCode = "1000-001", IsPublic = true,
            HasOfficialContract = officialContract, AcceptsGuarantor = acceptsGuarantor
        };
        db.Properties.Add(prop);
        var app = new Application
        {
            Id = Guid.NewGuid(), PropertyId = prop.Id, TenantId = tenantId,
            Message = "m", DurationMonths = 12, Status = ApplicationStatus.Pending, CreatedAt = DateTime.UtcNow
        };
        db.Applications.Add(app);
        db.SaveChanges();

        _userRepoMock.Setup(r => r.GetByIdAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, Email = "tenant@t.pt", Name = "Tenant" });
        _userRepoMock.Setup(r => r.GetByIdAsync(landlordId))
            .ReturnsAsync(new User { Id = landlordId, Email = "landlord@t.pt", Name = "Landlord" });
        // Guest guarantors are unregistered by default; invite tests override per-email as needed.
        _userRepoMock.Setup(r => r.GetByEmailAsync(It.IsAny<string>()))
            .ReturnsAsync((User?)null);

        // Email rendering is exercised by the invite/reject/approve paths.
        _communicationContentMock
            .Setup(service => service.RenderEmailTemplateAsync(
                It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, IReadOnlyDictionary<string, string?> variables, string _, CancellationToken _) =>
            {
                _lastEmailVariables = variables;
                return new RenderedEmailTemplateContent(key, key, "v1", "subject", "body", "body", false, new Dictionary<string, string>());
            });

        // BuildSummaryAsync always resolves tenant/co-tenant/landlord names through
        // the user service. Default: any id resolves to a named profile; tests that
        // assert specific names override per-user.
        _userServiceMock.Setup(s => s.GetPublicProfileAsync(It.IsAny<Guid>(), It.IsAny<Guid>()))
            .ReturnsAsync((Guid userId, Guid _) => new PublicUserProfileDto(userId, $"User {userId:N}", null, null, 0, false, false, null, null));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:BaseUrl"] = "http://localhost:5173" })
            .Build();
        var svc = new GuarantorService(db, _userRepoMock.Object, _userServiceMock.Object, _notificationMock.Object, _communicationContentMock.Object, _emailMock.Object, config);
        return (svc, db, app, prop);
    }

    [Fact]
    public async Task RequestGuarantor_AsLandlord_TransitionsApplication()
    {
        var (svc, db, app, prop) = Setup();
        app.Status = ApplicationStatus.IncomeValidationRequested;

        await svc.RequestGuarantorAsync(app.Id, prop.LandlordId, new RequestGuarantorDto("Necessário fiador."));

        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.True(refreshed.IsGuarantorRequired);
        Assert.Equal(GuarantorRequirementStatus.Requested, refreshed.GuarantorRequirementStatus);
        Assert.Equal(GuarantorRequirementResponse.Pending, refreshed.GuarantorRequirementResponse);
        Assert.Null(refreshed.GuarantorRequirementRespondedAt);
        Assert.Equal((int)ApplicationStatus.IncomeValidationRequested, refreshed.PreGuarantorRequestStatus);
        Assert.Equal(ApplicationStatus.GuarantorRequested, refreshed.Status);
    }

    [Fact]
    public async Task RequestGuarantor_NonLandlord_Throws()
    {
        var (svc, _, app, _) = Setup();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            svc.RequestGuarantorAsync(app.Id, Guid.NewGuid(), new RequestGuarantorDto("nope")));
    }

    [Fact]
    public async Task RequestGuarantor_WithOfficialContract_IgnoresLegacyPropertyFlag()
    {
        var (svc, db, app, prop) = Setup(acceptsGuarantor: false, officialContract: true);
        app.Status = ApplicationStatus.InterestConfirmed;

        await svc.RequestGuarantorAsync(app.Id, prop.LandlordId, new RequestGuarantorDto(null));

        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.True(refreshed.IsGuarantorRequired);
        Assert.Equal(GuarantorRequirementStatus.Requested, refreshed.GuarantorRequirementStatus);
    }

    [Fact]
    public async Task RequestGuarantor_WithoutOfficialContract_Throws()
    {
        var (svc, _, app, prop) = Setup(acceptsGuarantor: true, officialContract: false);
        app.Status = ApplicationStatus.InterestConfirmed;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RequestGuarantorAsync(app.Id, prop.LandlordId, new RequestGuarantorDto(null)));
    }

    [Theory]
    [InlineData(ApplicationStatus.Pending)]
    [InlineData(ApplicationStatus.VisitAccepted)]
    [InlineData(ApplicationStatus.Accepted)]
    [InlineData(ApplicationStatus.LeaseActive)]
    public async Task RequestGuarantor_BlockedUnlessIncomeOrInterestConfirmed(ApplicationStatus status)
    {
        var (svc, db, app, prop) = Setup();
        app.Status = status;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RequestGuarantorAsync(app.Id, prop.LandlordId, new RequestGuarantorDto(null)));

        Assert.Contains("após a validação de rendimentos e antes da aprovação", ex.Message);
        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(GuarantorRequirementStatus.NotRequested, refreshed.GuarantorRequirementStatus);
    }

    [Fact]
    public async Task RequestGuarantor_WhenRequirementAlreadyExists_Throws()
    {
        var (svc, db, app, prop) = Setup();
        app.Status = ApplicationStatus.IncomeValidationRequested;
        await svc.RequestGuarantorAsync(app.Id, prop.LandlordId, new RequestGuarantorDto(null));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RequestGuarantorAsync(app.Id, prop.LandlordId, new RequestGuarantorDto(null)));

        Assert.Contains("Já existe um requisito de fiador", ex.Message);
    }

    [Fact]
    public async Task WaiveGuarantor_RequiresReason()
    {
        var (svc, _, app, prop) = Setup();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.WaiveGuarantorAsync(app.Id, prop.LandlordId, new WaiveGuarantorDto("")));
    }

    // ===== Fix 1: re-invite after the landlord rejects a guarantor =====
    // Root cause: RejectAsync cleared app.GuarantorId but left the rejected
    // guarantor's InviteStatus as Accepted, so InviteGuarantorAsync's
    // active-guarantor guard kept blocking a replacement with
    // "Já existe um fiador ativo para esta candidatura.".

    /// Seed an application that already has an ACCEPTED guarantor under review
    /// (the state a landlord reviews before approving or rejecting).
    private async Task<Guid> SeedAcceptedGuarantorAsync(CatalogDbContext db, Application app)
    {
        var guarantor = new Guarantor
        {
            Id = Guid.NewGuid(),
            ApplicationId = app.Id,
            InvitedByUserId = app.TenantId,
            GuestEmail = "guarantor@test.pt",
            GuestEmailBlindIndex = "blind-guarantor",
            GuestAccessToken = "hash-guest-token",
            InviteStatus = GuarantorInviteStatus.Accepted,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        db.Guarantors.Add(guarantor);
        app.GuarantorId = guarantor.Id;
        app.GuarantorRequirementStatus = GuarantorRequirementStatus.LandlordReviewing;
        app.Status = ApplicationStatus.GuarantorReview;
        await db.SaveChangesAsync();
        return guarantor.Id;
    }

    [Fact]
    public async Task RejectAsync_MovesInviteToTerminalRejectedState()
    {
        var (svc, db, app, prop) = Setup();
        var guarantorId = await SeedAcceptedGuarantorAsync(db, app);

        await svc.RejectAsync(guarantorId, prop.LandlordId, new GuarantorDecisionDto("Não cumpre requisitos."));

        var rejected = await db.Guarantors.FirstAsync(g => g.Id == guarantorId);
        Assert.Equal(GuarantorInviteStatus.Rejected, rejected.InviteStatus);
        Assert.Equal("Não cumpre requisitos.", rejected.RejectionReason);
        // Guest token revoked with a per-row SHA-256 sentinel (never the empty
        // string — GuestAccessToken is NOT NULL under a UNIQUE index).
        Assert.Matches("^[0-9a-f]{64}$", rejected.GuestAccessToken);
        // Unmatchable: a lookup hashes the supplied token and compares hashes, so
        // even presenting the sentinel itself must not resolve the row.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            svc.GetByGuestTokenAsync(rejected.GuestAccessToken));
        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(GuarantorRequirementStatus.Rejected, refreshed.GuarantorRequirementStatus);
        Assert.Null(refreshed.GuarantorId);
        Assert.Equal(ApplicationStatus.InterestConfirmed, refreshed.Status);
    }

    [Fact]
    public async Task RejectAsync_TwoConsecutiveRejects_ProduceDistinctUniqueSafeTokens()
    {
        // red->green regression: before the sentinel fix, RejectAsync wrote the
        // empty string, which collides on the UNIQUE index IX_Guarantors_GuestAccessToken
        // on the SECOND rejection in the DB's lifetime (SaveChanges -> 500). The
        // in-memory provider does not enforce the index, so the guard here is the
        // distinctness of the two revoked tokens.
        var (svc, db, app, prop) = Setup();
        var firstId = await SeedAcceptedGuarantorAsync(db, app);

        var secondApp = new Application
        {
            Id = Guid.NewGuid(), PropertyId = prop.Id, TenantId = app.TenantId,
            Message = "m2", DurationMonths = 12, Status = ApplicationStatus.GuarantorReview, CreatedAt = DateTime.UtcNow
        };
        db.Applications.Add(secondApp);
        var secondId = await SeedAcceptedGuarantorAsync(db, secondApp);

        await svc.RejectAsync(firstId, prop.LandlordId, new GuarantorDecisionDto("Rejeitado primeiro."));
        await svc.RejectAsync(secondId, prop.LandlordId, new GuarantorDecisionDto("Rejeitado segundo."));

        var first = await db.Guarantors.FirstAsync(g => g.Id == firstId);
        var second = await db.Guarantors.FirstAsync(g => g.Id == secondId);
        Assert.NotEqual(first.GuestAccessToken, second.GuestAccessToken);
        Assert.Matches("^[0-9a-f]{64}$", first.GuestAccessToken);
        Assert.Matches("^[0-9a-f]{64}$", second.GuestAccessToken);
    }

    [Fact]
    public async Task RejectAsync_ThenReinvite_Succeeds()
    {
        var (svc, db, app, prop) = Setup();
        var guarantorId = await SeedAcceptedGuarantorAsync(db, app);
        await svc.RejectAsync(guarantorId, prop.LandlordId, new GuarantorDecisionDto("Rejeitado."));

        // red->green: before the fix this threw "Já existe um fiador ativo para esta candidatura."
        var summary = await svc.InviteGuarantorAsync(
            app.Id, app.TenantId, new CreateGuarantorInviteDto("replacement@test.pt"), null);

        Assert.NotNull(summary);
        Assert.Equal("Pending", summary.InviteStatus);
        var replacement = await db.Guarantors.FirstAsync(g => g.GuestEmail == "replacement@test.pt");
        Assert.Equal(GuarantorInviteStatus.Pending, replacement.InviteStatus);
        Assert.Equal(2, db.Guarantors.Count());
        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(GuarantorRequirementStatus.Requested, refreshed.GuarantorRequirementStatus);
        Assert.True(refreshed.IsGuarantorRequired);
    }

    [Fact]
    public async Task RejectAsync_RejectedGuarantor_DoesNotCountAsActive()
    {
        var (svc, db, app, prop) = Setup();
        var guarantorId = await SeedAcceptedGuarantorAsync(db, app);
        await svc.RejectAsync(guarantorId, prop.LandlordId, new GuarantorDecisionDto("Rejeitado."));

        // The rejected row itself must not be picked up as active by any reader:
        // it leaves InviteStatus == Accepted, and the application participant /
        // lease-signer readers all predicate on Accepted.
        var rejected = await db.Guarantors.FirstAsync(g => g.Id == guarantorId);
        Assert.NotEqual(GuarantorInviteStatus.Accepted, rejected.InviteStatus);

        // And the tenant can re-invite while the rejected row still exists.
        var summary = await svc.InviteGuarantorAsync(
            app.Id, app.TenantId, new CreateGuarantorInviteDto("replacement@test.pt"), null);
        Assert.NotNull(summary);
    }

    [Fact]
    public async Task InviteGuarantor_WithActiveAcceptedGuarantor_StillThrows()
    {
        var (svc, db, app, _) = Setup();
        await SeedAcceptedGuarantorAsync(db, app);

        // Regression guard: while a guarantor is accepted and the requirement has
        // NOT been rejected, inviting another guarantor stays blocked.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.InviteGuarantorAsync(app.Id, app.TenantId, new CreateGuarantorInviteDto("replacement@test.pt"), null));
    }

    [Fact]
    public async Task ApproveAsync_AcceptedGuarantor_UnaffectedByRejectedState()
    {
        var (svc, db, app, prop) = Setup();
        var guarantorId = await SeedAcceptedGuarantorAsync(db, app);

        var result = await svc.ApproveAsync(guarantorId, prop.LandlordId);

        Assert.Equal("Approved", result.RequirementStatus);
        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(GuarantorRequirementStatus.Approved, refreshed.GuarantorRequirementStatus);
        Assert.Equal(ApplicationStatus.InterestConfirmed, refreshed.Status);
        Assert.Equal(guarantorId, refreshed.GuarantorId);
        var accepted = await db.Guarantors.FirstAsync(g => g.Id == guarantorId);
        Assert.Equal(GuarantorInviteStatus.Accepted, accepted.InviteStatus);
    }

    // ===== Requisito OBRIGATÓRIO de fiador (senhorio impõe, inquilino responde) =====

    /// Sets up a landlord-imposed obligatory requirement from the given origin status.
    private async Task RequestObligatoryAsync(GuarantorService svc, CatalogDbContext db, Application app, Property prop,
        ApplicationStatus origin = ApplicationStatus.IncomeValidationRequested)
    {
        app.Status = origin;
        await svc.RequestGuarantorAsync(app.Id, prop.LandlordId, new RequestGuarantorDto("Requisito obrigatório."));
    }

    [Fact]
    public async Task AcceptGuarantorRequirement_AsTenant_TransitionsAndNotifiesLandlord()
    {
        var (svc, db, app, prop) = Setup();
        await RequestObligatoryAsync(svc, db, app, prop);

        var result = await svc.AcceptGuarantorRequirementAsync(app.Id, app.TenantId);

        Assert.Equal("Accepted", result.GuarantorRequirementResponse);
        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(GuarantorRequirementResponse.Accepted, refreshed.GuarantorRequirementResponse);
        Assert.NotNull(refreshed.GuarantorRequirementRespondedAt);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            prop.LandlordId, "guarantor_requirement_responded",
            "O inquilino aceitou o requisito de fiador.", app.Id), Times.Once);
        Assert.Contains(db.ApplicationHistories, h => h.Action == "GuarantorRequirementAccepted");
    }

    [Fact]
    public async Task RefuseGuarantorRequirement_AsTenant_TransitionsAndNotifiesLandlord()
    {
        var (svc, db, app, prop) = Setup();
        await RequestObligatoryAsync(svc, db, app, prop);

        var result = await svc.RefuseGuarantorRequirementAsync(app.Id, app.TenantId);

        Assert.Equal("Refused", result.GuarantorRequirementResponse);
        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(GuarantorRequirementResponse.Refused, refreshed.GuarantorRequirementResponse);
        Assert.NotNull(refreshed.GuarantorRequirementRespondedAt);
        _notificationMock.Verify(n => n.SendNotificationAsync(
            prop.LandlordId, "guarantor_requirement_responded",
            It.Is<string>(m => m.Contains("recusou o requisito de fiador")), app.Id), Times.Once);
    }

    [Fact]
    public async Task RespondToGuarantorRequirement_ByLandlord_Throws()
    {
        var (svc, db, app, prop) = Setup();
        await RequestObligatoryAsync(svc, db, app, prop);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            svc.AcceptGuarantorRequirementAsync(app.Id, prop.LandlordId));

        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(GuarantorRequirementResponse.Pending, refreshed.GuarantorRequirementResponse);
    }

    [Fact]
    public async Task RespondToGuarantorRequirement_WhenNoRequirement_Throws()
    {
        var (svc, _, app, _) = Setup();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.AcceptGuarantorRequirementAsync(app.Id, app.TenantId));

        Assert.Contains("Não existe nenhum requisito", ex.Message);
    }

    [Fact]
    public async Task RespondToGuarantorRequirement_DoubleRespond_Throws()
    {
        var (svc, db, app, prop) = Setup();
        await RequestObligatoryAsync(svc, db, app, prop);
        await svc.AcceptGuarantorRequirementAsync(app.Id, app.TenantId);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.AcceptGuarantorRequirementAsync(app.Id, app.TenantId));

        Assert.Contains("Já respondeste", ex.Message);
    }

    [Fact]
    public async Task InviteGuarantor_BlockedWhileObligatoryRequirementPending()
    {
        var (svc, db, app, prop) = Setup();
        await RequestObligatoryAsync(svc, db, app, prop);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.InviteGuarantorAsync(app.Id, app.TenantId, new CreateGuarantorInviteDto("g@test.pt"), null));

        Assert.Contains("Confirma primeiro o requisito de fiador.", ex.Message);
        Assert.Empty(db.Guarantors);
    }

    [Fact]
    public async Task InviteGuarantor_AllowedAfterRequirementAccepted()
    {
        var (svc, db, app, prop) = Setup();
        await RequestObligatoryAsync(svc, db, app, prop);
        await svc.AcceptGuarantorRequirementAsync(app.Id, app.TenantId);

        var summary = await svc.InviteGuarantorAsync(app.Id, app.TenantId, new CreateGuarantorInviteDto("g@test.pt"), null);

        Assert.NotNull(summary);
        Assert.Single(db.Guarantors);
    }

    [Fact]
    public async Task InviteGuarantor_VoluntaryPath_UnaffectedByRequirementGate()
    {
        var (svc, db, app, _) = Setup();
        // No landlord-imposed requirement: PreGuarantorRequestStatus is null, so the
        // obligatory gate never engages for a voluntary tenant invite.
        var summary = await svc.InviteGuarantorAsync(app.Id, app.TenantId, new CreateGuarantorInviteDto("voluntary@test.pt"), null);

        Assert.NotNull(summary);
        Assert.Single(db.Guarantors);
        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Null(refreshed.PreGuarantorRequestStatus);
    }

    [Fact]
    public async Task WaiveGuarantor_RestoresPreRequestStatus_FromIncomeValidationRequested()
    {
        var (svc, db, app, prop) = Setup();
        await RequestObligatoryAsync(svc, db, app, prop, ApplicationStatus.IncomeValidationRequested);

        await svc.WaiveGuarantorAsync(app.Id, prop.LandlordId, new WaiveGuarantorDto("Dispensado."));

        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(ApplicationStatus.IncomeValidationRequested, refreshed.Status);
        Assert.Equal(GuarantorRequirementStatus.Waived, refreshed.GuarantorRequirementStatus);
        Assert.False(refreshed.IsGuarantorRequired);
        Assert.Null(refreshed.PreGuarantorRequestStatus);
        Assert.Equal(GuarantorRequirementResponse.Pending, refreshed.GuarantorRequirementResponse);
    }

    [Fact]
    public async Task WaiveGuarantor_RestoresPreRequestStatus_FromInterestConfirmed()
    {
        var (svc, db, app, prop) = Setup();
        await RequestObligatoryAsync(svc, db, app, prop, ApplicationStatus.InterestConfirmed);

        await svc.WaiveGuarantorAsync(app.Id, prop.LandlordId, new WaiveGuarantorDto("Dispensado."));

        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(ApplicationStatus.InterestConfirmed, refreshed.Status);
    }

    [Fact]
    public async Task WaiveGuarantor_WhenPreRequestStatusNull_DefaultsToInterestConfirmed()
    {
        var (svc, db, app, prop) = Setup();
        // Latent-bug scenario: app stuck in GuarantorRequested with no recorded origin.
        app.Status = ApplicationStatus.GuarantorRequested;
        app.IsGuarantorRequired = true;
        app.GuarantorRequirementStatus = GuarantorRequirementStatus.Requested;

        await svc.WaiveGuarantorAsync(app.Id, prop.LandlordId, new WaiveGuarantorDto("Dispensado."));

        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(ApplicationStatus.InterestConfirmed, refreshed.Status);
        Assert.Equal(GuarantorRequirementStatus.Waived, refreshed.GuarantorRequirementStatus);
        Assert.False(refreshed.IsGuarantorRequired);
    }

    [Fact]
    public async Task GuarantorDecline_KeepsRequirementOpen_ForReinvite()
    {
        // Product rule: re-invites after a guarantor decline are free. The tenant
        // accepted the obligatory requirement (response=Accepted), the invited
        // guarantor declines, and a replacement invite must go through.
        var (svc, db, app, prop) = Setup();
        await RequestObligatoryAsync(svc, db, app, prop);
        await svc.AcceptGuarantorRequirementAsync(app.Id, app.TenantId);

        var guarantorUserId = Guid.NewGuid();
        var pending = new Guarantor
        {
            Id = Guid.NewGuid(), ApplicationId = app.Id, InvitedByUserId = app.TenantId,
            UserId = guarantorUserId, GuestEmail = "decliner@test.pt", GuestAccessToken = "hash-decliner",
            InviteStatus = GuarantorInviteStatus.Pending, CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        db.Guarantors.Add(pending);
        await db.SaveChangesAsync();

        await svc.DeclineInviteAsync(pending.Id, guarantorUserId, new GuarantorDecisionDto("Não posso."));

        var declined = await db.Guarantors.FirstAsync(g => g.Id == pending.Id);
        Assert.Equal(GuarantorInviteStatus.Declined, declined.InviteStatus);

        var replacement = await svc.InviteGuarantorAsync(app.Id, app.TenantId, new CreateGuarantorInviteDto("replacement@test.pt"), null);
        Assert.NotNull(replacement);
        Assert.Equal(2, db.Guarantors.Count());
    }

    // ===== Convite de email enriquecido (parte 2) =====

    [Fact]
    public async Task InviteEmail_VoluntaryPath_PassesFullContextVariables()
    {
        var (svc, db, app, _) = Setup();
        app.Status = ApplicationStatus.InterestConfirmed;
        await db.SaveChangesAsync();

        await svc.InviteGuarantorAsync(app.Id, app.TenantId, new CreateGuarantorInviteDto("voluntary@test.pt"), null);

        Assert.NotNull(_lastEmailVariables);
        Assert.Equal("Tenant", _lastEmailVariables["InviterName"]);
        Assert.Equal("Test", _lastEmailVariables["PropertyTitle"]);
        Assert.Equal("Interesse confirmado", _lastEmailVariables["ApplicationStatusLabel"]);
        Assert.Equal("Landlord", _lastEmailVariables["LandlordName"]);
        Assert.Equal("Tenant", _lastEmailVariables["TenantNames"]);
        Assert.Equal("Lx", _lastEmailVariables["PropertyMunicipality"]);
        Assert.Equal("800,00 €", _lastEmailVariables["MonthlyRent"]);
        Assert.Contains("por opção própria", _lastEmailVariables["InviteReason"]);
        Assert.DoesNotContain("senhorio exigiu", _lastEmailVariables["InviteReason"]);
        Assert.Contains("identificação", _lastEmailVariables["GuarantorDataDisclosure"]);
        Assert.Contains("comprovativo de morada", _lastEmailVariables["GuarantorDataDisclosure"]);
        Assert.Contains("rendimento", _lastEmailVariables["GuarantorDataDisclosure"]);
        Assert.StartsWith("http://localhost:5173/guarantor/guest/", _lastEmailVariables["GuestAccessUrl"]);
    }

    [Fact]
    public async Task InviteEmail_VoluntaryPath_CoTenant_IncludesBothTenantNames()
    {
        var (svc, db, app, _) = Setup();
        var coTenantId = Guid.NewGuid();
        app.CoTenantUserId = coTenantId;
        app.Status = ApplicationStatus.InterestConfirmed;
        await db.SaveChangesAsync();
        _userRepoMock.Setup(r => r.GetByIdAsync(coTenantId))
            .ReturnsAsync(new User { Id = coTenantId, Email = "co@t.pt", Name = "Co Tenant" });

        await svc.InviteGuarantorAsync(app.Id, app.TenantId, new CreateGuarantorInviteDto("voluntary@test.pt"), null);

        Assert.NotNull(_lastEmailVariables);
        Assert.Equal("Tenant e Co Tenant", _lastEmailVariables["TenantNames"]);
    }

    [Fact]
    public async Task InviteEmail_ObligatoryPath_UsesLandlordRequiredReason()
    {
        var (svc, db, app, prop) = Setup();
        await RequestObligatoryAsync(svc, db, app, prop);
        await svc.AcceptGuarantorRequirementAsync(app.Id, app.TenantId);

        await svc.InviteGuarantorAsync(app.Id, app.TenantId, new CreateGuarantorInviteDto("obligatory@test.pt"), null);

        Assert.NotNull(_lastEmailVariables);
        Assert.Contains("senhorio exigiu", _lastEmailVariables["InviteReason"]);
        Assert.Contains("obrigatório", _lastEmailVariables["InviteReason"]);
        Assert.DoesNotContain("por opção própria", _lastEmailVariables["InviteReason"]);
        Assert.Equal("Fiador solicitado", _lastEmailVariables["ApplicationStatusLabel"]);
    }

    [Theory]
    [InlineData("obligatory")]
    [InlineData("voluntary")]
    public async Task InviteEmail_SeedTemplate_RendersAllProvidedVariables(string variant)
    {
        // Proves the seed template body/text placeholders resolve against the exact
        // dictionary the send site builds — no unresolved {{Key}} can reach the
        // recipient, for both the landlord-required and the voluntary variant.
        var definition = CommunicationCatalog.GetEmailTemplateDefinition(CommunicationEmailTemplateKeys.ApplicationGuarantorInvite);

        var reason = variant == "obligatory"
            ? "O senhorio exigiu um fiador para esta candidatura — o teu contributo é obrigatório para prosseguir com o arrendamento."
            : "O candidato indicou-te como fiador por opção própria, sem que o senhorio o exigisse.";

        var variables = new Dictionary<string, string?>
        {
            ["AppName"] = "Wekaza",
            ["InviterName"] = "Ana Ferreira",
            ["PropertyTitle"] = "T2 renovado no Chiado",
            ["GuestAccessUrl"] = "https://app.wekaza.pt/guarantor/guest/token-abc",
            ["ApplicationStatusLabel"] = "Interesse confirmado",
            ["LandlordName"] = "Manuel Silva",
            ["TenantNames"] = "Ana Ferreira e Rui Costa",
            ["PropertyMunicipality"] = "Lisboa",
            ["MonthlyRent"] = "800,00 €",
            ["InviteReason"] = reason,
            ["GuarantorDataDisclosure"] = "Ao aceitares o convite, terás de partilhar a tua identificação, um comprovativo de morada e documentos de rendimento para validação."
        };

        foreach (var body in new[] { definition.BodyHtmlTemplate, definition.BodyTextTemplate! })
        {
            var tokens = Regex.Matches(body, @"\{\{\s*(?<key>[A-Za-z0-9_]+)\s*\}\}")
                .Select(m => m.Groups["key"].Value)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var token in tokens)
            {
                Assert.Contains(token, definition.SupportedVariables);
                Assert.Contains(token, variables.Keys);
            }
        }

        var renderedHtml = RenderTokens(definition.BodyHtmlTemplate, variables);
        Assert.Contains("Ana Ferreira e Rui Costa", renderedHtml);
        Assert.Contains("Manuel Silva", renderedHtml);
        Assert.Contains("Lisboa", renderedHtml);
        Assert.Contains("800,00 €", renderedHtml);
        Assert.Contains("Interesse confirmado", renderedHtml);
        Assert.Contains(reason, renderedHtml);
        Assert.Contains("comprovativo de morada", renderedHtml);
        Assert.DoesNotContain("{{", renderedHtml);

        var renderedText = RenderTokens(definition.BodyTextTemplate!, variables);
        Assert.Contains(reason, renderedText);
        Assert.Contains("comprovativo de morada", renderedText);
        Assert.DoesNotContain("{{", renderedText);
    }

    // ===== DTO de resumo com contexto da candidatura (parte 2) =====

    [Fact]
    public async Task InviteGuarantor_Voluntary_SummaryCarriesGuestContextFields()
    {
        var (svc, db, app, prop) = Setup();
        app.Status = ApplicationStatus.InterestConfirmed;
        await db.SaveChangesAsync();

        _userServiceMock.Setup(s => s.GetPublicProfileAsync(app.TenantId, It.IsAny<Guid>()))
            .ReturnsAsync(new PublicUserProfileDto(app.TenantId, "Tenant Name", null, null, 0, false, false, null, null));
        _userServiceMock.Setup(s => s.GetPublicProfileAsync(prop.LandlordId, It.IsAny<Guid>()))
            .ReturnsAsync(new PublicUserProfileDto(prop.LandlordId, "Landlord Name", null, null, 0, false, false, null, null));

        var summary = await svc.InviteGuarantorAsync(app.Id, app.TenantId, new CreateGuarantorInviteDto("g@test.pt"), null);

        Assert.Equal(new[] { "Tenant Name" }, summary.TenantNames);
        Assert.Equal("Landlord Name", summary.LandlordName);
        Assert.Equal("Interesse confirmado", summary.ApplicationStatusLabel);
        Assert.Equal(12, summary.DurationMonths);
        Assert.Equal(800m, summary.MonthlyRent);
        Assert.Equal("Lx", summary.PropertyMunicipality);
        Assert.False(summary.RequestedByLandlord);
    }

    [Fact]
    public async Task GetByGuestToken_SummaryCarriesObligatoryContext()
    {
        var (svc, db, app, prop) = Setup();
        var coTenantId = Guid.NewGuid();
        app.CoTenantUserId = coTenantId;
        app.DurationMonths = 24;
        app.Status = ApplicationStatus.GuarantorReview;
        app.PreGuarantorRequestStatus = (int)ApplicationStatus.InterestConfirmed;
        await db.SaveChangesAsync();

        _userServiceMock.Setup(s => s.GetPublicProfileAsync(app.TenantId, It.IsAny<Guid>()))
            .ReturnsAsync(new PublicUserProfileDto(app.TenantId, "Tenant Name", null, null, 0, false, false, null, null));
        _userServiceMock.Setup(s => s.GetPublicProfileAsync(coTenantId, It.IsAny<Guid>()))
            .ReturnsAsync(new PublicUserProfileDto(coTenantId, "Co Tenant Name", null, null, 0, false, false, null, null));
        _userServiceMock.Setup(s => s.GetPublicProfileAsync(prop.LandlordId, It.IsAny<Guid>()))
            .ReturnsAsync(new PublicUserProfileDto(prop.LandlordId, "Landlord Name", null, null, 0, false, false, null, null));

        var rawToken = "guest-token-abc";
        var storedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))).ToLowerInvariant();
        db.Guarantors.Add(new Guarantor
        {
            Id = Guid.NewGuid(), ApplicationId = app.Id, InvitedByUserId = app.TenantId,
            GuestEmail = "guarantor@test.pt", GuestEmailBlindIndex = "blind-guarantor",
            GuestAccessToken = storedHash, InviteStatus = GuarantorInviteStatus.Pending,
            CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(7)
        });
        await db.SaveChangesAsync();

        var summary = await svc.GetByGuestTokenAsync(rawToken);

        Assert.Equal(new[] { "Tenant Name", "Co Tenant Name" }, summary.TenantNames);
        Assert.Equal("Landlord Name", summary.LandlordName);
        Assert.Equal("Fiador em análise", summary.ApplicationStatusLabel);
        Assert.Equal(24, summary.DurationMonths);
        Assert.Equal(800m, summary.MonthlyRent);
        Assert.Equal("Lx", summary.PropertyMunicipality);
        Assert.True(summary.RequestedByLandlord);
    }

    private static string RenderTokens(string template, IReadOnlyDictionary<string, string?> variables)
        => Regex.Replace(template, @"\{\{\s*(?<key>[A-Za-z0-9_]+)\s*\}\}",
            m => variables.TryGetValue(m.Groups["key"].Value, out var value) ? value ?? string.Empty : m.Value);
}
