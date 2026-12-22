using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Mappers;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Shared.Communications;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;
using TrustRent.Shared.Validation;

namespace TrustRent.Modules.Catalog.Services;

public class ApplicationService : IApplicationService
{
    private readonly CatalogDbContext _context;
    private readonly INotificationService _notificationService;
    private readonly ILeasingAccessService _leasingAccess;
    private readonly IUserService _userService;
    private readonly IUserRepository _userRepository;
    private readonly IServiceProvider _serviceProvider;
    private readonly ICommunicationContentService? _communicationContentService;
    private readonly IEmailService? _emailService;
    private readonly IConfiguration? _configuration;
    private readonly ILogger<ApplicationService>? _logger;

    public ApplicationService(CatalogDbContext context, INotificationService notificationService, ILeasingAccessService leasingAccess, IUserService userService, IUserRepository userRepository, IServiceProvider serviceProvider, ICommunicationContentService? communicationContentService = null, IEmailService? emailService = null, IConfiguration? configuration = null, ILogger<ApplicationService>? logger = null)
    {
        _context = context;
        _notificationService = notificationService;
        _leasingAccess = leasingAccess;
        _userService = userService;
        _userRepository = userRepository;
        _serviceProvider = serviceProvider;
        _communicationContentService = communicationContentService;
        _emailService = emailService;
        _configuration = configuration;
        _logger = logger;
    }

    // Serialize the last submission and final selection, including across API instances.
    private Task LockSelectionAsync(Guid propertyId) =>
        _context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(21201, {BitConverter.ToInt32(propertyId.ToByteArray())})");

