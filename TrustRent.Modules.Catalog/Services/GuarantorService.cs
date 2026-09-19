using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Shared.Security;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Mappers;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Shared.Communications;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Catalog.Services;

public class GuarantorService : IGuarantorService
{
    private readonly CatalogDbContext _context;
    private readonly IUserRepository _userRepository;
    private readonly IUserService _userService;
    private readonly INotificationService _notificationService;
    private readonly ICommunicationContentService _communicationContentService;
    private readonly IEmailService _emailService;
    private readonly IConfiguration _configuration;

    private const int InviteValidityDays = 7;

    public GuarantorService(
        CatalogDbContext context,
        IUserRepository userRepository,
        IUserService userService,
        INotificationService notificationService,
        ICommunicationContentService communicationContentService,
        IEmailService emailService,
        IConfiguration configuration)
    {
        _context = context;
        _userRepository = userRepository;
        _userService = userService;
        _notificationService = notificationService;
        _communicationContentService = communicationContentService;
        _emailService = emailService;
        _configuration = configuration;
    }

    // ===== Senhorio =====

    public async Task<ApplicationDto> RequestGuarantorAsync(Guid applicationId, Guid landlordId, RequestGuarantorDto dto)
    {
        var application = await LoadApplicationFullAsync(applicationId);
        var property = application.Property!;

        EnsureLandlord(property, landlordId);
        EnsureGuarantorAllowed(property);

        // Requisito obrigatório só pode ser imposto após a validação de rendimentos
        // e antes da aprovação da candidatura.
        if (application.GuarantorRequirementStatus != GuarantorRequirementStatus.NotRequested)
            throw new InvalidOperationException("Já existe um requisito de fiador para esta candidatura.");
        if (application.Status is not (ApplicationStatus.IncomeValidationRequested or ApplicationStatus.InterestConfirmed))
            throw new InvalidOperationException("Só é possível pedir fiador após a validação de rendimentos e antes da aprovação da candidatura.");

        // Guarda o estado anterior para restaurar na dispensa.
        application.PreGuarantorRequestStatus = (int)application.Status;
        application.IsGuarantorRequired = true;
        application.GuarantorRequestedAt = DateTime.UtcNow;
        application.GuarantorRequestNote = string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note.Trim();
        application.GuarantorRequirementStatus = GuarantorRequirementStatus.Requested;
        application.GuarantorRequirementResponse = GuarantorRequirementResponse.Pending;
        application.GuarantorRequirementRespondedAt = null;
        application.Status = ApplicationStatus.GuarantorRequested;

        AddHistory(application.Id, landlordId, "GuarantorRequested",
            application.GuarantorRequestNote ?? "Senhorio solicitou fiador.");

        await _context.SaveChangesAsync();

        await _notificationService.SendNotificationAsync(
            application.TenantId, "guarantor_requested",
            $"O senhorio solicitou fiador para '{property.Title}'.", application.Id);
        if (application.CoTenantUserId.HasValue)
            await _notificationService.SendNotificationAsync(
                application.CoTenantUserId.Value, "guarantor_requested",
                $"O senhorio solicitou fiador para '{property.Title}'.", application.Id);

        return application.ToDto(property.LandlordId);
    }

    public async Task<ApplicationDto> WaiveGuarantorAsync(Guid applicationId, Guid landlordId, WaiveGuarantorDto dto)
    {
        var application = await LoadApplicationFullAsync(applicationId);
        var property = application.Property!;
        EnsureLandlord(property, landlordId);

        if (string.IsNullOrWhiteSpace(dto.Reason))
            throw new ArgumentException("É obrigatório indicar a razão da dispensa.");

        // Restaura o estado anterior ao pedido obrigatório (default InterestConfirmed).
        application.Status = (ApplicationStatus)(application.PreGuarantorRequestStatus
            ?? (int)ApplicationStatus.InterestConfirmed);
        application.IsGuarantorRequired = false;
        application.GuarantorRequirementStatus = GuarantorRequirementStatus.Waived;
        application.GuarantorRequestNote = dto.Reason.Trim();
        // Limpa o marcador do pedido obrigatório e a resposta pendente: uma futura
        // invitação voluntária do inquilino não pode ser bloqueada por este estado.
        application.PreGuarantorRequestStatus = null;
        application.GuarantorRequirementResponse = GuarantorRequirementResponse.Pending;
        application.GuarantorRequirementRespondedAt = null;

        AddHistory(application.Id, landlordId, "GuarantorWaived", dto.Reason.Trim());
        await _context.SaveChangesAsync();

        await _notificationService.SendNotificationAsync(
            application.TenantId, "guarantor_waived",
            "O senhorio dispensou a obrigatoriedade de fiador.", application.Id);

        return application.ToDto(property.LandlordId);
    }

    // ===== Inquilino responde ao requisito obrigatório =====

