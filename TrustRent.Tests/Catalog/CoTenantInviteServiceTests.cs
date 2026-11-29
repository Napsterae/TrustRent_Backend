using Microsoft.EntityFrameworkCore;
using Moq;
using TrustRent.Shared.Communications;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Catalog;

public class CoTenantInviteServiceTests
{
    private readonly Mock<IUserRepository> _userRepoMock = new();
    private readonly Mock<IUserService> _userServiceMock = new();
    private readonly Mock<INotificationService> _notificationMock = new();
    private readonly Mock<ICommunicationContentService> _communicationContentMock = new();
    private readonly Mock<IEmailService> _emailMock = new();

    private (CoTenantInviteService Service, CatalogDbContext Db, Application App) Setup(string? coTenantEmail = "co@test.pt", Guid? coTenantUserId = null)
    {
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new CatalogDbContext(options);

        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        User? coTenantUser = null;
        var property = new Property
        {
            Id = Guid.NewGuid(), LandlordId = landlordId, Title = "Test", Description = "d",
            Price = 800m, PropertyType = "Apartment", Typology = "T2", Area = 80m, Rooms = 2, Bathrooms = 1,
            Floor = "1", District = "Lx", Municipality = "Lx", Parish = "P", DoorNumber = "1", Street = "R",
            PostalCode = "1000-001", IsPublic = true,
            HasOfficialContract = true, AcceptsGuarantor = true,
        };
        db.Properties.Add(property);
        var app = new Application
        {
            Id = Guid.NewGuid(), PropertyId = property.Id, TenantId = tenantId,
            Message = "m", DurationMonths = 12, Status = ApplicationStatus.Pending, CreatedAt = DateTime.UtcNow
        };
        db.Applications.Add(app);
        db.SaveChanges();

        if (coTenantEmail != null)
        {
            coTenantUser = new User { Id = coTenantUserId ?? Guid.NewGuid(), Email = coTenantEmail, Name = "Co Tenant" };
            _userRepoMock.Setup(r => r.GetByEmailAsync(It.Is<string>(e => e == coTenantEmail)))
                .ReturnsAsync(coTenantUser);
        }
        _userRepoMock.Setup(r => r.GetByEmailAsync(It.Is<string>(e => e != coTenantEmail)))
            .ReturnsAsync((User?)null);
        _userRepoMock.Setup(r => r.GetByIdAsync(tenantId))
            .ReturnsAsync(new User { Id = tenantId, Email = "principal@test.pt", Name = "Principal" });
        _userRepoMock.Setup(r => r.GetByIdAsync(landlordId))
            .ReturnsAsync(new User { Id = landlordId, Email = "landlord@test.pt", Name = "Landlord" });
        if (coTenantUser != null)
        {
            // Registered invitees resolve by id at accept time (email matches by construction).
            _userRepoMock.Setup(r => r.GetByIdAsync(coTenantUser.Id)).ReturnsAsync(coTenantUser);
        }
        _userServiceMock.Setup(s => s.GetPublicProfileAsync(It.IsAny<Guid>(), It.IsAny<Guid>()))
            .ReturnsAsync(new PublicUserProfileDto(tenantId, "Inviter", null, null, 0, false, false, null, null));

        _communicationContentMock
            .Setup(service => service.RenderEmailTemplateAsync(
                CommunicationEmailTemplateKeys.ApplicationCoTenantInvite,
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RenderedEmailTemplateContent(
                CommunicationEmailTemplateKeys.ApplicationCoTenantInvite,
                "Convite de co-candidato",
                "v1",
                "subject",
                "body",
                "body",
                false,
                new Dictionary<string, string>()));

        var svc = new CoTenantInviteService(db, _userRepoMock.Object, _userServiceMock.Object, _notificationMock.Object, _communicationContentMock.Object, _emailMock.Object);
        return (svc, db, app);
    }

    [Fact]
    public async Task CreateInvite_FromPrincipalTenant_CreatesPendingInvite()
    {
        var (svc, db, app) = Setup();

        var dto = new CreateCoTenantInviteDto("co@test.pt");
        var result = await svc.CreateInviteAsync(app.Id, app.TenantId, dto, sourceIp: null);

        Assert.NotNull(result);
        Assert.Equal("Pending", result.Status);
        Assert.Single(db.ApplicationCoTenantInvites);
        _emailMock.Verify(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task CreateInvite_FromOtherUser_Throws()
    {
        var (svc, _, app) = Setup();
        var someoneElse = Guid.NewGuid();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            svc.CreateInviteAsync(app.Id, someoneElse, new CreateCoTenantInviteDto("co@test.pt"), null));
    }

    [Fact]
    public async Task CreateInvite_DuplicateSameEmail_ReturnsExistingInvite()
    {
        var (svc, _, app) = Setup();
        var first = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("co@test.pt"), null);

        var second = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("co@test.pt"), null);

        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task CreateInvite_UserNotRegistered_CreatesEmailOnlyInvite()
    {
        var (svc, db, app) = Setup(coTenantEmail: null);

        var result = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("missing@test.pt"), null);

        Assert.NotNull(result);
        Assert.Equal("missing@test.pt", result.InviteeEmail);
        Assert.Null(result.InviteeUserId);
        Assert.Single(db.ApplicationCoTenantInvites);
        _notificationMock.Verify(n => n.SendNotificationAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid?>()), Times.Never);
        _emailMock.Verify(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task AcceptInvite_AssignsCoTenantToApplication()
    {
        var coUserId = Guid.NewGuid();
        var (svc, db, app) = Setup(coTenantUserId: coUserId);
        var invite = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("co@test.pt"), null);

        await svc.AcceptInviteAsync(invite.Id, coUserId);

        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(coUserId, refreshed.CoTenantUserId);
    }

