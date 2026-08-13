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
            .ReturnsAsync((string key, IReadOnlyDictionary<string, string?> _, string _, CancellationToken _) =>
                new RenderedEmailTemplateContent(key, key, "v1", "subject", "body", "body", false, new Dictionary<string, string>()));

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

        await svc.RequestGuarantorAsync(app.Id, prop.LandlordId, new RequestGuarantorDto("Necessário fiador."));

        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.True(refreshed.IsGuarantorRequired);
        Assert.Equal(GuarantorRequirementStatus.Requested, refreshed.GuarantorRequirementStatus);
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

        await svc.RequestGuarantorAsync(app.Id, prop.LandlordId, new RequestGuarantorDto(null));

        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.True(refreshed.IsGuarantorRequired);
        Assert.Equal(GuarantorRequirementStatus.Requested, refreshed.GuarantorRequirementStatus);
    }

    [Fact]
    public async Task RequestGuarantor_WithoutOfficialContract_Throws()
    {
        var (svc, _, app, prop) = Setup(acceptsGuarantor: true, officialContract: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RequestGuarantorAsync(app.Id, prop.LandlordId, new RequestGuarantorDto(null)));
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
}