    private async Task<ApplicationDto> RespondToGuarantorRequirementAsync(
        Guid applicationId, Guid tenantUserId, GuarantorRequirementResponse response, string historyAction, string notificationMessage)
    {
        var application = await LoadApplicationFullAsync(applicationId);
        var property = application.Property!;

        if (!IsTenantSide(application, tenantUserId))
            throw new UnauthorizedAccessException("Só o candidato (ou co-candidato) pode responder ao requisito de fiador.");

        if (!application.IsGuarantorRequired)
            throw new InvalidOperationException("Não existe nenhum requisito de fiador para esta candidatura.");
        if (application.GuarantorRequirementStatus != GuarantorRequirementStatus.Requested)
            throw new InvalidOperationException("O requisito de fiador já não está pendente.");
        if (application.GuarantorRequirementResponse != GuarantorRequirementResponse.Pending)
            throw new InvalidOperationException("Já respondeste a este requisito de fiador.");

        application.GuarantorRequirementResponse = response;
        application.GuarantorRequirementRespondedAt = DateTime.UtcNow;

        AddHistory(application.Id, tenantUserId, historyAction, notificationMessage);
        await _context.SaveChangesAsync();

        await _notificationService.SendNotificationAsync(
            property.LandlordId, "guarantor_requirement_responded", notificationMessage, application.Id);

        return application.ToDto(property.LandlordId);
    }

    public Task<ApplicationDto> AcceptGuarantorRequirementAsync(Guid applicationId, Guid tenantUserId)
        => RespondToGuarantorRequirementAsync(
            applicationId, tenantUserId,
            GuarantorRequirementResponse.Accepted,
            "GuarantorRequirementAccepted",
            "O inquilino aceitou o requisito de fiador.");

    public Task<ApplicationDto> RefuseGuarantorRequirementAsync(Guid applicationId, Guid tenantUserId)
        => RespondToGuarantorRequirementAsync(
            applicationId, tenantUserId,
            GuarantorRequirementResponse.Refused,
            "GuarantorRequirementRefused",
            "O inquilino recusou o requisito de fiador — pode dispensar o fiador ou rejeitar a candidatura.");

    // ===== Candidato convida =====