    // ===== Security: email ownership on accept/decline (unregistered invites) =====
    // An invite created for an UNREGISTERED address has InviteeUserId null at
    // submit. Previously ANY signed-in user could accept/decline it by guessing
    // the invite id. Now the acting user must own the invited email (session
    // email == invited email, compared with the platform's canonical
    // normalization).

    [Fact]
    public async Task AcceptInvite_UnregisteredInvite_DifferentUserEmail_ThrowsUnauthorized()
    {
        var (svc, _, app) = Setup(coTenantEmail: null);
        var invite = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("missing@test.pt"), null);
        Assert.Null(invite.InviteeUserId);

        var attackerId = Guid.NewGuid();
        _userRepoMock.Setup(r => r.GetByIdAsync(attackerId))
            .ReturnsAsync(new User { Id = attackerId, Email = "attacker@test.pt", Name = "Attacker" });

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            svc.AcceptInviteAsync(invite.Id, attackerId));
    }

    [Fact]
    public async Task AcceptInvite_UnregisteredInvite_OwnerEmail_AcceptsAndBackfillsInviteeUserId()
    {
        var (svc, db, app) = Setup(coTenantEmail: null);
        var invite = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("missing@test.pt"), null);
        Assert.Null(invite.InviteeUserId);

        // The invited person later registered with the same email.
        var ownerId = Guid.NewGuid();
        _userRepoMock.Setup(r => r.GetByIdAsync(ownerId))
            .ReturnsAsync(new User { Id = ownerId, Email = "missing@test.pt", Name = "Owner" });

        var result = await svc.AcceptInviteAsync(invite.Id, ownerId);

        Assert.Equal("Accepted", result.Status);
        Assert.Equal(ownerId, result.InviteeUserId);
        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(ownerId, refreshed.CoTenantUserId);
    }

    [Fact]
    public async Task AcceptInvite_RegisteredInvitee_EmailMatchesByConstruction_KeepsAccepting()
    {
        // Invite resolved to an existing account at submit: the stored invite
        // email and the invitee's stored email are the same canonical email, so
        // the ownership guard must pass exactly as before.
        var coUserId = Guid.NewGuid();
        var (svc, db, app) = Setup(coTenantUserId: coUserId);
        var invite = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("co@test.pt"), null);
        Assert.Equal(coUserId, invite.InviteeUserId);

        await svc.AcceptInviteAsync(invite.Id, coUserId);

        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(coUserId, refreshed.CoTenantUserId);
    }

    [Fact]
    public async Task AcceptInvite_EmailComparison_IsCaseAndDiacriticsInsensitive()
    {
        var (svc, db, app) = Setup(coTenantEmail: null);

        // Invite stored with the creation-time Trim+ToLowerInvariant value
        // (diacritics kept: "João.Pereira@Test.pt" -> "joão.pereira@test.pt").
        var invite = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("João.Pereira@Test.pt"), null);
        Assert.Equal("joão.pereira@test.pt", invite.InviteeEmail);

        // Identity stores the canonical normalized form (diacritics stripped,
        // lowercase) and the session email may differ in case from the invite.
        var ownerId = Guid.NewGuid();
        _userRepoMock.Setup(r => r.GetByIdAsync(ownerId))
            .ReturnsAsync(new User { Id = ownerId, Email = "JOÃO.PEREIRA@test.pt", Name = "João" });

        var result = await svc.AcceptInviteAsync(invite.Id, ownerId);

        Assert.Equal("Accepted", result.Status);
        var refreshed = await db.Applications.FirstAsync(a => a.Id == app.Id);
        Assert.Equal(ownerId, refreshed.CoTenantUserId);
    }

    [Fact]
    public async Task DeclineInvite_UnregisteredInvite_DifferentUserEmail_ThrowsUnauthorized()
    {
        var (svc, _, app) = Setup(coTenantEmail: null);
        var invite = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("missing@test.pt"), null);

        var attackerId = Guid.NewGuid();
        _userRepoMock.Setup(r => r.GetByIdAsync(attackerId))
            .ReturnsAsync(new User { Id = attackerId, Email = "attacker@test.pt", Name = "Attacker" });

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            svc.DeclineInviteAsync(invite.Id, attackerId, new RespondCoTenantInviteDto()));
    }

    [Fact]
    public async Task DeclineInvite_UnregisteredInvite_OwnerEmail_Declines()
    {
        var (svc, db, app) = Setup(coTenantEmail: null);
        var invite = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("missing@test.pt"), null);

        var ownerId = Guid.NewGuid();
        _userRepoMock.Setup(r => r.GetByIdAsync(ownerId))
            .ReturnsAsync(new User { Id = ownerId, Email = "missing@test.pt", Name = "Owner" });

        var result = await svc.DeclineInviteAsync(invite.Id, ownerId, new RespondCoTenantInviteDto("Não tenho interesse."));

        Assert.Equal("Declined", result.Status);
        var row = await db.ApplicationCoTenantInvites.FirstAsync(i => i.Id == invite.Id);
        Assert.Equal(CoTenantInviteStatus.Declined, row.Status);
        Assert.Equal(ownerId, row.InviteeUserId);
    }

    // ===== Audit: endpoint authorization =====

    [Fact]
    public async Task GetInvitesForApplication_PrincipalAndLandlord_CanRead()
    {
        var (svc, db, app) = Setup();
        var landlordId = (await db.Properties.FirstAsync()).LandlordId;

        var principalResult = await svc.GetInvitesForApplicationAsync(app.Id, app.TenantId);
        Assert.NotNull(principalResult);

        var landlordResult = await svc.GetInvitesForApplicationAsync(app.Id, landlordId);
        Assert.NotNull(landlordResult);
    }

    [Fact]
    public async Task GetInvitesForApplication_CoTenant_ThrowsUnauthorized()
    {
        var coUserId = Guid.NewGuid();
        var (svc, db, app) = Setup(coTenantUserId: coUserId);
        var invite = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("co@test.pt"), null);
        await svc.AcceptInviteAsync(invite.Id, coUserId);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            svc.GetInvitesForApplicationAsync(app.Id, coUserId));
    }

    [Fact]
    public async Task GetInvitesForApplication_PendingInvitee_ThrowsUnauthorized()
    {
        var coUserId = Guid.NewGuid();
        var (svc, _, app) = Setup(coTenantUserId: coUserId);
        var invite = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("co@test.pt"), null);
        Assert.NotNull(invite);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            svc.GetInvitesForApplicationAsync(app.Id, coUserId));
    }

    [Fact]
    public async Task GetPendingInvitesForUser_IsInviteeScoped_ByEmailWhenUnregistered()
    {
        // Invitee scoping is by construction: registered invitees match by id,
        // and a user who later registers with the invited email matches by it.
        var (svc, _, app) = Setup(coTenantEmail: null);
        await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("missing@test.pt"), null);

        var laterRegistrantId = Guid.NewGuid();
        _userRepoMock.Setup(r => r.GetByIdAsync(laterRegistrantId))
            .ReturnsAsync(new User { Id = laterRegistrantId, Email = "missing@test.pt", Name = "Owner" });

        var invites = await svc.GetPendingInvitesForUserAsync(laterRegistrantId);

        var invite = Assert.Single(invites);
        Assert.Equal(app.Id, invite.ApplicationId);
        Assert.Equal("missing@test.pt", invite.InviteeEmail);
    }

    [Fact]
    public async Task GetPendingInvitesForUser_OtherUser_SeesNothing()
    {
        var (svc, _, app) = Setup(coTenantEmail: null);
        await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("missing@test.pt"), null);

        var otherId = Guid.NewGuid();
        _userRepoMock.Setup(r => r.GetByIdAsync(otherId))
            .ReturnsAsync(new User { Id = otherId, Email = "someone-else@test.pt", Name = "Other" });

        var invites = await svc.GetPendingInvitesForUserAsync(otherId);

        Assert.Empty(invites);
    }

    [Fact]
    public async Task CancelInvite_OnlyInviterCanCancel()
    {
        var (svc, db, app) = Setup();
        var invite = await svc.CreateInviteAsync(app.Id, app.TenantId, new CreateCoTenantInviteDto("co@test.pt"), null);

        var otherUser = Guid.NewGuid();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            svc.CancelInviteAsync(invite.Id, otherUser));

        var row = await db.ApplicationCoTenantInvites.FirstAsync(i => i.Id == invite.Id);
        Assert.Equal(CoTenantInviteStatus.Pending, row.Status);
    }
}