    public async Task<ApplicationDto> SubmitApplicationAsync(Guid propertyId, Guid tenantId, SubmitApplicationDto dto)
    {
        await using var selection = _context.Database.IsNpgsql() && _context.Database.CurrentTransaction == null
            ? await _context.Database.BeginTransactionAsync() : null;
        if (_context.Database.IsNpgsql()) await LockSelectionAsync(propertyId);
        var property = await _context.Properties
            .Include(p => p.AcceptedPeriodicities)
            .FirstOrDefaultAsync(p => p.Id == propertyId);
        if (property == null) throw new Exception("Property not found");

        await _userService.RequireMarketplaceAsync(tenantId, property.LandlordId);
        if (dto.DurationMonths < 0)
            throw new Exception("Indica uma duração válida para o contrato.");

        int effectiveDurationMonths;
        if (property.LeaseRegime == LeaseRegime.OpenEnded)
        {
            // Contrato de duração indeterminada (sem prazo — CC art. 1094.º n.º 1): sem duração fixa.
            effectiveDurationMonths = 0;
        }
        else
        {
            // CC art. 1094.º n.º 3: na ausência de estipulação de prazo, presume-se celebrado por 5 anos (60 meses).
            effectiveDurationMonths = dto.DurationMonths == 0 ? 60 : dto.DurationMonths;

            // CC art. 1095.º n.º 2: prazo superior a 30 anos (360 meses) reduz-se automaticamente a 30 anos.
            if (effectiveDurationMonths > 360)
                effectiveDurationMonths = 360;
        }

        // NIF obrigatório (DL 160/2006, arts. 2.o-3.o): identificação das partes do contrato e recibos de renda.
        var tenantNif = NifValidator.Normalize(dto.TenantNif);
        if (tenantNif == null)
            throw new Exception("Indica o teu NIF (9 dígitos) — é obrigatório para o contrato de arrendamento e recibos de renda.");
        if (!NifValidator.IsValid(tenantNif))
            throw new Exception("NIF inválido: o dígito de controlo não corresponde. Verifica os 9 dígitos.");

        if (!TemporaryHousing.Supports(property.LeaseRegime, property.NonPermanentReason) || !property.IsPublic || property.ModerationStatus is "flagged" or "rejected" || property.AdditionalOwners > 0 && !property.AuthorityComplete || !property.RentDeclarationId.HasValue || property.IsBlocked || property.IsUnderMaintenance
            || string.IsNullOrWhiteSpace(property.EnergyClass) || string.IsNullOrWhiteSpace(property.EnergyCertificateNumber)
            || !(property.EnergyCertificateExpiryDate >= DateTime.UtcNow.Date))
            throw new Exception("Este imóvel já não está disponível para novas candidaturas.");

        if (property.TenantId.HasValue)
            throw new Exception("Este imóvel já se encontra arrendado e não aceita novas candidaturas.");

        if (await UserAlreadyAppliedToPropertyAsync(propertyId, tenantId))
            throw new InvalidOperationException("Já existe uma candidatura tua para este imóvel.");

        // Validação: o proprietário não se pode candidatar ao seu próprio imóvel
        if (property.LandlordId == tenantId)
            throw new Exception("Não te podes candidatar a um imóvel do qual és proprietário.");

        if (property.LeaseRegime != LeaseRegime.OpenEnded)
        {
            if (property.AdvanceRentMonths >= effectiveDurationMonths)
                throw new InvalidOperationException("A duração deve incluir o primeiro mês e as rendas antecipadas.");

            var acceptedPeriodicities = property.AcceptedPeriodicities
                .Select(periodicity => periodicity.DurationMonths)
                .Distinct()
                .OrderBy(months => months)
                .ToList();

            if (acceptedPeriodicities.Count > 0 && !acceptedPeriodicities.Contains(effectiveDurationMonths))
                throw new Exception($"A duração selecionada não corresponde a uma periodicidade aceite para este imóvel. Opções disponíveis: {string.Join(", ", acceptedPeriodicities)} meses.");

            // Lei do Arrendamento (Art. 1095.º/2 CC): Habitação Permanente requer duração mínima de 1 ano (12 meses)
            if (property.LeaseRegime == LeaseRegime.PermanentHousing && effectiveDurationMonths < 12)
                throw new Exception("Nos termos da Lei do Arrendamento (Art. 1095.º do Código Civil), contratos de Habitação Permanente têm uma duração mínima obrigatória de 1 ano (12 meses).");
        }

        await ValidateInitialCoTenantInviteAsync(property, tenantId, dto.CoTenantEmail);

        var application = new Application
        {
            Id = Guid.NewGuid(),
            PropertyId = propertyId,
            TenantId = tenantId,
            TenantNif = tenantNif,
            Message = dto.Message,
            ShareProfile = false, // Reciprocal access requires separate application grants.
            WantsVisit = dto.WantsVisit,
            DurationMonths = effectiveDurationMonths,
            TenantProposedDates = JsonSerializer.Serialize(dto.SelectedDates),
            Status = ApplicationStatus.Pending
        };

        var history = new ApplicationHistory
        {
            Id = Guid.NewGuid(),
            ApplicationId = application.Id,
            ActorId = tenantId,
            Action = "Criada",
            Message = dto.Message,
            EventData = application.TenantProposedDates
        };

        application.History.Add(history);

        _context.Applications.Add(application);
        await _context.SaveChangesAsync();
        if (selection != null) await selection.CommitAsync();

        // Preenche o NIF do perfil do inquilino quando ainda está vazio (best effort, após gravação durável).
        try
        {
            await _userService.PopulateNifIfEmptyAsync(tenantId, tenantNif);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to populate tenant profile NIF for user {UserId}", tenantId);
        }

        // Convite inicial de co-candidato (opcional)
        if (!string.IsNullOrWhiteSpace(dto.CoTenantEmail))
        {
            var coTenantInviteService = _serviceProvider.GetService(typeof(ICoTenantInviteService)) as ICoTenantInviteService
                ?? throw new InvalidOperationException("Serviço de convite de co-candidato indisponível.");

            await coTenantInviteService.CreateInviteAsync(
                application.Id,
                tenantId,
                new CreateCoTenantInviteDto(dto.CoTenantEmail.Trim()),
                sourceIp: null);
        }

        await TryNotifyLandlordAboutSubmittedApplicationAsync(property, application, tenantId);

        return application.ToDto(property.LandlordId);
    }

    private Task<bool> UserAlreadyAppliedToPropertyAsync(Guid propertyId, Guid userId)
        => _context.Applications.AnyAsync(application =>
            application.PropertyId == propertyId
            && !application.History.Any(h => h.Action == "PropertyReturned")
            && (application.TenantId == userId || application.CoTenantUserId == userId));

