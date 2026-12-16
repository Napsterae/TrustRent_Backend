using System.Security.Cryptography;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Modules.Leasing.Mappers;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared;
using TrustRent.Shared.Communications;
using TrustRent.Shared.Contracts.DTOs;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public class LeaseService : ILeaseService
{
    private readonly ILogger<LeaseService> _managementLogger;
    private readonly LeasingDbContext _context;
    private readonly ICatalogAccessService _catalogAccess;
    private readonly INotificationService _notificationService;
    private readonly IContractGenerationService _contractGenerationService;
    private readonly IDigitalSignatureService _digitalSignatureService;
    private readonly ISignedPdfVerificationService _signedPdfVerification;
    private readonly IUserService _userService;
    private readonly ICommunicationContentService _communicationContentService;
    private readonly IEmailService _emailService;
    private readonly IBackgroundJobClient _backgroundJobs;
    private readonly IConfiguration? _configuration;
    private readonly IIneCoefficientService _ineCoefficientService;

    public LeaseService(
        LeasingDbContext context,
        ICatalogAccessService catalogAccess,
        INotificationService notificationService,
        IContractGenerationService contractGenerationService,
        IDigitalSignatureService digitalSignatureService,
        ISignedPdfVerificationService signedPdfVerification,
        IUserService userService,
        ICommunicationContentService communicationContentService,
        IEmailService emailService,
        IBackgroundJobClient backgroundJobs,
        IConfiguration? configuration = null,
        IIneCoefficientService? ineCoefficientService = null,
        ILogger<LeaseService>? logger = null)
    {
        _managementLogger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<LeaseService>.Instance;
        _context = context;
        _catalogAccess = catalogAccess;
        _notificationService = notificationService;
        _contractGenerationService = contractGenerationService;
        _digitalSignatureService = digitalSignatureService;
        _signedPdfVerification = signedPdfVerification;
        _userService = userService;
        _communicationContentService = communicationContentService;
        _emailService = emailService;
        _backgroundJobs = backgroundJobs;
        _configuration = configuration;
        _ineCoefficientService = ineCoefficientService ?? new IneCoefficientService(configuration);
    }

    public async Task<LeaseDto> InitiateLeaseProcedureAsync(Guid applicationId, Guid userId, InitiateLeaseProcedureDto dto)
    {
        using var activity = Telemetry.Source.StartActivity("LeaseStateTransition");
        activity?.SetTag("lease.application_id", applicationId.ToString());
        var appContext = await _catalogAccess.GetApplicationContextAsync(applicationId)
            ?? throw new KeyNotFoundException("Candidatura não encontrada.");

        if (userId != appContext.TenantId && userId != appContext.LandlordId)
            throw new UnauthorizedAccessException("Apenas o proprietário ou o inquilino podem iniciar o procedimento de arrendamento.");

        var isOpenEnded = dto.IsOpenEnded
            || appContext.LeaseRegime == LeaseRegime.OpenEnded;

        LeaseValidator.ValidateInitiate(appContext.Status, dto.ProposedStartDate, appContext.DurationMonths, appContext.LeaseRegime, isOpenEnded);

        // B5: Licença de utilização obrigatória para contratos oficiais (CC art. 1070.º; DL 160/2006 art. 5.º)
        LeaseValidator.ValidateUsageLicense(
            appContext.HasOfficialContract,
            appContext.UsageLicenseNumber,
            appContext.UsageLicenseDate,
            appContext.UsageLicenseIssuer,
            appContext.UsageLicensePre1951Exempt);

        LeaseValidator.ValidateEnergyCertificate(appContext.EnergyCertificateNumber, appContext.EnergyClass, appContext.EnergyCertificateExpiryDate);
        if (!TemporaryHousing.Supports(appContext.LeaseRegime, appContext.NonPermanentReason))
            throw new ArgumentException("Indique a finalidade do arrendamento não permanente.");
        await ValidateNewContractRentCapAsync(appContext);
        LeaseValidator.ValidateDepositCap(appContext.Price, appContext.Deposit);

        var effectiveDurationMonths = isOpenEnded
            ? 0
            : LeaseValidator.NormalizeFixedTermDurationMonths(appContext.DurationMonths);

        if (appContext.AdvanceRentMonths is < 0 or > 2
            || (!isOpenEnded && appContext.AdvanceRentMonths >= effectiveDurationMonths))
            throw new ArgumentException("As rendas antecipadas não podem exceder dois meses nem incluir o primeiro mês já pago.");

        var endDate = isOpenEnded
            ? Lease.OpenEndedSentinelEndDate
            : dto.ProposedStartDate.AddMonths(effectiveDurationMonths).ToUniversalTime();

        var allocation = await _context.AdvanceRentPolicies.AsNoTracking().SingleOrDefaultAsync(p => p.Id == 1)
            ?? new AdvanceRentPolicy();
        var lease = new Lease
        {
            HandoverDays = allocation.HandoverDays,
            AdvanceAtStart = isOpenEnded || (appContext.LeaseRegime == LeaseRegime.NonPermanentHousing
                ? allocation.TemporaryAtStart : allocation.PermanentAtStart),
            RequiresServiceActivation = true,
            PropertyId = appContext.PropertyId,
            TenantId = appContext.TenantId,
            TenantNif = appContext.TenantNif,
            LandlordId = appContext.LandlordId,
            ApplicationId = applicationId,
            CoTenantId = appContext.CoTenantUserId,
            GuarantorUserId = appContext.GuarantorUserId,
            GuarantorRecordId = appContext.GuarantorRecordId,
            StartDate = dto.ProposedStartDate.ToUniversalTime(),
            EndDate = endDate,
            DurationMonths = effectiveDurationMonths,
            AllowsRenewal = !isOpenEnded && appContext.AllowsRenewal && appContext.LeaseRegime != LeaseRegime.NonPermanentHousing,
            MonthlyRent = appContext.Price,
            Deposit = appContext.Deposit,
            AdvanceRentMonths = appContext.AdvanceRentMonths,
            LeaseRegime = isOpenEnded ? Shared.Models.LeaseRegime.OpenEnded : appContext.LeaseRegime,
            HousingPurpose = appContext.LeaseRegime,
            TemporaryPurpose = appContext.LeaseRegime == LeaseRegime.NonPermanentHousing ? appContext.NonPermanentReason : null,
            RentDeclarationId = appContext.RentDeclarationId,
            ContractType = appContext.HasOfficialContract ? "Official" : "Informal",
            CondominiumFeesPaidBy = appContext.CondominiumFeesPaidBy,
            WaterPaidBy = appContext.WaterPaidBy,
            ElectricityPaidBy = appContext.ElectricityPaidBy,
            GasPaidBy = appContext.GasPaidBy,
            Status = LeaseStatus.Pending
        };

        // ===== Signatários multi-parte =====
        var seq = 1;
        lease.Signatures.Add(new LeaseSignature
        {
            Id = Guid.NewGuid(), LeaseId = lease.Id,
            UserId = appContext.LandlordId, Role = LeaseSignatoryRole.Landlord,
            SequenceOrder = seq++
        });
        lease.Signatures.Add(new LeaseSignature
        {
            Id = Guid.NewGuid(), LeaseId = lease.Id,
            UserId = appContext.TenantId, Role = LeaseSignatoryRole.Tenant,
            SequenceOrder = seq++
        });
        if (appContext.CoTenantUserId.HasValue)
        {
            lease.Signatures.Add(new LeaseSignature
            {
                Id = Guid.NewGuid(), LeaseId = lease.Id,
                UserId = appContext.CoTenantUserId.Value, Role = LeaseSignatoryRole.CoTenant,
                SequenceOrder = seq++
            });
        }
        if (appContext.GuarantorUserId.HasValue || appContext.GuarantorRecordId.HasValue)
        {
            lease.Signatures.Add(new LeaseSignature
            {
                Id = Guid.NewGuid(), LeaseId = lease.Id,
                UserId = appContext.GuarantorUserId ?? appContext.GuarantorRecordId!.Value, Role = LeaseSignatoryRole.Guarantor,
                SequenceOrder = seq++
            });
        }
        if (lease.Signatures.Select(s => s.UserId).Distinct().Count() != lease.Signatures.Count)
            throw new ArgumentException("Cada interveniente deve ter uma identidade distinta.");
        lease.RequiredSignaturesCount = lease.Signatures.Count;

        var durationLabel = isOpenEnded ? "Duração indeterminada (sem prazo)" : $"{effectiveDurationMonths} meses";

        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id,
            ActorId = userId,
            Action = "LeaseInitiated",
            Message = $"Procedimento de arrendamento iniciado. Data proposta: {dto.ProposedStartDate:dd/MM/yyyy}, Duração: {durationLabel}."
        });

        _context.Leases.Add(lease);
        await _context.SaveChangesAsync();

        // Update application status via cross-module access
        await _catalogAccess.UpdateApplicationStatusAsync(applicationId, (int)ApplicationStatus.LeaseStartDateProposed, userId,
            "Procedimento de Arrendamento Iniciado",
            $"Data proposta: {dto.ProposedStartDate:dd/MM/yyyy}, Duração: {durationLabel}.");

        var recipientId = userId == appContext.LandlordId ? appContext.TenantId : appContext.LandlordId;
        await _notificationService.SendNotificationAsync(recipientId, "lease",
            $"Foi proposta a data de início do arrendamento: {dto.ProposedStartDate:dd/MM/yyyy}.", lease.Id);

        // Notificar tamb\u00e9m co-candidato e fiador, se existirem
        if (appContext.CoTenantUserId.HasValue && appContext.CoTenantUserId.Value != userId)
        {
            await _notificationService.SendNotificationAsync(appContext.CoTenantUserId.Value, "lease",
                $"Foi iniciado o procedimento de arrendamento. Data proposta: {dto.ProposedStartDate:dd/MM/yyyy}.", lease.Id);
        }
        if (appContext.GuarantorUserId.HasValue && appContext.GuarantorUserId.Value != userId)
        {
            await _notificationService.SendNotificationAsync(appContext.GuarantorUserId.Value, "lease",
                $"O contrato em que és fiador foi iniciado. Data proposta: {dto.ProposedStartDate:dd/MM/yyyy}.", lease.Id);
        }
        else if (!string.IsNullOrWhiteSpace(appContext.GuarantorGuestEmail) && !string.IsNullOrWhiteSpace(appContext.GuarantorGuestAccessToken))
        {
            var renderedTemplate = await _communicationContentService.RenderEmailTemplateAsync(
                CommunicationEmailTemplateKeys.LeaseGuarantorContractStarted,
                new Dictionary<string, string?>
                {
                    ["GuestAccessUrl"] = null,
                    ["MessageBody"] = "O processo de arrendamento em que és fiador avançou para contrato."
                });

            await _emailService.SendEmailAsync(appContext.GuarantorGuestEmail, renderedTemplate.Subject, renderedTemplate.BodyHtml);
        }

        return lease.ToDto();
    }

    public async Task<LeaseDto> ConfirmLeaseStartDateAsync(Guid leaseId, Guid userId, ConfirmLeaseStartDateDto dto)
    {
        using var activity = Telemetry.Source.StartActivity("LeaseStateTransition");
        activity?.SetTag("lease.id", leaseId.ToString());
        var lease = await _context.Leases
            .Include(l => l.History)
            .Include(l => l.Signatures)
            .FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        var appContext = await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId)
            ?? throw new KeyNotFoundException("Candidatura associada não encontrada.");

        LeaseValidator.ValidateConfirmStartDate(lease, userId, dto.StartDate);
        var latestProposal = lease.History.Where(h => h.Action is "LeaseInitiated" or "StartDateCounterProposed")
            .OrderByDescending(h => h.CreatedAt).FirstOrDefault();
        if (latestProposal?.ActorId == userId)
            throw new InvalidOperationException("A outra parte tem de confirmar a tua proposta.");
        if (latestProposal != null && lease.StartDate.Date != dto.StartDate.Date)
            throw new InvalidOperationException("A data mudou. Revê a última proposta ou sugere outra data.");
        lease.BillingVersion = Guid.NewGuid();
        LeaseValidator.ValidateDeclaration(lease, appContext);
        await ValidateNewContractRentCapAsync(appContext);
        LeaseValidator.ValidateEnergyCertificate(appContext.EnergyCertificateNumber, appContext.EnergyClass, appContext.EnergyCertificateExpiryDate);

        lease.StartDate = dto.StartDate.ToUniversalTime();
        if (lease.IsOpenEnded)
        {
            lease.EndDate = Lease.OpenEndedSentinelEndDate;
            lease.DurationMonths = 0;
            lease.AllowsRenewal = false;
        }
        else
        {
            var effectiveDurationMonths = LeaseValidator.NormalizeFixedTermDurationMonths(appContext.DurationMonths);
            lease.EndDate = dto.StartDate.AddMonths(effectiveDurationMonths).ToUniversalTime();
            lease.DurationMonths = effectiveDurationMonths;
        }
        lease.UpdatedAt = DateTime.UtcNow;

        var durationLabel = lease.IsOpenEnded ? "Duração indeterminada (sem prazo)" : $"{lease.DurationMonths} meses";

        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id,
            ActorId = userId,
            Action = "StartDateConfirmed",
            Message = $"Data de início confirmada: {dto.StartDate:dd/MM/yyyy}, Duração: {durationLabel}."
        });

        if (lease.RequiresServiceActivation)
        {
            lease.Status = LeaseStatus.AwaitingServiceActivation;
            await _context.SaveChangesAsync();
            await _catalogAccess.UpdateApplicationStatusAsync(lease.ApplicationId, (int)ApplicationStatus.LeaseStartDateConfirmed,
                userId, "Data confirmada", "O senhorio já pode ativar a gestão na WeKaza.");
            await _notificationService.SendNotificationAsync(lease.LandlordId, "lease",
                "Data confirmada. Ativa a gestão na candidatura para avançar.", lease.Id);
            return lease.ToDto();
        }

        return await StartManagementAsync(lease, appContext, userId);
    }

    public async Task<LeaseDto> CompleteServiceActivationAsync(Guid leaseId, string? verifiedIntentId)
    {
        var lease = await _context.Leases.Include(l => l.History).Include(l => l.Signatures)
            .SingleAsync(l => l.Id == leaseId);
        var free = ServicePricing.Activation(lease) == 0;
        if (!lease.RequiresServiceActivation || (free ? verifiedIntentId != null : string.IsNullOrEmpty(verifiedIntentId)) ||
            lease.ServiceIntentId != verifiedIntentId || lease.ServiceAcceptedAt == null ||
            lease.ServiceTermsVersion != ServicePricing.VersionFor(lease))
            throw new InvalidOperationException("Não foi possível confirmar a ativação.");
        if (ServicePricing.Activated(lease)) return lease.ToDto();
        if (lease.Status != LeaseStatus.AwaitingServiceActivation)
            throw new InvalidOperationException("A ativação já não está pendente.");
        var application = await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId)
            ?? throw new KeyNotFoundException("Candidatura não encontrada.");
        LeaseValidator.ValidateDeclaration(lease, application);
        lease.UpdatedAt = DateTime.UtcNow;
        if (!free) lease.ServicePaidAt = lease.UpdatedAt;
        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id, ActorId = lease.LandlordId, Action = "ServiceActivated",
            Message = "O senhorio ativou a gestão na WeKaza."
        });
        return await StartManagementAsync(lease, application, lease.LandlordId);
    }

    private async Task<LeaseDto> StartManagementAsync(Lease lease, TrustRent.Shared.Contracts.Interfaces.ApplicationContext appContext, Guid userId)
    {
        // Generate contract if official (background job) or move to signatures
        if (lease.ContractType == "Official")
        {
            lease.Status = LeaseStatus.GeneratingContract;
        }
        else
        {
            lease.AgreementText = BuildServiceAcknowledgment(lease, appContext);
            lease.Status = LeaseStatus.AwaitingSignatures;
        }

        await _context.SaveChangesAsync();

        var periodHistoryLabel = lease.IsOpenEnded
            ? $"Data: {lease.StartDate:dd/MM/yyyy}, Duração indeterminada (sem prazo)"
            : $"Data: {lease.StartDate:dd/MM/yyyy}, Fim: {lease.EndDate:dd/MM/yyyy}";

        if (lease.ContractType == "Official")
        {
            await _catalogAccess.UpdateApplicationStatusAsync(lease.ApplicationId, (int)ApplicationStatus.GeneratingContract, userId,
                "Data de Início Confirmada",
                $"{periodHistoryLabel}. A gerar contrato...");
            // Publish the generating status before the worker can finish and move past it.
            _backgroundJobs.Enqueue<IContractGenerationJob>(job => job.GenerateContractAsync(lease.Id));

            var recipientId = userId == lease.LandlordId ? lease.TenantId : lease.LandlordId;
            await _notificationService.SendNotificationAsync(recipientId, "lease",
                "A data de início foi confirmada. O contrato está a ser gerado...", lease.Id);
        }
        else
        {
            await _catalogAccess.UpdateApplicationStatusAsync(lease.ApplicationId, (int)ApplicationStatus.ContractPendingSignature, userId,
                "Data de Início Confirmada",
                periodHistoryLabel);

            var recipientId = userId == lease.LandlordId ? lease.TenantId : lease.LandlordId;
            var nextSignature = GetNextPendingSignature(lease);

            if (nextSignature == null)
            {
                await _notificationService.SendNotificationAsync(recipientId, "lease",
                    "A data de início foi confirmada. Aguarda a confirmação dos dados da gestão.", lease.Id);
            }
            else
            {
                if (recipientId != nextSignature.UserId)
                {
                    await _notificationService.SendNotificationAsync(recipientId, "lease",
                        "A data de início foi confirmada. Falta confirmar os dados da gestão na WeKaza.", lease.Id);
                }

                await NotifySignaturePendingAsync(lease, nextSignature,
                    "A data de início foi confirmada. É a tua vez de confirmar a gestão na WeKaza.");
            }

            await NotifyExtraPartiesAsync(lease, nextSignature?.UserId ?? userId, "lease",
                "Verifica no teu painel os dados para a gestão na WeKaza.");

            return lease.ToDto();
        }

        // Notificar co-candidato e fiador (se existirem) da transi\u00e7\u00e3o
        await NotifyExtraPartiesAsync(lease, userId, "lease",
            "O contrato avan\u00e7ou. Verifica o teu painel para o pr\u00f3ximo passo.");

        return lease.ToDto();
    }

    public async Task<LeaseDto> CounterProposeStartDateAsync(Guid leaseId, Guid userId, ConfirmLeaseStartDateDto dto)
    {
        var lease = await _context.Leases
            .Include(l => l.History)
            .Include(l => l.Signatures)
            .FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        var appContext = await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId)
            ?? throw new KeyNotFoundException("Candidatura associada não encontrada.");

        LeaseValidator.ValidateCounterProposeStartDate(lease, userId, dto.StartDate);
        LeaseValidator.ValidateDeclaration(lease, appContext);
        lease.BillingVersion = Guid.NewGuid();

        lease.StartDate = dto.StartDate.ToUniversalTime();
        if (lease.IsOpenEnded)
        {
            lease.EndDate = Lease.OpenEndedSentinelEndDate;
            lease.DurationMonths = 0;
            lease.AllowsRenewal = false;
        }
        else
        {
            var effectiveDurationMonths = LeaseValidator.NormalizeFixedTermDurationMonths(appContext.DurationMonths);
            lease.EndDate = dto.StartDate.AddMonths(effectiveDurationMonths).ToUniversalTime();
            lease.DurationMonths = effectiveDurationMonths;
        }
        lease.UpdatedAt = DateTime.UtcNow;

        var durationLabel = lease.IsOpenEnded ? "Duração indeterminada (sem prazo)" : $"{lease.DurationMonths} meses";

        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id,
            ActorId = userId,
            Action = "StartDateCounterProposed",
            Message = $"Nova data proposta: {dto.StartDate:dd/MM/yyyy}, Duração: {durationLabel}."
        });

        await _context.SaveChangesAsync();

        await _catalogAccess.UpdateApplicationStatusAsync(lease.ApplicationId, (int)ApplicationStatus.LeaseStartDateProposed, userId,
            "Nova Data de Arrendamento Proposta",
            $"Data proposta: {dto.StartDate:dd/MM/yyyy}, Duração: {durationLabel}.");

        var recipientId = userId == lease.LandlordId ? lease.TenantId : lease.LandlordId;
        await _notificationService.SendNotificationAsync(recipientId, "lease",
            "Foi sugerida uma nova data para o início do arrendamento.", lease.Id);

        return lease.ToDto();
    }

    public async Task<LeaseDto> RequestSignatureAsync(Guid leaseId, Guid userId, RequestLeaseSignatureDto dto)
    {
        var lease = await _context.Leases
            .Include(l => l.History)
            .Include(l => l.Signatures)
            .FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        LeaseValidator.ValidateRequestSignature(lease, userId, dto.PhoneNumber);

        if (string.IsNullOrEmpty(lease.ContractFilePath) || !File.Exists(lease.ContractFilePath))
            throw new InvalidOperationException("O contrato ainda não foi gerado. Por favor confirme a data de início primeiro.");

        var contractBytes = await _contractGenerationService.GetContractBytesAsync(lease.ContractFilePath);
        var documentHash = Convert.ToBase64String(SHA256.HashData(contractBytes));

        var userEmail = $"{userId}@trustrent.local";

        var result = await _digitalSignatureService.InitiateCmdSignatureAsync(documentHash, dto.PhoneNumber, userEmail);
        if (!result.Success)
            throw new InvalidOperationException($"Falha ao iniciar assinatura CMD: {result.ErrorMessage}");

        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id,
            ActorId = userId,
            Action = "SignatureRequested",
            Message = $"Assinatura CMD solicitada para {dto.PhoneNumber}.",
            EventData = result.ProcessId
        });

        lease.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        return lease.ToDto();
    }

    public async Task<LeaseDto> ConfirmSignatureAsync(Guid leaseId, Guid userId, ConfirmLeaseSignatureDto dto)
    {
        var lease = await _context.Leases
            .Include(l => l.History)
            .Include(l => l.Signatures)
            .FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        LeaseValidator.ValidateConfirmSignature(lease, userId);

        var result = await _digitalSignatureService.VerifyCmdSignatureAsync(dto.TransactionId, dto.OtpCode);
        if (!result.Success)
            throw new InvalidOperationException($"Falha na verificação da assinatura: {result.ErrorMessage}");

        var now = DateTime.UtcNow;

        // Legacy fields (Tenant/Landlord) preservados para compat
        if (userId == lease.LandlordId)
        {
            lease.LandlordSigned = true;
            lease.LandlordSignedAt = now;
            lease.LandlordSignatureRef = result.SignatureRef;
        }
        else if (userId == lease.TenantId)
        {
            lease.TenantSigned = true;
            lease.TenantSignedAt = now;
            lease.TenantSignatureRef = result.SignatureRef;
        }

        // Multi-parte: marca a row de assinatura correspondente
        var sig = lease.Signatures.FirstOrDefault(s => s.UserId == userId);
        if (sig != null)
        {
            sig.Signed = true;
            sig.SignedAt = now;
            sig.SignatureRef = result.SignatureRef;
            sig.SignatureVerified = true;
            sig.UpdatedAt = now;
        }

        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id,
            ActorId = userId,
            Action = "SignatureConfirmed",
            Message = $"Assinatura confirmada via CMD ({sig?.Role.ToString() ?? "-"}).",
            EventData = result.SignatureRef
        });

        lease.UpdatedAt = now;

        var allSigned = lease.Signatures.Count > 0
            ? lease.Signatures.All(s => s.Signed)
            : (lease.LandlordSigned && lease.TenantSigned);
        if (allSigned)
            await ActivateLeaseAsync(lease);

        await _context.SaveChangesAsync();

        if (lease.Status != LeaseStatus.AwaitingPayment)
        {
            var nextSignature = GetNextPendingSignature(lease);
            if (nextSignature != null)
            {
                await NotifySignaturePendingAsync(lease, nextSignature,
                    "Uma das partes assinou o contrato. É a tua vez de assinar.");
            }
        }

        return lease.ToDto();
    }

    private static string BuildServiceAcknowledgment(Lease lease, ApplicationContext property)
    {
        var pt = System.Globalization.CultureInfo.GetCultureInfo("pt-PT");
        var duration = lease.IsOpenEnded ? "duração indeterminada" : $"{lease.DurationMonths} meses, até {lease.EndDate:dd/MM/yyyy}";
        return string.Join("\n\n",
            $"Gestão do arrendamento na WeKaza · {lease.Id}",
            $"Imóvel em {property.Street}, {property.DoorNumber}, {property.PostalCode} {property.Municipality}.",
            $"Início previsto em {lease.StartDate:dd/MM/yyyy}, {duration}." +
                (lease.TemporaryPurpose == null ? "" : $" Confirmo a finalidade transitória — {lease.TemporaryPurpose}." +
                    (lease.IsOpenEnded ? "" : " Sem renovação automática.")),
            $"Renda mensal de {lease.MonthlyRent.ToString("C2", pt)}. A primeira renda integra o pagamento inicial. As seguintes estão previstas para o dia {lease.StartDate.Day} de cada mês ou o último dia de um mês mais curto.",
            $"Caução de {(lease.Deposit ?? 0).ToString("C2", pt)}. Rendas antecipadas — {lease.AdvanceRentMonths}. {RentSchedule.Allocation(lease)}",
            "Confirmo os dados para a gestão de pagamentos, pedidos de manutenção, comunicações e avaliações na WeKaza. A plataforma não gera uma minuta nesta modalidade. Cabe ao senhorio e ao arrendatário celebrar o contrato por escrito e cumprir as obrigações legais e fiscais. Esta confirmação não substitui o contrato de arrendamento nem constitui uma fiança.",
            "O senhorio escolhe o inquilino. A WeKaza não garante o pagamento da renda. Durante a gestão, os pagamentos de renda são processados pelos meios disponibilizados na WeKaza. Encerrar a gestão não termina o arrendamento. As partes devem acordar por escrito como continuar a pagar e verificar os movimentos em curso.",
            "As comunicações na plataforma não dispensam as formalidades legais aplicáveis às notificações." +
                (lease.HandoverDays is int days ? "\n\n" + HandoverPolicy.Terms(days) : ""));
    }

    public async Task<LeaseDto> AcceptLeaseTermsAsync(Guid leaseId, Guid userId, AcceptLeaseTermsDto dto)
    {
        using var activity = Telemetry.Source.StartActivity("LeaseStateTransition");
        activity?.SetTag("lease.id", leaseId.ToString());
        var lease = await _context.Leases
            .Include(l => l.History)
            .Include(l => l.Signatures)
            .Include(l => l.TermAcceptances)
            .FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        LeaseValidator.ValidateAcceptTerms(lease, userId);

        if (!dto.AcceptTerms)
            throw new ArgumentException("É necessário aceitar os termos para continuar.");

        if (string.IsNullOrEmpty(lease.AgreementText) || RentalDeclaration.Hash(lease.AgreementText) != dto.AcceptedDocumentHash)
            throw new ArgumentException("Os dados de gestão mudaram. Atualiza a página e confirma a versão atual.");
        var application = await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId)
            ?? throw new KeyNotFoundException("Candidatura não encontrada.");
        LeaseValidator.ValidateDeclaration(lease, application);

        var now = DateTime.UtcNow;

        // Legacy fields
        if (userId == lease.LandlordId)
        {
            lease.LandlordSigned = true;
            lease.LandlordSignedAt = now;
        }
        else if (userId == lease.TenantId)
        {
            lease.TenantSigned = true;
            lease.TenantSignedAt = now;
        }

        // Resolve role
        var role = userId == lease.LandlordId ? LeaseSignatoryRole.Landlord
            : userId == lease.TenantId ? LeaseSignatoryRole.Tenant
            : (lease.CoTenantId == userId ? LeaseSignatoryRole.CoTenant
            : LeaseSignatoryRole.Guarantor);

        _context.LeaseTermAcceptances.Add(new LeaseTermAcceptance
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            UserId = userId,
            Role = role,
            AcceptedAt = now,
            AcceptedDocumentHash = RentalDeclaration.Hash(lease.AgreementText)
        });

        // Reuse the participant sequence for management consent without verifying a signature.
        var sig = lease.Signatures.FirstOrDefault(s => s.UserId == userId);
        if (sig != null)
        {
            sig.Signed = true;
            sig.SignedAt = now;
            sig.SignatureVerified = false; // Acceptance is tracked separately from certificate verification.
            sig.UpdatedAt = now;
        }

        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id,
            ActorId = userId,
            Action = "TermsAccepted",
            Message = "Gestão na WeKaza confirmada."
        });

        lease.UpdatedAt = now;

        var allSigned = lease.Signatures.Count > 0
            ? lease.Signatures.All(s => s.Signed)
            : (lease.LandlordSigned && lease.TenantSigned);
        if (allSigned)
            await ActivateLeaseAsync(lease);

        await _context.SaveChangesAsync();

        if (lease.Status != LeaseStatus.AwaitingPayment)
        {
            var nextSignature = GetNextPendingSignature(lease);
            if (nextSignature != null)
            {
                await NotifySignaturePendingAsync(lease, nextSignature,
                    "É a tua vez de confirmar os dados para a gestão na WeKaza.");
            }
        }

        return lease.ToDto();
    }

    public async Task<LeaseDto?> GetLeaseByIdAsync(Guid leaseId, Guid userId)
    {
        var lease = await _context.Leases
            .Include(l => l.History)
            .FirstOrDefaultAsync(l => l.Id == leaseId);

        if (lease == null) return null;
        if (!IsLeaseParty(lease, userId))
            throw new UnauthorizedAccessException("Sem permissão para aceder a este arrendamento.");

        return lease.ToDto();
    }

    public async Task<LeaseDto?> GetLeaseByApplicationIdAsync(Guid applicationId, Guid userId)
    {
        var lease = await _context.Leases
            .Include(l => l.History)
            .FirstOrDefaultAsync(l => l.ApplicationId == applicationId);

        if (lease == null) return null;
        if (!IsLeaseParty(lease, userId))
            throw new UnauthorizedAccessException("Sem permissão para aceder a este arrendamento.");

        return lease.ToDto();
    }

    public async Task<LeaseSignatureStatusDto?> GetSignatureStatusAsync(Guid leaseId, Guid userId)
    {
        var lease = await _context.Leases
            .Include(l => l.Signatures)
            .Include(l => l.TermAcceptances)
            .FirstOrDefaultAsync(l => l.Id == leaseId);
        if (lease == null) return null;
        if (!IsLeaseParty(lease, userId))
            throw new UnauthorizedAccessException("Sem permissão para aceder a este arrendamento.");

        var appContext = lease.GuarantorRecordId.HasValue && !lease.GuarantorUserId.HasValue
            ? await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId)
            : null;
        var signatories = lease.Signatures.Count > 0
            ? await BuildSignatureStatusSignatoriesAsync(lease, userId, appContext)
            : await BuildLegacySignatureStatusSignatoriesAsync(lease, userId, appContext);
        var landlordSignatory = signatories.FirstOrDefault(s => s.Role == LeaseSignatoryRole.Landlord.ToString());
        var tenantSignatory = signatories.FirstOrDefault(s => s.Role == LeaseSignatoryRole.Tenant.ToString());
        var requiredSignaturesCount = signatories.Count > 0
            ? signatories.Count
            : lease.RequiredSignaturesCount > 0
                ? lease.RequiredSignaturesCount
                : 2;

        return new LeaseSignatureStatusDto
        {
            LeaseId = lease.Id,
            LandlordSigned = landlordSignatory?.Signed ?? lease.LandlordSigned,
            LandlordSignedAt = landlordSignatory?.SignedAt ?? lease.LandlordSignedAt,
            LandlordSignatureVerified = landlordSignatory?.SignatureVerified ?? lease.LandlordSignatureVerified,
            LandlordSignatureCertSubject = landlordSignatory?.SignatureCertSubject ?? lease.LandlordSignatureCertSubject,
            TenantSigned = tenantSignatory?.Signed ?? lease.TenantSigned,
            TenantSignedAt = tenantSignatory?.SignedAt ?? lease.TenantSignedAt,
            TenantSignatureVerified = tenantSignatory?.SignatureVerified ?? lease.TenantSignatureVerified,
            TenantSignatureCertSubject = tenantSignatory?.SignatureCertSubject ?? lease.TenantSignatureCertSubject,
            ContractType = lease.ContractType,
            LeaseStatus = lease.Status.ToString(),
            RequiredSignaturesCount = requiredSignaturesCount,
            SignedCount = signatories.Count(s => s.Signed),
            Signatories = signatories
        };
    }

    public async Task<byte[]> GenerateContractAsync(Guid leaseId, Guid userId)
    {
        var lease = await _context.Leases.FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        if (!IsLeaseParty(lease, userId))
            throw new UnauthorizedAccessException("Sem permissão para aceder a este contrato.");

        if (string.IsNullOrEmpty(lease.ContractFilePath) || !File.Exists(lease.ContractFilePath))
            throw new InvalidOperationException("O contrato ainda não foi gerado.");

        return await _contractGenerationService.GetContractBytesAsync(lease.ContractFilePath);
    }

    public async Task<ManagementReceiptDto> WithdrawManagementAsync(Guid leaseId, Guid userId)
    {
        var lease = await _context.Leases.SingleOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException();
        if (lease.LandlordId != userId) throw new UnauthorizedAccessException();
        if (!lease.RequiresServiceActivation || !lease.ServiceAcceptedAt.HasValue)
            throw new InvalidOperationException("Não há uma aceitação de gestão registada.");
        var existing = await _context.ManagementDocuments.FindAsync(leaseId, ManagementDocument.Withdrawal);
        if (existing != null) return existing.Receipt();

        // Record even late declarations. Eligibility and financial settlement need individual review.
        var now = DateTime.UtcNow;
        var document = ManagementDocument.Record(lease, now);
        _context.ManagementDocuments.Add(document);
        var stop = lease.Status is not (LeaseStatus.ManagementEnded or LeaseStatus.Cancelled
            or LeaseStatus.Expired or LeaseStatus.TerminatedEarly);
        const string message = "A gestão na WeKaza foi encerrada pelo senhorio. Não haverá novas cobranças automáticas. " +
            "O encerramento não termina o arrendamento nem decide o destino da caução. " +
            "Verifiquem os movimentos em curso e acordem por escrito como proceder.";
        lease.BillingVersion = Guid.NewGuid();
        lease.UpdatedAt = now;
        if (stop)
        {
            lease.Status = LeaseStatus.ManagementEnded;
            lease.ManagementEndedAt = now;
            _context.LeaseHistories.Add(new LeaseHistory
            {
                LeaseId = leaseId, ActorId = userId, Action = "ManagementEnded", Message = message
            });
        }
        try { await _context.SaveChangesAsync(); }
        catch (DbUpdateException)
        {
            var concurrent = await _context.ManagementDocuments.AsNoTracking().SingleOrDefaultAsync(d =>
                d.LeaseId == leaseId && d.LandlordId == userId && d.Kind == ManagementDocument.Withdrawal);
            if (concurrent == null) throw;
            return concurrent.Receipt();
        }

        await ManagementEmailJob.DispatchAsync(_context, document, _userService, _emailService, _managementLogger);
        if (lease.ServiceIntentId != null && !lease.ServicePaidAt.HasValue)
        {
            try { _backgroundJobs.Enqueue<IStripePaymentService>(p => p.CancelWithdrawnActivationAsync(leaseId)); }
            catch (Exception ex) { _managementLogger.LogError(ex, "Pending activation requires review for {LeaseId}", leaseId); }
        }
        if (stop)
        {
            try
            {
                await _notificationService.SendNotificationAsync(lease.TenantId, "lease", message, lease.Id);
                await NotifyExtraPartiesAsync(lease, userId, "lease", message);
            }
            catch (Exception ex) { _managementLogger.LogWarning(ex, "Management closure notification failed for {LeaseId}", leaseId); }
        }
        return document.Receipt();
    }

    public async Task<LeaseDto> EndManagementAsync(Guid leaseId, Guid userId)
    {
        var lease = await _context.Leases.Include(l => l.History).SingleOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");
        if (lease.LandlordId != userId) throw new UnauthorizedAccessException();
        if (lease.Status == LeaseStatus.ManagementEnded) return lease.ToDto();
        if (lease.Status != LeaseStatus.Active)
            throw new InvalidOperationException("Só é possível encerrar uma gestão ativa.");

        // Do not change the legal term, occupancy, application, disputes or past transactions.
        const string message = "O senhorio encerrou a gestão na WeKaza. O arrendamento mantém-se. " +
            "Não haverá novas cobranças automáticas. Verifiquem os movimentos em curso, os prazos e a caução " +
            "e acordem por escrito como continuar a pagar a renda. O histórico mantém-se disponível na candidatura.";
        lease.Status = LeaseStatus.ManagementEnded;
        lease.ManagementEndedAt = DateTime.UtcNow;
        lease.UpdatedAt = lease.ManagementEndedAt.Value;
        lease.BillingVersion = Guid.NewGuid();
        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id, ActorId = userId, Action = "ManagementEnded", Message = message
        });
        await _context.SaveChangesAsync();
        await _notificationService.SendNotificationAsync(lease.TenantId, "lease", message, lease.Id);
        await NotifyExtraPartiesAsync(lease, userId, "lease", message);
        return lease.ToDto();
    }

    public async Task<LeaseDto> CancelLeaseAsync(Guid leaseId, Guid userId, CancelLeaseDto dto)
    {
        using var activity = Telemetry.Source.StartActivity("LeaseStateTransition");
        activity?.SetTag("lease.id", leaseId.ToString());
        activity?.SetTag("lease.new_status", "Cancelled");
        var lease = await _context.Leases
            .Include(l => l.History)
            .FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        LeaseValidator.ValidateCancel(lease, userId);
        if (lease.Status == LeaseStatus.AwaitingServiceActivation && lease.ServiceIntentId != null)
        {
            // Invalidate any checkout already open in another tab before releasing the application.
            var intents = new Stripe.PaymentIntentService();
            var intent = await intents.GetAsync(lease.ServiceIntentId);
            if (intent.Status is "succeeded" or "processing")
                throw new InvalidOperationException("Confirma o pagamento da ativação antes de cancelar.");
            if (intent.Status != "canceled")
                await intents.CancelAsync(intent.Id);
        }

        lease.Status = LeaseStatus.Cancelled;
        lease.UpdatedAt = DateTime.UtcNow;

        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id,
            ActorId = userId,
            Action = "LeaseCancelled",
            Message = dto.Reason
        });

        await _context.SaveChangesAsync();

        await _catalogAccess.UpdateApplicationStatusAsync(lease.ApplicationId, (int)ApplicationStatus.Rejected, userId,
            "Arrendamento Cancelado", dto.Reason);

        var recipientId = userId == lease.LandlordId ? lease.TenantId : lease.LandlordId;
        await _notificationService.SendNotificationAsync(recipientId, "lease",
            "O procedimento de arrendamento foi cancelado.", lease.Id);

        return lease.ToDto();
    }

    public async Task<IEnumerable<LeaseDto>> GetLeasesForTenantAsync(Guid tenantId)
    {
        var leases = await _context.Leases
            .Include(l => l.History)
            .Where(l => l.TenantId == tenantId
                        || l.CoTenantId == tenantId
                        || l.GuarantorUserId == tenantId)
            .OrderByDescending(l => l.CreatedAt)
            .ToListAsync();

        return leases.Select(l => l.ToDto());
    }

    // ---- Upload Sequencial de PDF Assinado ----

    public async Task<LeaseDto> UploadSignedContractAsync(Guid leaseId, Guid userId, byte[] pdfBytes, string originalFileName)
    {
        var lease = await _context.Leases
            .Include(l => l.History)
            .Include(l => l.Signatures)
            .FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        if (!IsLeaseParty(lease, userId))
            throw new UnauthorizedAccessException("Sem permissão para fazer upload neste arrendamento.");

        var now = DateTime.UtcNow;

        if (lease.ExternalSigningRequestId != null)
            throw new InvalidOperationException("Já existe uma assinatura integrada em curso.");
        lease.SignatureProvider = null;
        var expectedRole = GetExpectedUploadRole(lease.Status)
            ?? throw new InvalidOperationException($"Este arrendamento não está numa fase de upload de assinatura (estado atual: {lease.Status}).");
        var signature = lease.Signatures
            .Where(s => !s.Signed)
            .OrderBy(s => s.SequenceOrder)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("Todas as partes já assinaram este contrato.");

        if (signature.Role != expectedRole || signature.UserId != userId)
            throw new UnauthorizedAccessException("Este contrato tem de ser assinado pela próxima parte definida na sequência.");

        var expectedSignatureCount = signature.SequenceOrder;
        var verification = await _signedPdfVerification.VerifySignaturesAsync(pdfBytes, expectedSignatureCount);
        if (!verification.IsValid)
            throw new InvalidOperationException($"O documento não contém as assinaturas esperadas. {verification.ErrorMessage}");

        var baseHash = verification.PreSignatureDocumentHashes.ElementAtOrDefault(expectedSignatureCount - 1);
        var expectedBaseHash = signature.SequenceOrder == 1
            ? lease.ContractFileHash
            : lease.Signatures
                .Where(s => s.SequenceOrder == signature.SequenceOrder - 1)
                .Select(s => s.SignedFileHash)
                .FirstOrDefault();
        if (!string.IsNullOrEmpty(expectedBaseHash)
            && !string.IsNullOrEmpty(baseHash)
            && baseHash != expectedBaseHash)
        {
            throw new InvalidOperationException("O documento que assinou não corresponde à versão anterior do contrato.");
        }

        var path = SaveSignedPdf(pdfBytes, lease.Id, signature.Role.ToString().ToLowerInvariant(), originalFileName);
        var signedFileHash = Convert.ToBase64String(SHA256.HashData(pdfBytes));
        var certSubject = verification.Signatures.ElementAtOrDefault(expectedSignatureCount - 1)?.CertificateSubject
            ?? verification.Signatures.LastOrDefault()?.CertificateSubject;

        signature.Signed = true;
        signature.SignedAt = now;
        signature.SignedFilePath = path;
        signature.SignedFileHash = signedFileHash;
        signature.SignatureCertSubject = certSubject;
        signature.SignatureVerified = true;
        signature.UpdatedAt = now;

        if (signature.Role == LeaseSignatoryRole.Landlord)
        {
            lease.LandlordSignedFilePath = path;
            lease.LandlordSignedFileHash = signedFileHash;
            lease.LandlordSigned = true;
            lease.LandlordSignedAt = now;
            lease.LandlordSignatureVerified = true;
            lease.LandlordSignatureCertSubject = certSubject;
        }
        else if (signature.Role == LeaseSignatoryRole.Tenant)
        {
            lease.TenantSignedFilePath = path;
            lease.TenantSigned = true;
            lease.TenantSignedAt = now;
            lease.TenantSignatureVerified = true;
            lease.TenantSignatureCertSubject = certSubject;
        }

        lease.ContractFilePath = path;
        lease.UpdatedAt = now;
        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id,
            ActorId = userId,
            Action = "ContractUploaded",
            Message = $"{signature.Role} fez upload do contrato assinado. Cert: {certSubject}"
        });

        var nextSignature = GetNextPendingSignature(lease);
        if (nextSignature == null)
        {
            await ActivateLeaseAsync(lease);
        }
        else
        {
            lease.Status = GetPendingUploadStatus(nextSignature.Role);
            await _catalogAccess.UpdateApplicationStatusAsync(lease.ApplicationId, (int)ApplicationStatus.ContractPendingSignature, userId,
                "Contrato Parcialmente Assinado",
                $"Aguarda assinatura de {nextSignature.Role}.");

            await NotifySignaturePendingAsync(lease, nextSignature,
                "A parte anterior assinou o contrato. Descarrega, assina com a tua Chave Móvel Digital e faz upload.");
        }

        await _context.SaveChangesAsync();
        return lease.ToDto();
    }

    public async Task<byte[]?> GetLandlordSignedContractAsync(Guid leaseId, Guid userId)
    {
        var lease = await _context.Leases.FirstOrDefaultAsync(l => l.Id == leaseId);
        if (lease == null) return null;
        if (userId != lease.TenantId && userId != lease.LandlordId)
            throw new UnauthorizedAccessException("Sem permissão.");
        if (string.IsNullOrEmpty(lease.LandlordSignedFilePath) || !File.Exists(lease.LandlordSignedFilePath))
            return null;
        return await File.ReadAllBytesAsync(lease.LandlordSignedFilePath);
    }

    private static string SaveSignedPdf(byte[] pdfBytes, Guid leaseId, string party, string originalFileName)
    {
        var dir = Path.Combine("contracts", "signed", leaseId.ToString());
        Directory.CreateDirectory(dir);
        var fileName = $"{party}_{DateTime.UtcNow:yyyyMMddHHmmss}.pdf";
        var path = Path.Combine(dir, fileName);
        File.WriteAllBytes(path, pdfBytes);
        return path;
    }

    private static LeaseSignatoryRole? GetExpectedUploadRole(LeaseStatus status)
        => status switch
        {
            LeaseStatus.PendingLandlordSignature => LeaseSignatoryRole.Landlord,
            LeaseStatus.PendingTenantSignature => LeaseSignatoryRole.Tenant,
            LeaseStatus.PendingCoTenantSignature => LeaseSignatoryRole.CoTenant,
            LeaseStatus.PendingGuarantorSignature => LeaseSignatoryRole.Guarantor,
            _ => null
        };

    private static LeaseStatus GetPendingUploadStatus(LeaseSignatoryRole role)
        => role switch
        {
            LeaseSignatoryRole.Landlord => LeaseStatus.PendingLandlordSignature,
            LeaseSignatoryRole.Tenant => LeaseStatus.PendingTenantSignature,
            LeaseSignatoryRole.CoTenant => LeaseStatus.PendingCoTenantSignature,
            LeaseSignatoryRole.Guarantor => LeaseStatus.PendingGuarantorSignature,
            _ => LeaseStatus.PendingTenantSignature
        };

    private static LeaseSignature? GetNextPendingSignature(Lease lease)
        => lease.Signatures
            .Where(s => !s.Signed)
            .OrderBy(s => s.SequenceOrder)
            .FirstOrDefault();

    private async Task ActivateLeaseAsync(Lease lease)
    {
        lease.Status = LeaseStatus.AwaitingPayment;
        if (lease.ContractType == "Official") lease.ContractSignedAt = DateTime.UtcNow;

        var initialPaymentAmount = CalculateInitialPaymentAmount(lease);

        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id,
            ActorId = Guid.Empty,
            Action = "AwaitingPayment",
            Message = lease.ContractType == "Official" ? "Contrato assinado. Aguarda pagamento inicial." : "Gestão confirmada. Aguarda pagamento inicial."
        });

        await _catalogAccess.UpdateApplicationStatusAsync(lease.ApplicationId, (int)ApplicationStatus.AwaitingPayment, Guid.Empty,
            "Aguarda Pagamento",
            "O inquilino deve efetuar o pagamento inicial para ativar a gestão do arrendamento.");

        await _notificationService.SendNotificationAsync(lease.TenantId, "payment",
            "O contrato foi aceite por ambas as partes. Efetua o pagamento inicial para ativar o arrendamento.", lease.Id);
        await _notificationService.SendNotificationAsync(lease.LandlordId, "payment",
            "O contrato foi aceite por ambas as partes. Aguarda o pagamento inicial do inquilino.", lease.Id);

        // Check if tenant has a saved payment method — if not, send a dedicated notification
        var hasPaymentMethod = await _context.TenantPaymentMethods
            .AnyAsync(pm => pm.UserId == lease.TenantId && pm.IsDefault);
        if (!hasPaymentMethod)
        {
            await _notificationService.SendNotificationAsync(
                lease.TenantId,
                "payment",
                "Adiciona um método de pagamento para que a cobrança da renda mensal seja automática.",
                lease.Id);
        }

        await TrySendInitialPaymentRequiredEmailAsync(lease, lease.TenantId, initialPaymentAmount, "pendente de pagamento");
        await TrySendInitialPaymentRequiredEmailAsync(lease, lease.LandlordId, initialPaymentAmount, "aguarda pagamento inicial");

        if (lease.CoTenantId.HasValue)
            await TrySendInitialPaymentRequiredEmailAsync(lease, lease.CoTenantId.Value, initialPaymentAmount, "aguarda pagamento inicial");
        if (lease.GuarantorUserId.HasValue)
            await TrySendInitialPaymentRequiredEmailAsync(lease, lease.GuarantorUserId.Value, initialPaymentAmount, "aguarda pagamento inicial");

        await NotifyExtraPartiesAsync(
            lease,
            Guid.Empty,
            "payment",
            "O arrendamento passou à fase de pagamento inicial.");
    }

    private async Task ValidateNewContractRentCapAsync(ApplicationContext application)
    {
        if (application.RentDeclarationId == null)
            throw new ArgumentException("É necessária a declaração do senhorio para iniciar o arrendamento.");

        // Only use recorded leases. Optional simulations never enter this workflow.
        var now = DateTime.UtcNow;
        if (now.Year > 2029) return;

        var generalLimit = InitialRentLimit.GeneralLimit(application.Municipality, application.District, application.Typology);
        if (application.Price <= generalLimit) return;

        var endedLeases = await _context.Leases
            .AsNoTracking()
            .Where(l => l.PropertyId == application.PropertyId
                && (l.Status == LeaseStatus.Expired || l.Status == LeaseStatus.TerminatedEarly))
            .ToListAsync();

        // The property must have a qualifying contract. The last rent may
        // come from a later contract on the same property.
        if (!endedLeases.Any(l => InitialRentLimit.QualifyingContract(l.ContractSignedAt ?? l.StartDate)))
            return;

        var priorLease = endedLeases.OrderByDescending(GetEffectiveLeaseEndDate).First();
        var lastAppliedIncrease = await _context.RentIncreaseRequests
            .AsNoTracking()
            .Where(r => r.LeaseId == priorLease.Id && r.Applied)
            .OrderByDescending(r => r.CoefficientYear)
            .FirstOrDefaultAsync();

        var lastUpdate = lastAppliedIncrease?.EffectiveDate ?? priorLease.StartDate;
        var lastYear = lastAppliedIncrease?.CoefficientYear ?? lastUpdate.Year;
        var omitted = RentEstimator.OmittedMultiplier(DateOnly.FromDateTime(lastUpdate),
            DateOnly.FromDateTime(GetEffectiveLeaseEndDate(priorLease)), DateOnly.FromDateTime(now), lastYear, _ineCoefficientService);
        LeaseValidator.ValidateNewContractRentCap(application.Price, priorLease.MonthlyRent, omitted);
    }

    private static DateTime GetEffectiveLeaseEndDate(Lease lease)
    {
        if (lease.IsOpenEnded)
            return lease.UpdatedAt ?? lease.CreatedAt;

        if (lease.Status == LeaseStatus.TerminatedEarly
            && lease.UpdatedAt.HasValue
            && lease.UpdatedAt.Value < lease.EndDate)
        {
            return lease.UpdatedAt.Value;
        }

        return lease.EndDate;
    }

    /// <summary>
    /// Determina se o utilizador é uma das partes do arrendamento (senhorio, inquilino,
    /// co-inquilino ou fiador).
    /// </summary>
    private static bool IsLeaseParty(Lease lease, Guid userId)
        => userId == lease.LandlordId
           || userId == lease.TenantId
           || (lease.CoTenantId.HasValue && lease.CoTenantId.Value == userId)
           || (lease.GuarantorUserId.HasValue && lease.GuarantorUserId.Value == userId)
           || (!lease.GuarantorUserId.HasValue && lease.GuarantorRecordId == userId);

    private async Task<List<LeaseSignatoryDto>> BuildSignatureStatusSignatoriesAsync(Lease lease, Guid userId, ApplicationContext? appContext)
    {
        var signatories = new List<LeaseSignatoryDto>();

        foreach (var signature in lease.Signatures.OrderBy(s => s.SequenceOrder))
        {
            signatories.Add(await BuildSignatoryDtoAsync(
                lease,
                signature.UserId,
                signature.Role,
                signature.SequenceOrder,
                signature.Signed,
                signature.SignedAt,
                signature.SignatureVerified,
                signature.SignatureCertSubject,
                userId,
                appContext,
                useAcceptedTermsAsSignatureFallback: false));
        }

        return signatories;
    }

    private async Task<List<LeaseSignatoryDto>> BuildLegacySignatureStatusSignatoriesAsync(Lease lease, Guid userId, ApplicationContext? appContext)
    {
        var signatories = new List<LeaseSignatoryDto>();
        var sequence = 1;

        signatories.Add(await BuildSignatoryDtoAsync(
            lease,
            lease.LandlordId,
            LeaseSignatoryRole.Landlord,
            sequence++,
            lease.LandlordSigned,
            lease.LandlordSignedAt,
            lease.LandlordSignatureVerified,
            lease.LandlordSignatureCertSubject,
            userId,
            appContext,
            useAcceptedTermsAsSignatureFallback: true));

        signatories.Add(await BuildSignatoryDtoAsync(
            lease,
            lease.TenantId,
            LeaseSignatoryRole.Tenant,
            sequence++,
            lease.TenantSigned,
            lease.TenantSignedAt,
            lease.TenantSignatureVerified,
            lease.TenantSignatureCertSubject,
            userId,
            appContext,
            useAcceptedTermsAsSignatureFallback: true));

        if (lease.CoTenantId.HasValue)
        {
            signatories.Add(await BuildSignatoryDtoAsync(
                lease,
                lease.CoTenantId.Value,
                LeaseSignatoryRole.CoTenant,
                sequence++,
                false,
                null,
                false,
                null,
                userId,
                appContext,
                useAcceptedTermsAsSignatureFallback: true));
        }

        var guarantorId = lease.GuarantorUserId ?? lease.GuarantorRecordId;
        if (guarantorId.HasValue)
        {
            signatories.Add(await BuildSignatoryDtoAsync(
                lease,
                guarantorId.Value,
                LeaseSignatoryRole.Guarantor,
                sequence,
                false,
                null,
                false,
                null,
                userId,
                appContext,
                useAcceptedTermsAsSignatureFallback: true));
        }

        return signatories;
    }

    private async Task<LeaseSignatoryDto> BuildSignatoryDtoAsync(
        Lease lease,
        Guid signatoryUserId,
        LeaseSignatoryRole role,
        int sequenceOrder,
        bool signed,
        DateTime? signedAt,
        bool signatureVerified,
        string? signatureCertSubject,
        Guid userId,
        ApplicationContext? appContext,
        bool useAcceptedTermsAsSignatureFallback = false)
    {
        var acceptedTermsAt = lease.TermAcceptances.FirstOrDefault(t => t.UserId == signatoryUserId)?.AcceptedAt;
        var isGuestGuarantor = role == LeaseSignatoryRole.Guarantor
            && lease.GuarantorRecordId.HasValue
            && lease.GuarantorRecordId.Value == signatoryUserId
            && !lease.GuarantorUserId.HasValue;
        var profile = isGuestGuarantor ? null : await _userService.GetPublicProfileAsync(signatoryUserId, userId);
        var effectiveSigned = signed || (useAcceptedTermsAsSignatureFallback && acceptedTermsAt.HasValue);
        var effectiveSignedAt = effectiveSigned ? signedAt ?? acceptedTermsAt : null;
        var effectiveSignatureVerified = lease.ContractType == "Official" && signatureVerified;

        return new LeaseSignatoryDto
        {
            UserId = signatoryUserId,
            Name = isGuestGuarantor ? appContext?.GuarantorGuestName ?? "Fiador" : profile?.Name ?? role.ToString(),
            AvatarUrl = profile?.ProfilePictureUrl,
            Role = role.ToString(),
            SequenceOrder = sequenceOrder,
            Signed = effectiveSigned,
            SignedAt = effectiveSignedAt,
            SignatureVerified = effectiveSignatureVerified,
            SignatureCertSubject = signatureCertSubject,
            AcceptedTermsAt = acceptedTermsAt
        };
    }

    /// <summary>
    /// Notifica co-candidato e fiador (se existirem) com uma mensagem comum.
    /// </summary>
    private async Task NotifyExtraPartiesAsync(Lease lease, Guid actorId, string type, string message)
    {
        if (lease.CoTenantId.HasValue && lease.CoTenantId.Value != actorId)
        {
            await _notificationService.SendNotificationAsync(lease.CoTenantId.Value, type, message, lease.Id);
        }
        if (lease.GuarantorUserId.HasValue && lease.GuarantorUserId.Value != actorId)
        {
            await _notificationService.SendNotificationAsync(lease.GuarantorUserId.Value, type, message, lease.Id);
        }
                else if (lease.GuarantorRecordId.HasValue && lease.GuarantorRecordId.Value != actorId)
                {
                        var appContext = await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId);
                        if (!string.IsNullOrWhiteSpace(appContext?.GuarantorGuestEmail) && !string.IsNullOrWhiteSpace(appContext.GuarantorGuestAccessToken))
                        {
                                var renderedTemplate = await _communicationContentService.RenderEmailTemplateAsync(
                                    CommunicationEmailTemplateKeys.LeaseGuarantorContractUpdated,
                                    new Dictionary<string, string?>
                                    {
                                        ["GuestAccessUrl"] = null,
                                        ["MessageBody"] = message
                                    });
                                await _emailService.SendEmailAsync(appContext.GuarantorGuestEmail, renderedTemplate.Subject, renderedTemplate.BodyHtml);
                        }
                }
    }

        private async Task NotifySignaturePendingAsync(Lease lease, LeaseSignature signature, string message)
        {
                if (signature.Role == LeaseSignatoryRole.Guarantor && lease.GuarantorRecordId.HasValue && lease.GuarantorRecordId.Value == signature.UserId && !lease.GuarantorUserId.HasValue)
                {
                        var appContext = await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId);
                        if (!string.IsNullOrWhiteSpace(appContext?.GuarantorGuestEmail) && !string.IsNullOrWhiteSpace(appContext.GuarantorGuestAccessToken))
                        {
                                var renderedTemplate = await _communicationContentService.RenderEmailTemplateAsync(
                                    CommunicationEmailTemplateKeys.LeaseGuarantorSignaturePending,
                                    new Dictionary<string, string?>
                                    {
                                        ["GuestAccessUrl"] = null,
                                        ["MessageBody"] = message
                                    });
                                await _emailService.SendEmailAsync(appContext.GuarantorGuestEmail, renderedTemplate.Subject, renderedTemplate.BodyHtml);
                        }
                        return;
                }

                    await _notificationService.SendNotificationAsync(signature.UserId, "lease", message, lease.Id);
                    await TrySendSignaturePendingEmailAsync(lease, signature, message);
        }

                private async Task TrySendSignaturePendingEmailAsync(Lease lease, LeaseSignature signature, string message)
                {
                    var recipient = await _userService.GetProfileAsync(signature.UserId);
                    if (recipient is null || string.IsNullOrWhiteSpace(recipient.Email))
                        return;

                    var appContext = await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId);
                    var renderedTemplate = await _communicationContentService.RenderEmailTemplateAsync(
                        CommunicationEmailTemplateKeys.LeaseSignaturePending,
                        new Dictionary<string, string?>
                        {
                        ["SignerRoleLabel"] = DescribeSignatoryRole(signature.Role),
                        ["PropertyTitle"] = appContext?.PropertyTitle ?? "contrato de arrendamento",
                        ["MessageBody"] = message,
                        ["LeaseUrl"] = BuildAuthenticatedLeaseUrl(signature.UserId, lease.Id)
                        });

                    await _emailService.SendEmailAsync(recipient.Email, renderedTemplate.Subject, renderedTemplate.BodyHtml);
                }

                private async Task TrySendInitialPaymentRequiredEmailAsync(Lease lease, Guid recipientId, decimal amount, string paymentStatusLabel)
                {
                    var recipient = await _userService.GetProfileAsync(recipientId);
                    if (recipient is null || string.IsNullOrWhiteSpace(recipient.Email))
                        return;

                    var appContext = await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId);
                    var renderedTemplate = await _communicationContentService.RenderEmailTemplateAsync(
                        CommunicationEmailTemplateKeys.PaymentInitialRequired,
                        new Dictionary<string, string?>
                        {
                        ["PropertyTitle"] = appContext?.PropertyTitle ?? "contrato de arrendamento",
                        ["PaymentAmount"] = amount.ToString("C2", System.Globalization.CultureInfo.GetCultureInfo("pt-PT")),
                        ["PaymentTypeLabel"] = "pagamento inicial",
                        ["PaymentStatusLabel"] = paymentStatusLabel,
                        ["LeaseUrl"] = BuildAuthenticatedLeaseUrl(recipientId, lease.Id)
                        });

                    await _emailService.SendEmailAsync(recipient.Email, renderedTemplate.Subject, renderedTemplate.BodyHtml);
                }

                private decimal CalculateInitialPaymentAmount(Lease lease)
                    => lease.MonthlyRent + (lease.MonthlyRent * lease.AdvanceRentMonths) + (lease.Deposit ?? 0m);

                private string BuildAuthenticatedLeaseUrl(Guid recipientId, Guid leaseId)
                {
                    var frontendBaseUrl = _configuration?["Frontend:BaseUrl"]
                        ?? _configuration?["App:FrontendBaseUrl"]
                        ?? "http://localhost:5173";

                    return $"{frontendBaseUrl.TrimEnd('/')}/contracts";
                }

                private static string DescribeSignatoryRole(LeaseSignatoryRole role)
                    => role switch
                    {
                        LeaseSignatoryRole.Landlord => "senhorio",
                        LeaseSignatoryRole.Tenant => "inquilino",
                        LeaseSignatoryRole.CoTenant => "co-inquilino",
                        LeaseSignatoryRole.Guarantor => "fiador",
                        _ => "parte responsável"
                    };

        private string BuildGuestUrl(string token)
        {
                var frontendBaseUrl = _configuration?["Frontend:BaseUrl"]
                    ?? _configuration?["App:FrontendBaseUrl"]
                    ?? "http://localhost:5173";

                return $"{frontendBaseUrl.TrimEnd('/')}/guarantor/guest/{token}";
        }

        private static string BuildGuestLeaseEmail(string title, string message, string url)
                => $"""
                   <p style="margin:0 0 10px;font-size:12px;line-height:1.4;letter-spacing:1.8px;text-transform:uppercase;font-weight:700;color:#a65710">{title}</p>
                   <p style="margin:0 0 16px;font-size:15px;line-height:1.7;color:#334155">{message}</p>
                   <table role="presentation" width="100%" cellspacing="0" cellpadding="0" border="0" style="border-collapse:collapse;margin:0 0 22px;mso-table-lspace:0pt;mso-table-rspace:0pt">
                       <tr>
                           <td style="padding:18px 20px;background-color:#f7f3ee;background-image:linear-gradient(90deg,#fff7ef 0%,#f3fbf9 100%);border:1px solid #e5d6c6;border-radius:20px">
                               <p style="margin:0 0 8px;font-size:12px;line-height:1.4;letter-spacing:1.6px;text-transform:uppercase;font-weight:700;color:#1e6b66">Área segura de fiador</p>
                               <p style="margin:0;font-size:14px;line-height:1.7;color:#475569">Abre a tua área segura para acompanhar o estado do contrato e concluir o próximo passo.</p>
                           </td>
                       </tr>
                   </table>
                   <table role="presentation" cellspacing="0" cellpadding="0" border="0" style="border-collapse:collapse;margin:0 0 20px;mso-table-lspace:0pt;mso-table-rspace:0pt">
                       <tr>
                           <td align="center" bgcolor="#1e6b66" style="border-radius:14px;background-color:#1e6b66;background-image:linear-gradient(135deg,#a65710 0%,#f2a04b 24%,#1e6b66 68%,#41b0a8 100%)">
                               <a href="{url}" style="display:inline-block;padding:13px 20px;color:#ffffff;text-decoration:none;font-weight:700;font-size:15px;line-height:1.2;border-radius:14px">Abrir área de fiador</a>
                           </td>
                       </tr>
                   </table>
                   <p style="margin:0;font-size:12px;line-height:1.6;color:#64748b">Se o botão não funcionar, copia este endereço:<br /><span style="word-break:break-all;color:#334155">{url}</span></p>
                   """;
}