    public async Task<GuarantorSummaryDto> InviteGuarantorAsync(Guid applicationId, Guid invitingUserId, CreateGuarantorInviteDto dto, string? sourceIp)
    {
        var application = await LoadApplicationFullAsync(applicationId);
        var property = application.Property!;

        EnsureGuarantorAllowed(property);
        if (!IsTenantSide(application, invitingUserId))
            throw new UnauthorizedAccessException("Só o candidato (ou co-candidato) pode convidar um fiador.");

        // Requisito obrigatório (imposto pelo senhorio) ainda sem resposta do inquilino:
        // o candidato tem de aceitar/recusar o requisito antes de convidar. Invitações
        // voluntárias (PreGuarantorRequestStatus nulo) não são afetadas, e após resposta
        // (Accepted/Refused) a invitação volta a funcionar.
        if (application.PreGuarantorRequestStatus.HasValue
            && application.GuarantorRequirementStatus == GuarantorRequirementStatus.Requested
            && application.GuarantorRequirementResponse == GuarantorRequirementResponse.Pending)
            throw new InvalidOperationException("Confirma primeiro o requisito de fiador.");

        var email = (dto.Email ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            throw new ArgumentException("Email do fiador inválido.");

        // Não convida tenant/cotenant/landlord
        var inviter = await _userRepository.GetByIdAsync(invitingUserId)
            ?? throw new InvalidOperationException("Utilizador não encontrado.");
        var landlord = await _userRepository.GetByIdAsync(property.LandlordId);
        if (string.Equals(inviter.Email, email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Não te podes convidar a ti próprio como fiador.");
        if (landlord != null && string.Equals(landlord.Email, email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Não podes convidar o senhorio como fiador.");

        if (application.CoTenantUserId.HasValue)
        {
            var coTenant = await _userRepository.GetByIdAsync(application.CoTenantUserId.Value);
            if (coTenant != null && string.Equals(coTenant.Email, email, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Não podes convidar o co-candidato como fiador.");
        }

        // Não pode haver fiador ativo: um convite pendente bloqueia sempre; um
        // convite aceite só bloqueia enquanto o requisito não tiver sido rejeitado
        // (um fiador rejeitado não é ativo — o candidato pode convidar outro).
        if (application.Guarantors.Any(g => g.InviteStatus == GuarantorInviteStatus.Pending
                || (g.InviteStatus == GuarantorInviteStatus.Accepted
                    && application.GuarantorRequirementStatus != GuarantorRequirementStatus.Rejected)))
            throw new InvalidOperationException("Já existe um fiador ativo para esta candidatura.");

        var existingUser = await _userRepository.GetByEmailAsync(email);

        var rawToken = GenerateGuestToken();
        var guarantor = new Guarantor
        {
            Id = Guid.NewGuid(),
            ApplicationId = applicationId,
            UserId = existingUser?.Id,
            GuestEmail = email,
            GuestEmailBlindIndex = EncryptionHelperV2.ComputeBlindIndex(EncryptionHelperV2.NormalizeEmail(email)),
            GuestAccessToken = HashToken(rawToken),
            GuestTokenIssuedAt = DateTime.UtcNow,
            CreatedFromIp = IpHashHelper.Hash(sourceIp),
            InvitedByUserId = invitingUserId,
            InviteStatus = GuarantorInviteStatus.Pending,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(InviteValidityDays)
        };
        _context.Guarantors.Add(guarantor);

        application.GuarantorRequirementStatus = GuarantorRequirementStatus.Requested;
        application.IsGuarantorRequired = true;

        AddHistory(applicationId, invitingUserId, "GuarantorInvited", $"Fiador convidado: {MaskEmail(email)}");
        await _context.SaveChangesAsync();

        if (existingUser != null)
        {
            await _notificationService.SendNotificationAsync(
                existingUser.Id, "guarantor_invite",
                $"{inviter.Name} convidou-te para seres fiador de uma candidatura.", applicationId);
        }

        var guestUrl = BuildGuestUrl(rawToken);

        // Contexto do convite: o fiador deve perceber o que está a aceitar antes
        // de clicar. Renda é contexto do imóvel (permitido); sem dados financeiros
        // do próprio candidato.
        var tenant = await _userRepository.GetByIdAsync(application.TenantId);
        var tenantNames = new List<string>();
        if (!string.IsNullOrWhiteSpace(tenant?.Name)) tenantNames.Add(tenant.Name);
        if (application.CoTenantUserId.HasValue)
        {
            var coTenant = await _userRepository.GetByIdAsync(application.CoTenantUserId.Value);
            if (!string.IsNullOrWhiteSpace(coTenant?.Name)) tenantNames.Add(coTenant.Name);
        }

        // PreGuarantorRequestStatus só é preenchido quando o requisito foi imposto
        // pelo SENHORIO; um convite voluntário do candidato deixa-o nulo.
        var requestedByLandlord = application.PreGuarantorRequestStatus.HasValue;
        var inviteReason = requestedByLandlord
            ? "O senhorio exigiu um fiador para esta candidatura — o teu contributo é obrigatório para prosseguir com o arrendamento."
            : "O candidato indicou-te como fiador por opção própria, sem que o senhorio o exigisse.";

        var inviteTemplate = await _communicationContentService.RenderEmailTemplateAsync(
            CommunicationEmailTemplateKeys.ApplicationGuarantorInvite,
            new Dictionary<string, string?>
            {
                ["InviterName"] = inviter.Name,
                ["PropertyTitle"] = property.Title,
                ["GuestAccessUrl"] = guestUrl,
                ["ApplicationStatusLabel"] = ApplicationService.DescribeApplicationStatus(application.Status),
                ["LandlordName"] = landlord?.Name,
                ["TenantNames"] = string.Join(" e ", tenantNames),
                ["PropertyMunicipality"] = string.IsNullOrWhiteSpace(property.Municipality) ? null : property.Municipality,
                ["MonthlyRent"] = property.Price.ToString("C2", CultureInfo.GetCultureInfo("pt-PT")),
                ["InviteReason"] = inviteReason,
                ["GuarantorDataDisclosure"] =
                    "Ao aceitares o convite, terás de partilhar a tua identificação, um comprovativo de morada e documentos de rendimento para validação."
            });

        await _emailService.SendEmailAsync(email, inviteTemplate.Subject, inviteTemplate.BodyHtml);

        return await BuildSummaryAsync(guarantor);
    }

    public async Task<GuarantorSummaryDto> GetByGuestTokenAsync(string token)
    {
        var guarantor = await LoadGuarantorByTokenAsync(token);
        guarantor.GuestTokenLastUsedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        return await BuildSummaryAsync(guarantor);
    }

    public async Task<GuarantorSummaryDto> GetByIdForUserAsync(Guid guarantorId, Guid userId)
    {
        var guarantor = await LoadGuarantorAsync(guarantorId);
        if (!guarantor.UserId.HasValue || guarantor.UserId.Value != userId)
            throw new UnauthorizedAccessException("Este convite de fiador não pertence ao utilizador atual.");

        return await BuildSummaryAsync(guarantor);
    }

    public async Task<GuarantorSummaryDto> AcceptInviteByTokenAsync(string token)
    {
        var guarantor = await LoadGuarantorByTokenAsync(token);
        EnsurePending(guarantor);

        guarantor.InviteStatus = GuarantorInviteStatus.Accepted;
        guarantor.RespondedAt = DateTime.UtcNow;
        guarantor.GuestTokenLastUsedAt = DateTime.UtcNow;

        var app = guarantor.Application!;
        app.GuarantorId = guarantor.Id;
        app.GuarantorRequirementStatus = GuarantorRequirementStatus.Submitted;

        AddHistory(app.Id, app.TenantId, "GuarantorAccepted", "Fiador convidado aceitou o convite por token.");
        await _context.SaveChangesAsync();

        await _notificationService.SendNotificationAsync(app.TenantId,
            "guarantor_accepted", "O fiador aceitou o convite.", app.Id);

        return await BuildSummaryAsync(guarantor);
    }

    public async Task<GuarantorSummaryDto> DeclineInviteByTokenAsync(string token, GuarantorDecisionDto dto)
    {
        var guarantor = await LoadGuarantorByTokenAsync(token);
        EnsurePending(guarantor);

        guarantor.InviteStatus = GuarantorInviteStatus.Declined;
        guarantor.RespondedAt = DateTime.UtcNow;
        guarantor.GuestTokenLastUsedAt = DateTime.UtcNow;
        guarantor.DeclineReason = string.IsNullOrWhiteSpace(dto.Reason) ? null : dto.Reason.Trim();

        AddHistory(guarantor.ApplicationId, guarantor.Application!.TenantId, "GuarantorDeclined",
            guarantor.DeclineReason ?? "Fiador convidado recusou por token.");
        await _context.SaveChangesAsync();

        await _notificationService.SendNotificationAsync(guarantor.Application!.TenantId,
            "guarantor_declined", "O fiador recusou o convite.", guarantor.ApplicationId);

        return await BuildSummaryAsync(guarantor);
    }

    public async Task<GuarantorSummaryDto> AcceptInviteAsync(Guid guarantorId, Guid acceptingUserId)
    {
        var guarantor = await LoadGuarantorAsync(guarantorId);
        EnsureRecipient(guarantor, acceptingUserId);
        EnsurePending(guarantor);

        guarantor.InviteStatus = GuarantorInviteStatus.Accepted;
        guarantor.RespondedAt = DateTime.UtcNow;

        var app = guarantor.Application!;
        app.GuarantorId = guarantor.Id;
        app.GuarantorRequirementStatus = GuarantorRequirementStatus.Submitted;

        AddHistory(app.Id, acceptingUserId, "GuarantorAccepted", "Fiador aceitou o convite.");
        await _context.SaveChangesAsync();

        await _notificationService.SendNotificationAsync(app.TenantId,
            "guarantor_accepted", "O fiador aceitou o convite.", app.Id);

        return await BuildSummaryAsync(guarantor);
    }

    public async Task<GuarantorSummaryDto> DeclineInviteAsync(Guid guarantorId, Guid decliningUserId, GuarantorDecisionDto dto)
    {
        var guarantor = await LoadGuarantorAsync(guarantorId);
        EnsureRecipient(guarantor, decliningUserId);
        EnsurePending(guarantor);

        guarantor.InviteStatus = GuarantorInviteStatus.Declined;
        guarantor.RespondedAt = DateTime.UtcNow;
        guarantor.DeclineReason = string.IsNullOrWhiteSpace(dto.Reason) ? null : dto.Reason.Trim();

        AddHistory(guarantor.ApplicationId, decliningUserId, "GuarantorDeclined",
            guarantor.DeclineReason ?? "Fiador recusou.");
        await _context.SaveChangesAsync();

        await _notificationService.SendNotificationAsync(guarantor.Application!.TenantId,
            "guarantor_declined", "O fiador recusou o convite.", guarantor.ApplicationId);

        return await BuildSummaryAsync(guarantor);
    }

    // ===== Submissão de dados pelo fiador =====

    public async Task<GuarantorSummaryDto> SubmitDataAsync(Guid guarantorId, Guid submittingUserId, SubmitGuarantorDataDto dto)
    {
        var guarantor = await LoadGuarantorAsync(guarantorId);
        if (guarantor.UserId != submittingUserId)
            throw new UnauthorizedAccessException("Só o próprio fiador pode submeter os dados.");

        return await SubmitDataCoreAsync(guarantor, submittingUserId, dto);
    }

    public async Task<GuarantorSummaryDto> SubmitDataByTokenAsync(string token, SubmitGuarantorDataDto dto)
    {
        var guarantor = await LoadGuarantorByTokenAsync(token);
        guarantor.GuestTokenLastUsedAt = DateTime.UtcNow;
        return await SubmitDataCoreAsync(guarantor, guarantor.Application!.TenantId, dto);
    }

    private async Task<GuarantorSummaryDto> SubmitDataCoreAsync(Guarantor guarantor, Guid actorId, SubmitGuarantorDataDto dto)
    {
        if (guarantor.InviteStatus != GuarantorInviteStatus.Accepted)
            throw new InvalidOperationException("Convite tem de ser aceite antes de submeter dados.");

        if (!string.IsNullOrWhiteSpace(dto.FullName)) guarantor.GuestName = dto.FullName.Trim();
        if (!string.IsNullOrWhiteSpace(dto.PhoneNumber)) guarantor.GuestPhoneNumber = dto.PhoneNumber.Trim();
        if (!string.IsNullOrWhiteSpace(dto.Address)) guarantor.GuestAddress = dto.Address.Trim();
        if (!string.IsNullOrWhiteSpace(dto.PostalCode)) guarantor.GuestPostalCode = dto.PostalCode.Trim();

        // KYC simulado (em produção: comparar CC + selfie)
        if (dto.SimulateIdentityMatch)
        {
            guarantor.IsIdentityVerified = true;
            guarantor.IdentityVerifiedAt = DateTime.UtcNow;
            guarantor.IdentityMatchEvidenceHash = Guid.NewGuid().ToString("N");
        }

        if (dto.SimulateAddressMatch && !string.IsNullOrWhiteSpace(guarantor.GuestAddress))
        {
            guarantor.IsAddressVerified = true;
            guarantor.AddressVerifiedAt = DateTime.UtcNow;
        }

        guarantor.EmploymentType = Enum.TryParse<EmploymentType>(dto.EmploymentType, out var et) ? et : EmploymentType.Employee;
        guarantor.IncomeValidationMethod = Enum.TryParse<IncomeValidationMethod>(dto.IncomeValidationMethod, out var im) ? im : IncomeValidationMethod.Payslips;
        guarantor.PayslipsProvidedCount = dto.PayslipsProvidedCount;
        guarantor.EmployerName = dto.EmployerName;
        guarantor.EmployerNif = dto.EmployerNif;
        guarantor.EmploymentStartDate = dto.EmploymentStartDate;

        // Atribuir faixa salarial simulada (primeira ativa)
        var range = await _context.SalaryRanges
            .Where(r => r.IsActive)
            .OrderBy(r => r.DisplayOrder)
            .FirstOrDefaultAsync();
        if (range != null)
        {
            guarantor.IncomeRangeId = range.Id;
            guarantor.IncomeValidatedAt = DateTime.UtcNow;
        }

        var app = guarantor.Application!;
        app.GuarantorRequirementStatus = GuarantorRequirementStatus.LandlordReviewing;
        app.Status = ApplicationStatus.GuarantorReview;

        AddHistory(app.Id, actorId, "GuarantorSubmitted",
            "Fiador submeteu KYC + dados de rendimento.");
        await _context.SaveChangesAsync();

        await _notificationService.SendNotificationAsync(app.Property!.LandlordId,
            "guarantor_submitted",
            "O fiador submeteu os dados para a tua revisão.", app.Id);

        return await BuildSummaryAsync(guarantor);
    }

    public async Task<GuarantorSummaryDto> ApproveAsync(Guid guarantorId, Guid landlordId)
    {
        var guarantor = await LoadGuarantorAsync(guarantorId);
        var app = guarantor.Application!;
        EnsureLandlord(app.Property!, landlordId);

        if (guarantor.InviteStatus != GuarantorInviteStatus.Accepted)
            throw new InvalidOperationException("Fiador tem de ter aceitado o convite.");
        if (app.GuarantorRequirementStatus != GuarantorRequirementStatus.LandlordReviewing)
            throw new InvalidOperationException("Fiador ainda não submeteu os dados para revisão.");

        app.GuarantorRequirementStatus = GuarantorRequirementStatus.Approved;
        // Volta à fase de decisão do senhorio para prosseguir o fluxo normal.
        app.Status = ApplicationStatus.InterestConfirmed;

        AddHistory(app.Id, landlordId, "GuarantorApproved", "Fiador aprovado pelo senhorio.");
        await _context.SaveChangesAsync();

        if (guarantor.UserId.HasValue)
        {
            await _notificationService.SendNotificationAsync(guarantor.UserId.Value,
                "guarantor_approved", "Foste aprovado como fiador.", app.Id);
        }
        var approvedTemplate = await _communicationContentService.RenderEmailTemplateAsync(
            CommunicationEmailTemplateKeys.ApplicationGuarantorApproved,
            new Dictionary<string, string?>
            {
                ["GuestAccessUrl"] = null
            });
        await _emailService.SendEmailAsync(guarantor.GuestEmail, approvedTemplate.Subject, approvedTemplate.BodyHtml);
        await _notificationService.SendNotificationAsync(app.TenantId,
            "guarantor_approved", "O fiador foi aprovado pelo senhorio.", app.Id);

        return await BuildSummaryAsync(guarantor);
    }

    public async Task<GuarantorSummaryDto> RejectAsync(Guid guarantorId, Guid landlordId, GuarantorDecisionDto dto)
    {
        var guarantor = await LoadGuarantorAsync(guarantorId);
        var app = guarantor.Application!;
        EnsureLandlord(app.Property!, landlordId);

        if (string.IsNullOrWhiteSpace(dto.Reason))
            throw new ArgumentException("É obrigatório indicar a razão da rejeição.");

        guarantor.RejectionReason = dto.Reason.Trim();
        // Terminal state: a rejected guarantor is no longer an "active" guarantor.
        // Without this, InviteGuarantorAsync's active-guarantor guard would keep
        // blocking a replacement with "Já existe um fiador ativo para esta candidatura."
        guarantor.InviteStatus = GuarantorInviteStatus.Rejected;
        // Revoke the guest token immediately — a rejected guarantor must not keep
        // accessing the guest area. The column is NOT NULL under the UNIQUE index
        // IX_Guarantors_GuestAccessToken, so we store a per-row revocation sentinel
        // (never the empty string, which would collide on the second rejection).
        guarantor.GuestAccessToken = BuildRevokedToken(guarantor.Id);
        app.GuarantorRequirementStatus = GuarantorRequirementStatus.Rejected;
        app.Status = ApplicationStatus.InterestConfirmed;
        app.GuarantorId = null; // candidato terá de propor outro

        AddHistory(app.Id, landlordId, "GuarantorRejected", dto.Reason.Trim());
        await _context.SaveChangesAsync();

        if (guarantor.UserId.HasValue)
        {
            await _notificationService.SendNotificationAsync(guarantor.UserId.Value,
                "guarantor_rejected", "Foste rejeitado como fiador.", app.Id);
        }
        var rejectedTemplate = await _communicationContentService.RenderEmailTemplateAsync(
            CommunicationEmailTemplateKeys.ApplicationGuarantorRejected,
            new Dictionary<string, string?>
            {
                ["GuestAccessUrl"] = null
            });
        await _emailService.SendEmailAsync(guarantor.GuestEmail, rejectedTemplate.Subject, rejectedTemplate.BodyHtml);
        await _notificationService.SendNotificationAsync(app.TenantId,
            "guarantor_rejected", "O senhorio rejeitou o fiador proposto.", app.Id);

        return await BuildSummaryAsync(guarantor);
    }

    // ===== Queries =====

    public async Task<IEnumerable<GuarantorSummaryDto>> GetForApplicationAsync(Guid applicationId, Guid requesterId)
    {
        var application = await LoadApplicationFullAsync(applicationId);
        var property = application.Property!;

        var isParticipant = IsTenantSide(application, requesterId)
                            || property.LandlordId == requesterId
                            || application.Guarantors.Any(g => g.UserId.HasValue && g.UserId.Value == requesterId);
        if (!isParticipant)
            throw new UnauthorizedAccessException("Sem permissão para ver fiadores desta candidatura.");

        var list = new List<GuarantorSummaryDto>();
        foreach (var g in application.Guarantors.OrderByDescending(g => g.CreatedAt))
            list.Add(await BuildSummaryAsync(g));
        return list;
    }

    public async Task<IEnumerable<GuarantorSummaryDto>> GetPendingInvitesForUserAsync(Guid userId)
    {
        var invites = await _context.Guarantors
            .Include(g => g.Application).ThenInclude(a => a!.Property)
            .Include(g => g.IncomeRange)
            .Where(g => g.UserId == userId
                        && g.InviteStatus == GuarantorInviteStatus.Pending
                        && g.ExpiresAt > DateTime.UtcNow)
            .ToListAsync();

        var list = new List<GuarantorSummaryDto>();
        foreach (var g in invites) list.Add(await BuildSummaryAsync(g));
        return list;
    }

    // ===== Helpers =====

    private async Task<Application> LoadApplicationFullAsync(Guid applicationId)
        => await _context.Applications
            .Include(a => a.Property)
            .Include(a => a.Guarantors).ThenInclude(g => g.IncomeRange)
            .FirstOrDefaultAsync(a => a.Id == applicationId)
           ?? throw new KeyNotFoundException("Candidatura não encontrada.");

    private async Task<Guarantor> LoadGuarantorAsync(Guid guarantorId)
        => await _context.Guarantors
            .Include(g => g.Application).ThenInclude(a => a!.Property)
            .Include(g => g.IncomeRange)
            .FirstOrDefaultAsync(g => g.Id == guarantorId)
           ?? throw new KeyNotFoundException("Fiador não encontrado.");

    private async Task<Guarantor> LoadGuarantorByTokenAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new UnauthorizedAccessException("Token inválido.");

        var hashedToken = HashToken(token);

        return await _context.Guarantors
            .Include(g => g.Application).ThenInclude(a => a!.Property)
            .Include(g => g.IncomeRange)
            .FirstOrDefaultAsync(g => g.GuestAccessToken == hashedToken)
           ?? throw new UnauthorizedAccessException("Token inválido.");
    }

    private static void EnsureLandlord(Property property, Guid landlordId)
    {
        if (property.LandlordId != landlordId)
            throw new UnauthorizedAccessException("Só o senhorio do imóvel pode executar esta operação.");
    }

    private static void EnsureGuarantorAllowed(Property property)
    {
        if (!property.HasOfficialContract)
            throw new InvalidOperationException("Só é possível exigir fiador em imóveis com contrato oficial.");
    }

    private static void EnsurePending(Guarantor guarantor)
    {
        if (guarantor.InviteStatus != GuarantorInviteStatus.Pending)
            throw new InvalidOperationException("Convite já não está pendente.");
        if (guarantor.ExpiresAt <= DateTime.UtcNow)
            throw new InvalidOperationException("Este convite expirou.");
    }

    private static void EnsureRecipient(Guarantor guarantor, Guid userId)
    {
        if (!guarantor.UserId.HasValue || guarantor.UserId.Value != userId)
            throw new UnauthorizedAccessException("Este convite não é para ti.");
    }

    private static bool IsTenantSide(Application app, Guid userId)
        => app.TenantId == userId || (app.CoTenantUserId.HasValue && app.CoTenantUserId.Value == userId);

    private void AddHistory(Guid applicationId, Guid actorId, string action, string? message)
    {
        _context.ApplicationHistories.Add(new ApplicationHistory
        {
            Id = Guid.NewGuid(),
            ApplicationId = applicationId,
            ActorId = actorId,
            Action = action,
            Message = message
        });
    }

    private async Task<GuarantorSummaryDto> BuildSummaryAsync(Guarantor guarantor)
    {
        var profile = guarantor.UserId.HasValue
            ? await _userService.GetPublicProfileAsync(guarantor.UserId.Value, guarantor.UserId.Value)
            : null;
        var app = guarantor.Application;
        var property = app?.Property;

        // Contexto da candidatura para a página de convidado. Só o nome é usado;
        // GetPublicProfileAsync expõe o nome a qualquer visualizador.
        string? tenantName = null;
        string? coTenantName = null;
        string? landlordName = null;
        if (app is not null)
        {
            var viewerId = guarantor.UserId ?? Guid.Empty;
            var tenantProfile = await _userService.GetPublicProfileAsync(app.TenantId, viewerId);
            tenantName = tenantProfile?.Name;
            if (app.CoTenantUserId.HasValue)
            {
                var coTenantProfile = await _userService.GetPublicProfileAsync(app.CoTenantUserId.Value, viewerId);
                coTenantName = coTenantProfile?.Name;
            }
            if (property is not null)
            {
                var landlordProfile = await _userService.GetPublicProfileAsync(property.LandlordId, viewerId);
                landlordName = landlordProfile?.Name;
            }
        }

        var tenantNames = new List<string>();
        if (!string.IsNullOrWhiteSpace(tenantName)) tenantNames.Add(tenantName);
        if (!string.IsNullOrWhiteSpace(coTenantName)) tenantNames.Add(coTenantName);

        return new GuarantorSummaryDto
        {
            Id = guarantor.Id,
            ApplicationId = guarantor.ApplicationId,
            UserId = guarantor.UserId,
            UserName = guarantor.GuestName ?? profile?.Name ?? "Fiador",
            UserAvatarUrl = profile?.ProfilePictureUrl,
            GuestEmail = guarantor.GuestEmail,
            GuestEmailMasked = MaskEmail(guarantor.GuestEmail),
            GuestName = guarantor.GuestName,
            GuestPhoneNumber = guarantor.GuestPhoneNumber,
            GuestAddress = guarantor.GuestAddress,
            GuestPostalCode = guarantor.GuestPostalCode,
            GuestAccessUrl = null,
            PropertyTitle = property?.Title,
            PropertyAddress = FormatAddress(property),
            MonthlyRent = property?.Price,
            TenantNames = tenantNames.ToArray(),
            LandlordName = landlordName,
            ApplicationStatusLabel = app is null ? null : ApplicationService.DescribeApplicationStatus(app.Status),
            DurationMonths = app?.DurationMonths ?? 0,
            PropertyMunicipality = string.IsNullOrWhiteSpace(property?.Municipality) ? null : property.Municipality,
            RequestedByLandlord = app?.PreGuarantorRequestStatus.HasValue == true,
            InviteStatus = guarantor.InviteStatus.ToString(),
            RequirementStatus = app?.GuarantorRequirementStatus.ToString() ?? "NotRequested",
            CreatedAt = guarantor.CreatedAt,
            ExpiresAt = guarantor.ExpiresAt,
            RespondedAt = guarantor.RespondedAt,
            IsIdentityVerified = guarantor.IsIdentityVerified,
            IdentityVerifiedAt = guarantor.IdentityVerifiedAt,
            IsAddressVerified = guarantor.IsAddressVerified,
            AddressVerifiedAt = guarantor.AddressVerifiedAt,
            IncomeRangeCode = guarantor.IncomeRange?.Code,
            IncomeRangeLabel = guarantor.IncomeRange?.Label,
            IncomeValidatedAt = guarantor.IncomeValidatedAt,
            EmploymentType = guarantor.EmploymentType?.ToString(),
            IncomeValidationMethod = guarantor.IncomeValidationMethod?.ToString(),
            PayslipsProvidedCount = guarantor.PayslipsProvidedCount,
            EmployerName = guarantor.EmployerName,
            EmployerNifMasked = MaskNif(guarantor.EmployerNif),
            EmploymentStartDate = guarantor.EmploymentStartDate,
            LandlordRequestNote = guarantor.LandlordRequestNote,
            RejectionReason = guarantor.RejectionReason
        };
    }

    private static string? MaskNif(string? nif)
    {
        if (string.IsNullOrWhiteSpace(nif)) return null;
        return nif.Length <= 3 ? nif : new string('*', nif.Length - 3) + nif[^3..];
    }

    private static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 1) return email;
        var local = email[..at];
        return $"{local[..Math.Min(2, local.Length)]}{new string('*', Math.Max(2, local.Length - 2))}{email[at..]}";
    }

    private string BuildGuestUrl(string token)
    {
        var frontendBaseUrl = _configuration["Frontend:BaseUrl"]
            ?? _configuration["App:FrontendBaseUrl"]
            ?? "http://localhost:5173";
        return $"{frontendBaseUrl.TrimEnd('/')}/guarantor/guest/{token}";
    }

    private static string GenerateGuestToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string HashToken(string rawToken)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))).ToLowerInvariant();
    }