    public async Task<IEnumerable<ApplicationDto>> GetApplicationsForPropertyAsync(Guid propertyId, Guid landlordId)
    {
        // Verify the caller is actually the landlord of this property
        var property = await _context.Properties.FindAsync(propertyId);
        if (property == null) throw new KeyNotFoundException("Imóvel não encontrado.");
        if (property.LandlordId != landlordId) throw new UnauthorizedAccessException("Não tem permissão para ver as candidaturas deste imóvel.");

        var review = ApplicationReview.ForOwner(_context, landlordId);
        var rows = await _context.Applications
            .Include(a => a.History)
            .Include(a => a.IncomeRange)
            .Include(a => a.CoTenantIncomeRange)
            .Include(a => a.CoTenantInvites)
            .Include(a => a.Guarantors).ThenInclude(g => g.IncomeRange)
            .Where(a => a.PropertyId == propertyId)
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => new { Application = a, RequiresReview = review.Any(r => r.Id == a.Id) })
            .ToListAsync();
        var apps = rows.Select(row => row.Application).ToList();

        var leases = await _leasingAccess.GetLeasesByApplicationIdsAsync(apps.Select(a => a.Id));
        await ReconcileAwaitingPaymentAsync(apps, leases);

        var tenantIds = apps
            .Select(a => a.TenantId)
            .Distinct()
            .ToList();

        var tenantInfoById = new Dictionary<Guid, (string Name, string? AvatarUrl, int ReviewScore)>();
        foreach (var tenantId in tenantIds)
        {
            var profile = await _userService.GetPublicProfileAsync(tenantId, landlordId);
            tenantInfoById[tenantId] = (
                profile?.Name ?? "Inquilino",
                profile?.ProfilePictureUrl,
                profile?.TrustScore ?? 0
            );
        }

        var dtos = rows.Select(row =>
        {
            var a = row.Application;
            var dto = a.ToDto(landlordId, leases.GetValueOrDefault(a.Id));
            dto.RequiresLandlordReview = row.RequiresReview;
            if (tenantInfoById.TryGetValue(a.TenantId, out var tenantInfo))
            {
                dto.TenantName = tenantInfo.Name;
                dto.TenantAvatarUrl = tenantInfo.AvatarUrl;
                dto.TenantReviewScore = tenantInfo.ReviewScore;
            }

            ApplyCurrentUserRole(dto, landlordId);

            return dto;
        }).ToList();

        await HydrateParticipantProfilesAsync(dtos, landlordId);