    /// <summary>
    /// Per-row guest-token revocation sentinel. catalog.Guarantors.GuestAccessToken
    /// is VARCHAR(128) NOT NULL under the UNIQUE index IX_Guarantors_GuestAccessToken,
    /// so a bare empty string would collide on the second revocation in the DB's
    /// lifetime (SaveChanges would throw on the unique index). A SHA-256 hex
    /// sentinel is:
    ///  - per-row unique: the preimage embeds the row's Guid (N = 32 hex chars),
    ///    so two rows always produce different sentinels and re-runs are idempotent;
    ///  - unmatchable by a real lookup: GetByGuestTokenAsync compares the stored
    ///    value against SHA-256 of a raw guest token (a base64url string from
    ///    GenerateGuestToken). Matching a sentinel would require a SHA-256 preimage
    ///    of "{id:N}::revoked" — computationally infeasible — and no generated token
    ///    (base64url charset) has that preimage either.
    /// </summary>
    internal static string BuildRevokedToken(Guid guarantorId)
        => HashToken($"{guarantorId:N}::revoked");

    private static string? FormatAddress(Property? property)
    {
        if (property == null) return null;
        var parts = new[] { property.Street, property.DoorNumber, property.Parish, property.Municipality }
            .Where(p => !string.IsNullOrWhiteSpace(p));
        return string.Join(", ", parts);
    }

    private static string BuildInviteEmail(string inviterName, string propertyTitle, string guestUrl)
                => $"""
                     <p style="margin:0 0 16px;font-size:16px;line-height:1.7;color:#334155">{WebUtility.HtmlEncode(inviterName)} indicou-te como fiador para a candidatura ao imóvel <strong>{WebUtility.HtmlEncode(propertyTitle)}</strong>.</p>
                     {BuildAccentPanel("Próximo passo", "Acede de forma segura, confirma os dados da candidatura e submete a tua informação e documentos.")}
                     {BuildActionButton(guestUrl, "Abrir convite")}
                     {BuildFallbackLink(guestUrl)}
                     """;

    private static string BuildStatusEmail(string title, string message, string guestUrl)
                => $"""
                     <p style="margin:0 0 10px;font-size:12px;line-height:1.4;letter-spacing:1.8px;text-transform:uppercase;font-weight:700;color:#a65710">{WebUtility.HtmlEncode(title)}</p>
                     <p style="margin:0 0 16px;font-size:16px;line-height:1.7;color:#334155">{WebUtility.HtmlEncode(message)}</p>
                     {BuildAccentPanel("Área segura", "Podes consultar o estado atualizado através da tua área segura de convidado.")}
                     {BuildActionButton(guestUrl, "Consultar candidatura")}
                     {BuildFallbackLink(guestUrl)}
                     """;