        return dtos;
    }

    public async Task<IEnumerable<ApplicationDto>> GetApplicationsForTenantAsync(Guid tenantId)
    {
        var apps = await _context.Applications
            .Include(a => a.History)
            .Include(a => a.IncomeRange)
            .Include(a => a.CoTenantIncomeRange)
            .Include(a => a.CoTenantInvites)
            .Include(a => a.Guarantors).ThenInclude(g => g.IncomeRange)
            .Where(a => a.TenantId == tenantId
                        || a.CoTenantUserId == tenantId
                        || a.Guarantors.Any(g => g.UserId == tenantId && g.InviteStatus == GuarantorInviteStatus.Accepted))
            .OrderByDescending(a => a.CreatedAt)
            .ToListAsync();

        var leases = await _leasingAccess.GetLeasesByApplicationIdsAsync(apps.Select(a => a.Id));
        await ReconcileAwaitingPaymentAsync(apps, leases);

        var propertyIds = apps.Select(a => a.PropertyId).Distinct().ToList();
        var properties = await _context.Properties
            .Where(p => propertyIds.Contains(p.Id))
            .Select(p => new
            {
                p.Id,
                p.LandlordId,
                p.Title,
                MainImageUrl = p.Images.Where(i => i.IsMain).Select(i => i.Url).FirstOrDefault()
                    ?? p.Images.Select(i => i.Url).FirstOrDefault()
            })
            .ToDictionaryAsync(p => p.Id);

        var landlordIds = properties.Values
            .Select(p => p.LandlordId)
            .Distinct()
            .ToList();

        var landlordNames = new Dictionary<Guid, string>();
        foreach (var landlordId in landlordIds)
        {
            var profile = await _userService.GetPublicProfileAsync(landlordId, tenantId);
            landlordNames[landlordId] = profile?.Name ?? "Senhorio";
        }

        var applicationDtos = apps.Select(a =>
        {
            var dto = a.ToDto(properties.GetValueOrDefault(a.PropertyId)?.LandlordId ?? Guid.Empty, leases.GetValueOrDefault(a.Id));
            ApplyCurrentUserRole(dto, tenantId);

            if (properties.TryGetValue(a.PropertyId, out var propertyInfo))
            {
                dto.PropertyTitle = propertyInfo.Title;
                dto.PropertyImageUrl = propertyInfo.MainImageUrl;
                dto.LandlordName = landlordNames.GetValueOrDefault(propertyInfo.LandlordId, "Senhorio");
            }

            return dto;
        }).ToList();

        await HydrateParticipantProfilesAsync(applicationDtos, tenantId);

        return applicationDtos;
    }

    public async Task<ApplicationDto?> GetApplicationByIdAsync(Guid applicationId, Guid userId)
    {
        var application = await _context.Applications
            .Include(a => a.History)
            .Include(a => a.IncomeRange)
            .Include(a => a.CoTenantIncomeRange)
            .Include(a => a.CoTenantInvites)
            .Include(a => a.Guarantors).ThenInclude(g => g.IncomeRange)
            .FirstOrDefaultAsync(a => a.Id == applicationId);

        if (application == null) return null;

        var property = await _context.Properties.FindAsync(application.PropertyId);
        var landlordId = property?.LandlordId ?? Guid.Empty;

        // Autorização alargada: candidato principal, co-candidato, fiador aceite ou senhorio
        var isParticipant = application.TenantId == userId
                            || (application.CoTenantUserId.HasValue && application.CoTenantUserId.Value == userId)
                            || landlordId == userId
                            || application.Guarantors.Any(g => g.UserId.HasValue && g.UserId.Value == userId && g.InviteStatus == GuarantorInviteStatus.Accepted);
        if (!isParticipant)
            throw new UnauthorizedAccessException("Não tem permissão para ver esta candidatura.");

        // Load lease data from Leasing module
        var leaseDto = await _leasingAccess.GetLeaseByApplicationIdAsync(applicationId);

        // Reconciliação automática: se o lease já está Active mas a candidatura ficou presa em AwaitingPayment
        if (application.Status == ApplicationStatus.AwaitingPayment &&
            leaseDto != null &&
            leaseDto.Status == LeaseStatus.Active.ToString())
        {
            application.Status = ApplicationStatus.LeaseActive;
            application.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
        }

        var dto = application.ToDto(landlordId, leaseDto);
        ApplyCurrentUserRole(dto, userId);
        await HydrateParticipantProfilesAsync(new[] { dto }, userId);
        return dto;
    }

    public async Task<ApplicationDto> UpdateVisitStatusAsync(Guid applicationId, Guid userId, UpdateApplicationVisitDto dto)
    {
        var selecting = dto.Action == "Accepted" && _context.Database.IsNpgsql();
        await using var selection = selecting && _context.Database.CurrentTransaction == null
            ? await _context.Database.BeginTransactionAsync() : null;
        if (selecting)
        {
            var propertyId = await _context.Applications.Where(a => a.Id == applicationId)
                .Select(a => a.PropertyId).SingleOrDefaultAsync();
            await LockSelectionAsync(propertyId);
        }
        var autoRejectedEmails = new List<(Application Application, string Message)>();
        var application = await _context.Applications
            .Include(a => a.Property)
            .Include(a => a.History)
            .FirstOrDefaultAsync(a => a.Id == applicationId);
            
        if (application == null) throw new Exception("Application not found");
        var property = application.Property;
        if (property == null) throw new Exception("Property associated with application not found");

        var isLandlord = property.LandlordId == userId;
        var isPrincipalTenant = application.TenantId == userId;

        var history = new ApplicationHistory
        {
            ApplicationId = application.Id,
            ActorId = userId
        };

        Guid recipientId = Guid.Empty;
        string notificationMsg = "";

        if (!isLandlord && !isPrincipalTenant) throw new UnauthorizedAccessException();
        if (dto.Action != "Reject")
            await _userService.RequireMarketplaceAsync(property.LandlordId, application.TenantId, application.CoTenantUserId);
        if (application.LeaseId.HasValue || application.Status is not
            (ApplicationStatus.Pending or ApplicationStatus.VisitCounterProposed or ApplicationStatus.VisitAccepted or
             ApplicationStatus.InterestConfirmed or ApplicationStatus.IncomeValidationRequested or
             ApplicationStatus.GuarantorRequested or ApplicationStatus.GuarantorReview or ApplicationStatus.GuarantorRejected))
            throw new InvalidOperationException("Esta candidatura já não está em fase de seleção. Atualiza a página.");

        switch (dto.Action)
        {
            case "CounterPropose":
                if (!isLandlord) throw new UnauthorizedAccessException("Só o senhorio pode propor nova data de visita.");
                application.LandlordProposedDate = dto.LandlordProposedDate?.ToUniversalTime();
                application.Status = ApplicationStatus.VisitCounterProposed;
                history.Action = "Senhorio Contra-Propôs";
                history.EventData = dto.LandlordProposedDate?.ToString("O");
                recipientId = application.TenantId;
                notificationMsg = "O senhorio propôs uma nova data de visita.";
                break;
            case "AcceptTenantDate":
                if (!isLandlord) throw new UnauthorizedAccessException("Só o senhorio pode aceitar uma data proposta.");
                if (dto.SelectedTenantDate != null && DateTime.TryParse(dto.SelectedTenantDate, out var dt))
                {
                    application.FinalVisitDate = dt.ToUniversalTime();
                    application.Status = ApplicationStatus.VisitAccepted;
                    history.Action = "Senhorio Aceitou Data do Inquilino";
                    history.EventData = dt.ToString("O");
                    recipientId = application.TenantId;
                    notificationMsg = "O senhorio aceitou a tua data de visita!";
                }
                else
                {
                    throw new Exception("Data de visita inválida ou não selecionada.");
                }
                break;
            case "AcceptCounterProposal":
                if (!isPrincipalTenant) throw new UnauthorizedAccessException("Só o candidato principal pode aceitar contrapropostas de visita.");
                application.FinalVisitDate = application.LandlordProposedDate?.ToUniversalTime();
                application.Status = ApplicationStatus.VisitAccepted;
                history.Action = "Inquilino Aceitou Contra-Proposta";
                history.EventData = application.LandlordProposedDate?.ToString("O");
                recipientId = property.LandlordId;
                notificationMsg = "O inquilino aceitou a contra-proposta de visita.";
                break;
            case "TenantCounterPropose":
                if (!isPrincipalTenant) throw new UnauthorizedAccessException("Só o candidato principal pode sugerir novas datas.");
                application.LandlordProposedDate = null;
                application.TenantProposedDates = JsonSerializer.Serialize(dto.TenantProposedDates);
                application.Status = ApplicationStatus.Pending;
                history.Action = "Inquilino Sugeriu Novas Datas";
                history.EventData = application.TenantProposedDates;
                recipientId = property.LandlordId;
                notificationMsg = "O inquilino sugeriu novas datas de visita.";
                break;
            case "Reject":
                if (!isLandlord) throw new UnauthorizedAccessException("Só o senhorio pode rejeitar a candidatura.");
                application.Status = ApplicationStatus.Rejected;
                application.RejectedAt = DateTime.UtcNow;
                history.Action = "Candidatura Rejeitada";
                recipientId = application.TenantId;
                notificationMsg = "A tua candidatura foi rejeitada.";
                break;
            case "TenantConfirmInterest":
                if (!isPrincipalTenant) throw new UnauthorizedAccessException("Só o candidato principal pode confirmar interesse.");
                if (application.Status != ApplicationStatus.VisitAccepted)
                    throw new Exception("Tenant can only confirm interest after visit is accepted.");
                application.Status = ApplicationStatus.InterestConfirmed;
                history.Action = "Inquilino Confirmou Interesse";
                history.Message = "O inquilino expressou o desejo de avançar com o aluguer após a visita.";
                recipientId = property.LandlordId;
                notificationMsg = "O inquilino confirmou interesse após a visita!";
                break;
            case "Accepted":
                if (!isLandlord) throw new UnauthorizedAccessException("Só o senhorio pode aprovar a candidatura.");
                if (application.Status != ApplicationStatus.InterestConfirmed
                    && application.Status != ApplicationStatus.Pending
                    && application.Status != ApplicationStatus.IncomeValidationRequested)
                    throw new Exception("Final acceptance can only happen after interest confirmation.");

                // Requisito obrigatório de fiador não resolvido bloqueia a aprovação final:
                // cobre inquilino sem resposta, recusa pendente de decisão do senhorio,
                // onboarding do fiador e fiador rejeitado mas ainda não substituído/dispensado.
                if (application.IsGuarantorRequired
                    && application.GuarantorRequirementStatus != GuarantorRequirementStatus.Approved
                    && application.GuarantorRequirementStatus != GuarantorRequirementStatus.Waived)
                    throw new InvalidOperationException("A candidatura requer um fiador aprovado ou dispensado antes de ser aprovada.");

                if (!property.IsPublic || property.AdditionalOwners > 0 && !property.AuthorityComplete || property.TenantId.HasValue || property.IsUnderMaintenance ||
                    string.IsNullOrWhiteSpace(property.EnergyClass) || string.IsNullOrWhiteSpace(property.EnergyCertificateNumber) ||
                    !(property.EnergyCertificateExpiryDate >= DateTime.UtcNow.Date))
                    throw new InvalidOperationException("O imóvel deixou de estar disponível ou o certificado energético caducou.");
                if (await _context.Set<ApplicationCoTenantInvite>().AnyAsync(i => i.ApplicationId == application.Id &&
                    i.Status == CoTenantInviteStatus.Pending && i.ExpiresAt > DateTime.UtcNow))
                    throw new InvalidOperationException("Aguarda a resposta ao convite de coarrendamento antes de aprovar.");
                if (!TemporaryHousing.Supports(property.LeaseRegime, property.NonPermanentReason) || property.IsBlocked || !property.RentDeclarationId.HasValue || property.ModerationStatus is "flagged" or "rejected")
                    throw new InvalidOperationException("É necessária uma declaração válida antes de aprovar a candidatura.");
                application.Status = ApplicationStatus.Accepted;
                history.Action = "Candidatura Aprovada (Contrato)";
                recipientId = application.TenantId;
                notificationMsg = "Parabéns! A tua candidatura foi aprovada!";

                // Cancelar outras candidaturas ativas para o mesmo imóvel
                var otherApplications = await _context.Applications
                    .Where(a => a.PropertyId == application.PropertyId && a.Id != application.Id && a.LeaseId == null &&
                        (a.Status == ApplicationStatus.Pending || a.Status == ApplicationStatus.VisitAccepted ||
                         a.Status == ApplicationStatus.VisitCounterProposed || a.Status == ApplicationStatus.InterestConfirmed ||
                         a.Status == ApplicationStatus.IncomeValidationRequested || a.Status == ApplicationStatus.GuarantorRequested ||
                         a.Status == ApplicationStatus.GuarantorReview || a.Status == ApplicationStatus.GuarantorRejected))
                    .ToListAsync();
                
                foreach(var otherApp in otherApplications)
                {
                    otherApp.Status = ApplicationStatus.Rejected;
                    otherApp.RejectedAt = DateTime.UtcNow;
                    otherApp.UpdatedAt = DateTime.UtcNow;
                    const string autoRejectedMessage = "Esta candidatura foi encerrada porque o senhorio aprovou outro candidato.";
                    _context.ApplicationHistories.Add(new ApplicationHistory
                    {
                        ApplicationId = otherApp.Id,
                        ActorId = userId,
                        Action = "Candidatura Rejeitada Ausente",
                        Message = autoRejectedMessage
                    });

                    autoRejectedEmails.Add((otherApp, autoRejectedMessage));
                }
                break;
            default:
                throw new Exception("Invalid action");
        }

        _context.ApplicationHistories.Add(history);
        application.UpdatedAt = DateTime.UtcNow;

        if (application.Status == ApplicationStatus.Accepted && property != null)
        {
            property.TenantId = application.TenantId;
            // Delist on approval: an approved candidate "rents" the property (it stops accepting
            // new applications), so the property must leave the public listings immediately.
            // Listing state is restored by the rejection/cancellation path if the deal falls
            // through (see CatalogAccessService.UpdateApplicationStatusAsync).
            property.IsPublic = false;
        }

        try { await _context.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException)
        {
            throw new InvalidOperationException("A candidatura ou a disponibilidade do imóvel mudou. Atualiza a página.");
        }
        if (selection != null) await selection.CommitAsync();

        // Enviar notificação de mudança de estado (se aplicável)
        if (recipientId != Guid.Empty)
        {
            await _notificationService.SendNotificationAsync(recipientId, "application", notificationMsg, application.Id);
            await TrySendApplicationUpdatedEmailAsync(application, property!, recipientId, notificationMsg);
        }

        foreach (var rejected in autoRejectedEmails)
        {
            await _notificationService.SendNotificationAsync(rejected.Application.TenantId, "application",
                rejected.Message, rejected.Application.Id);
            await TrySendApplicationUpdatedEmailAsync(rejected.Application, property!, rejected.Application.TenantId, rejected.Message);
        }

        return application.ToDto(property?.LandlordId ?? Guid.Empty);
    }

    private async Task TrySendApplicationSubmittedEmailAsync(Property property, Application application, Guid tenantId)
    {
        if (_communicationContentService is null || _emailService is null)
            return;

        var applicant = await _userRepository.GetByIdAsync(tenantId);
        var landlord = await _userRepository.GetByIdAsync(property.LandlordId);
        if (applicant is null || landlord is null || string.IsNullOrWhiteSpace(landlord.Email))
            return;

        var renderedTemplate = await _communicationContentService.RenderEmailTemplateAsync(
            CommunicationEmailTemplateKeys.ApplicationSubmitted,
            new Dictionary<string, string?>
            {
                ["ApplicantName"] = applicant.Name,
                ["PropertyTitle"] = property.Title,
                ["ApplicationMessage"] = string.IsNullOrWhiteSpace(application.Message) ? "O candidato não deixou uma mensagem adicional." : application.Message,
                ["ApplicationUrl"] = BuildFrontendUrl($"/applications/{application.Id}")
            });

        await _emailService.SendEmailAsync(landlord.Email, renderedTemplate.Subject, renderedTemplate.BodyHtml);
    }

    private async Task TryNotifyLandlordAboutSubmittedApplicationAsync(Property property, Application application, Guid tenantId)
    {
        try
        {
            await _notificationService.SendNotificationAsync(
                property.LandlordId,
                "application",
                $"Recebeste uma nova candidatura para '{property.Title}'.",
                application.Id);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Falha ao notificar o senhorio {LandlordId} sobre a candidatura {ApplicationId}.", property.LandlordId, application.Id);
        }

        try
        {
            await TrySendApplicationSubmittedEmailAsync(property, application, tenantId);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Falha ao enviar o email de candidatura submetida para o senhorio {LandlordId} na candidatura {ApplicationId}.", property.LandlordId, application.Id);
        }
    }

    private async Task TrySendApplicationUpdatedEmailAsync(Application application, Property property, Guid recipientId, string updateMessage)
    {
        if (_communicationContentService is null || _emailService is null)
            return;

        var recipient = await _userRepository.GetByIdAsync(recipientId);
        if (recipient is null || string.IsNullOrWhiteSpace(recipient.Email))
            return;

        var renderedTemplate = await _communicationContentService.RenderEmailTemplateAsync(
            CommunicationEmailTemplateKeys.ApplicationUpdated,
            new Dictionary<string, string?>
            {
                ["PropertyTitle"] = property.Title,
                ["ApplicationStatusLabel"] = DescribeApplicationStatus(application.Status),
                ["UpdateMessage"] = updateMessage,
                ["ApplicationUrl"] = BuildFrontendUrl($"/applications/{application.Id}")
            });

        await _emailService.SendEmailAsync(recipient.Email, renderedTemplate.Subject, renderedTemplate.BodyHtml);
    }

    private string BuildFrontendUrl(string relativePath)
    {
        var frontendBaseUrl = _configuration?["Frontend:BaseUrl"]
            ?? _configuration?["App:FrontendBaseUrl"]
            ?? "http://localhost:5173";

        return $"{frontendBaseUrl.TrimEnd('/')}/{relativePath.TrimStart('/')}";
    }

    internal static string DescribeApplicationStatus(ApplicationStatus status)
        => status switch
        {
            ApplicationStatus.Pending => "Pendente",
            ApplicationStatus.VisitCounterProposed => "Contra-proposta de visita",
            ApplicationStatus.VisitAccepted => "Visita aceite",
            ApplicationStatus.InterestConfirmed => "Interesse confirmado",
            ApplicationStatus.IncomeValidationRequested => "Validação de rendimentos pedida",
            ApplicationStatus.Accepted => "Aprovada",
            ApplicationStatus.Rejected => "Rejeitada",
            ApplicationStatus.GuarantorRequested => "Fiador solicitado",
            ApplicationStatus.GuarantorReview => "Fiador em análise",
            ApplicationStatus.LeaseStartDateProposed => "Data de arrendamento proposta",
            ApplicationStatus.GeneratingContract => "Contrato em preparação",
            ApplicationStatus.ContractPendingSignature => "Contrato pendente de assinatura",
            ApplicationStatus.AwaitingPayment => "Aguarda pagamento",
            ApplicationStatus.LeaseActive => "Arrendamento ativo",
            _ => status.ToString()
        };

    /// <summary>
    /// Reconcilia candidaturas presas em AwaitingPayment quando o lease já está Active.
    /// Isto pode acontecer com dados criados antes do fluxo de pagamento ser implementado.
    /// </summary>
    private async Task ReconcileAwaitingPaymentAsync(List<Application> apps, Dictionary<Guid, TrustRent.Shared.Contracts.DTOs.LeaseDto> leases)
    {
        var needsSave = false;
        foreach (var app in apps)
        {
            if (app.Status == ApplicationStatus.AwaitingPayment &&
                leases.TryGetValue(app.Id, out var lease) &&
                lease.Status == LeaseStatus.Active.ToString())
            {
                app.Status = ApplicationStatus.LeaseActive;
                app.UpdatedAt = DateTime.UtcNow;
                needsSave = true;
            }
        }
        if (needsSave)
        {
            await _context.SaveChangesAsync();
        }
    }

    private async Task ValidateInitialCoTenantInviteAsync(Property property, Guid tenantId, string? coTenantEmail)
    {
        if (string.IsNullOrWhiteSpace(coTenantEmail)) return;

        var email = coTenantEmail.Trim().ToLowerInvariant();
        if (!email.Contains('@'))
            throw new ArgumentException("Email do co-candidato inválido.");

        var tenant = await _userRepository.GetByIdAsync(tenantId)
            ?? throw new InvalidOperationException("Utilizador não encontrado.");
        if (string.Equals(tenant.Email, email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Não te podes convidar a ti próprio como co-candidato.");

        var landlord = await _userRepository.GetByIdAsync(property.LandlordId);
        if (landlord != null && string.Equals(landlord.Email, email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Não podes convidar o proprietário do imóvel.");
    }

    private async Task HydrateParticipantProfilesAsync(IEnumerable<ApplicationDto> applications, Guid viewerUserId)
    {
        foreach (var application in applications)
        {
            if (application.CoTenantUserId.HasValue)
            {
                var profile = await _userService.GetPublicProfileAsync(application.CoTenantUserId.Value, viewerUserId);
                application.CoTenantName = profile?.Name;
                application.CoTenantAvatarUrl = profile?.ProfilePictureUrl;
            }

            foreach (var invite in application.CoTenantInvites.Where(i => i.InviteeUserId.HasValue))
            {
                var profile = await _userService.GetPublicProfileAsync(invite.InviteeUserId!.Value, viewerUserId);
                invite.InviteeName = profile?.Name;
                invite.InviteeAvatarUrl = profile?.ProfilePictureUrl;
            }

            foreach (var guarantor in application.Guarantors)
            {
                if (!guarantor.UserId.HasValue)
                {
                    guarantor.UserName = guarantor.GuestName ?? "Fiador";
                    continue;
                }

                var profile = await _userService.GetPublicProfileAsync(guarantor.UserId.Value, viewerUserId);
                guarantor.UserName = profile?.Name ?? guarantor.GuestName ?? "Fiador";
                guarantor.UserAvatarUrl = profile?.ProfilePictureUrl;
            }
        }
    }

    private static void ApplyCurrentUserRole(ApplicationDto application, Guid viewerUserId)
    {
        application.IsCurrentUserCoTenant = application.CoTenantUserId.HasValue && application.CoTenantUserId.Value == viewerUserId;
        application.IsCurrentUserGuarantor = application.Guarantors.Any(g => g.UserId.HasValue && g.UserId.Value == viewerUserId && g.InviteStatus == GuarantorInviteStatus.Accepted.ToString());

        application.CurrentUserRole = application.LandlordId == viewerUserId ? "Landlord"
            : application.TenantId == viewerUserId ? "Tenant"
            : application.IsCurrentUserCoTenant ? "CoTenant"
            : application.IsCurrentUserGuarantor ? "Guarantor"
            : string.Empty;
    }
}