    private static string BuildAccentPanel(string title, string message)
                => $"""
                     <table role="presentation" width="100%" cellspacing="0" cellpadding="0" border="0" style="border-collapse:collapse;margin:0 0 22px;mso-table-lspace:0pt;mso-table-rspace:0pt">
                         <tr>
                             <td style="padding:18px 20px;background-color:#f7f3ee;background-image:linear-gradient(90deg,#fff7ef 0%,#f3fbf9 100%);border:1px solid #e5d6c6;border-radius:20px">
                                 <p style="margin:0 0 8px;font-size:12px;line-height:1.4;letter-spacing:1.6px;text-transform:uppercase;font-weight:700;color:#1e6b66">{WebUtility.HtmlEncode(title)}</p>
                                 <p style="margin:0;font-size:14px;line-height:1.7;color:#475569">{WebUtility.HtmlEncode(message)}</p>
                             </td>
                         </tr>
                     </table>
                     """;

    private static string BuildActionButton(string url, string label)
                => $"""
                     <table role="presentation" cellspacing="0" cellpadding="0" border="0" style="border-collapse:collapse;margin:0 0 20px;mso-table-lspace:0pt;mso-table-rspace:0pt">
                         <tr>
                             <td align="center" bgcolor="#1e6b66" style="border-radius:14px;background-color:#1e6b66;background-image:linear-gradient(135deg,#a65710 0%,#f2a04b 24%,#1e6b66 68%,#41b0a8 100%)">
                                 <a href="{WebUtility.HtmlEncode(url)}" style="display:inline-block;padding:13px 20px;color:#ffffff;text-decoration:none;font-weight:700;font-size:15px;line-height:1.2;border-radius:14px">{WebUtility.HtmlEncode(label)}</a>
                             </td>
                         </tr>
                     </table>
                     """;

    private static string BuildFallbackLink(string url)
                => $"""
                     <p style="margin:0;font-size:12px;line-height:1.6;color:#64748b">Se o botão não funcionar, copia este endereço:<br /><span style="word-break:break-all;color:#334155">{WebUtility.HtmlEncode(url)}</span></p>
                     """;
}
