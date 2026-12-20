using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared;
using TrustRent.Shared.Contracts.DTOs;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

using TrustRent.Modules.Leasing.Storage;

namespace TrustRent.Modules.Leasing.Services;

public interface ISigningProviderService
{
    /// <summary>
    /// Initiate or resume embedded signing for a lease. Returns the embedded signing URL
    /// for the current signer.
    /// </summary>
    Task<EmbeddedSigningDto> InitiateEmbeddedSigningAsync(Guid leaseId, Guid userId, SigningAcceptance acceptance);

    /// <summary>
    /// Handle a webhook event from a signing provider when a signer completes.
    /// Only download the final export after all provider recipients have signed.
    /// </summary>
    Task HandleSignerCompletedAsync(string externalRequestId, string signerEmail, string? externalSignerId = null);

    /// <summary>
    /// Handle a generic webhook event from a signing provider.
    /// Authenticate delivery before reading the current provider state.
    /// </summary>
    Task RefreshAsync(Guid leaseId, Guid userId);
    Task HandleWebhookAsync(string providerName, string requestBody, string signatureHeader);

}

public class SigningProviderService : ISigningProviderService
{
    private readonly MutualExitWorkflow? _exits;
    private readonly ISigningProvider _provider;
    private readonly LeasingDbContext _db;
    private readonly IOwnerSigningEvents? _mandates;
    private readonly ICatalogAccessService _catalogAccess;
    private readonly IContractGenerationService _contractGenerationService;
    private readonly ISignedPdfVerificationService _verification;
    private readonly IUserService _userService;
    private readonly IDeliveryGate? _delivery;
    private readonly DocumentArchive? _archive;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SigningProviderService> _logger;

    public SigningProviderService(
        ISigningProvider provider,
        LeasingDbContext db,
        ICatalogAccessService catalogAccess,
        IContractGenerationService contractGenerationService,
        ISignedPdfVerificationService verification,
        IUserService userService,
        IConfiguration configuration,
        ILogger<SigningProviderService> logger,
        DocumentArchive? archive = null, IDeliveryGate? delivery = null, MutualExitWorkflow? exits = null,
        IOwnerSigningEvents? mandates = null)
    {
        _mandates = mandates;
        _exits = exits;
        _delivery = delivery;
        _archive = archive;
        _provider = provider;
        _db = db;
        _catalogAccess = catalogAccess;
        _contractGenerationService = contractGenerationService;
        _verification = verification;
        _userService = userService;
        _configuration = configuration;
        _logger = logger;
    }

    public static bool CanRequestPin(Lease lease, Guid userId)
    {
        var next = lease.Signatures.OrderBy(s => s.SequenceOrder).FirstOrDefault(s => !s.Signed);
        return lease.ContractType == "Official" && lease.SignatureProvider == "Documenso" &&
            next != null && next.UserId == userId && next.Role == GetExpectedUploadRole(lease.Status) &&
            next.VerificationError is not ("Rejected" or "Expired" or "Review");
    }

    public async Task<EmbeddedSigningDto> InitiateEmbeddedSigningAsync(Guid leaseId, Guid userId, SigningAcceptance acceptance)
    {
        var acceptedAtUtc = DateTime.UtcNow;
        // Serialize first issue across API instances. Never send a second envelope on a concurrent resume.
        await using var tx = _db.Database.IsNpgsql() ? await _db.Database.BeginTransactionAsync() : null;
        if (tx != null)
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({BitConverter.ToInt64(leaseId.ToByteArray())})");
        var lease = await _db.Leases
            .Include(l => l.Signatures)
            .FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        if (!acceptance.Matches(lease.ContractFileHash))
            throw new InvalidOperationException(SigningConvention.Error);

        // Validate: user is the expected signer for the current status
        var expectedRole = GetExpectedUploadRole(lease.Status);
        if (expectedRole == null)
            throw new InvalidOperationException("O contrato não está numa fase de assinatura.");

        var signature = lease.Signatures
            .FirstOrDefault(s => s.UserId == userId && s.Role == expectedRole.Value);
        if (signature == null)
            throw new UnauthorizedAccessException("Não és o signatário esperado para esta fase.");
        await RequireAuthorityAsync(lease);

        if (lease.ContractType != "Official" || lease.Signatures.OrderBy(s => s.SequenceOrder).FirstOrDefault(s => !s.Signed) != signature ||
            (lease.SignatureProvider != null && lease.SignatureProvider != _provider.Name))
            throw new InvalidOperationException("O pedido não corresponde à etapa de assinatura.");
        if (signature.Signed)
            throw new InvalidOperationException("Já assinaste este contrato.");

        if (lease.Signatures.Count != lease.RequiredSignaturesCount || signature.VerificationError is "Expired" or "Rejected" or "Review")
            throw new InvalidOperationException("O pedido está encerrado ou incompleto. Contacta o apoio.");
        var contractPdf = await ReadOriginalAsync(lease);
        // If no external request has been created yet, initiate one
        if (string.IsNullOrEmpty(lease.ExternalSigningRequestId))
        {
            if (lease.Signatures.Any(s => s.Signed))
                throw new InvalidOperationException("Continua com o método de assinatura já iniciado.");
            // Resolve actual name and email from UserService for each signer.
            // Sequential awaits are required: UserService reads through the SAME scoped
            // IdentityDbContext (UnitOfWork -> UserRepository), and EF Core DbContext is
            // not thread-safe — concurrent GetProfileDtoAsync calls throw "A second operation
            // was started on this context instance before a previous operation completed".
            // Resolve the ordered roster sequentially
            // and keeps the exact recipient order.
            var orderedSignatures = lease.Signatures
                .OrderBy(s => s.SequenceOrder)
                .ToList();

            var resolvedSigners = new List<(LeaseSignature Signature, string Email, string Name)>(orderedSignatures.Count);
            foreach (var signerSignature in orderedSignatures)
            {
                var recipient = await RecipientAsync(lease, signerSignature);
                if (resolvedSigners.Any(s => StringComparer.OrdinalIgnoreCase.Equals(s.Email, recipient.Email)))
                    throw new InvalidOperationException("Cada signatário necessita de um email próprio.");
                resolvedSigners.Add((signerSignature, recipient.Email, recipient.Name));
            }

            var signers = resolvedSigners
                .Select(rs => new SignerInfo(
                    rs.Signature.UserId,
                    rs.Email,
                    rs.Name,
                    rs.Signature.Role,
                    rs.Signature.SequenceOrder))
                .ToList();

            if (string.IsNullOrWhiteSpace(_configuration[$"ElectronicSignature:{_provider.Name}:WebhookSecret"]))
                throw new InvalidOperationException("A assinatura integrada está indisponível. Contacta o apoio.");

            var timestampPin = _configuration["ElectronicSignature:Documenso:TimestampSignerSha256"]?.Trim();
            if (!string.IsNullOrEmpty(timestampPin) && (timestampPin.Length != 64 || !timestampPin.All(Uri.IsHexDigit)))
                throw new InvalidOperationException("A configuração do selo temporal é inválida.");

            var configuredSeal = _configuration["ElectronicSignature:Documenso:SealSha256"]?.Trim();
            if (_provider is DocumensoSigningProvider &&
                (configuredSeal is not { Length: 64 } || !configuredSeal.All(Uri.IsHexDigit)))
                throw new InvalidOperationException("O certificado do serviço de assinatura não está configurado.");

            if (_delivery != null)
                await _delivery.RequireBeforeStartAsync(lease.ApplicationId, lease.Id);
            var result = await _provider.InitiateSigningAsync(
                contractPdf,
                $"Contrato de Arrendamento - {leaseId}",
                signers);

            if (string.IsNullOrWhiteSpace(result.ExternalRequestId) || result.RecipientIds?.Count != signers.Count ||
                result.RecipientIds.Values.Distinct().Count() != signers.Count ||
                resolvedSigners.Any(rs => !result.RecipientIds.TryGetValue(rs.Email, out var id) || string.IsNullOrWhiteSpace(id)))
                throw new InvalidOperationException("O prestador não confirmou todos os signatários.");
            lease.SignatureProvider = _provider.Name;
            lease.BillingVersion = Guid.NewGuid();
            lease.ExternalSigningRequestId = result.ExternalRequestId;
            foreach (var rs in resolvedSigners)
                rs.Signature.ExternalSignerId = result.RecipientIds[rs.Email];
            await SaveAsync(lease);
        }

        if (tx != null) await tx.CommitAsync();
        var (email, name) = await RecipientAsync(lease, signature);
        var link = await _provider.GetEmbeddedUrlAsync(lease.ExternalSigningRequestId, email);
        if ((_provider is DocumensoSigningProvider && link.RecipientName != name) ||
            string.IsNullOrEmpty(signature.ExternalSignerId) || link.RecipientId != signature.ExternalSignerId ||
            (link.OriginalHash != null && link.OriginalHash != lease.ContractFileHash) ||
            link.ExpiresAt <= DateTime.UtcNow || !Uri.TryCreate(link.EmbeddedUrl, UriKind.Absolute, out var url) ||
            !(url.Scheme == "https" || url.IsLoopback && url.Scheme == "http"))
            throw new InvalidOperationException("A sessão de assinatura expirou ou não corresponde ao signatário.");
        signature.ChallengeId = Session(lease, signature, email, link.RecipientName);
        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id, ActorId = userId, Action = "SigningSessionOpened",
            Message = "Assinatura eletrónica e convenção sobre prova aceites. Sessão aberta após confirmação do código.",
            EventData = System.Text.Json.JsonSerializer.Serialize(new
            {
                ConsentVersion = SigningConvention.Version, AcceptedAtUtc = acceptedAtUtc,
                SigningConvention.Title, SigningConvention.Text, SigningConvention.SigningLabel, SigningConvention.ConventionLabel,
                acceptance.ElectronicSigningAccepted, acceptance.ConventionAccepted,
                lease.ContractFileHash, lease.ExternalSigningRequestId, link.ExpiresAt,
                signature.ExternalSignerId, signature.SequenceOrder, Role = signature.Role.ToString()
            })
        });
        await SaveAsync(lease);
        return new EmbeddedSigningDto { SigningUrl = link.EmbeddedUrl, ReturnUrl = link.ReturnUrl, Provider = _provider.Name, ExpiresAt = link.ExpiresAt };
    }

    private async Task<byte[]> ReadOriginalAsync(Lease lease)
    {
        if (string.IsNullOrWhiteSpace(lease.ContractFilePath))
            throw new InvalidOperationException("O contrato ainda não foi gerado.");
        var original = await _contractGenerationService.GetContractBytesAsync(lease.Id, lease.ContractFilePath);
        ContractEvidence.RequireHash(original, lease.ContractFileHash);
        return original;
    }

    internal static string Session(Lease lease, LeaseSignature signer, string email, string? name = null) =>
        ContractEvidence.Hash(System.Text.Encoding.UTF8.GetBytes(
            $"{lease.Id}|{lease.ContractFileHash}|{lease.ExternalSigningRequestId}|{signer.ExternalSignerId}|{signer.UserId}|{signer.SequenceOrder}|{email.Trim().ToLowerInvariant()}" +
            (name == null ? "" : "|" + name)));

    internal static bool HasCurrentConsent(LeaseHistory session, Lease lease, LeaseSignature signer)
    {
        if (session.LeaseId != lease.Id || session.ActorId != signer.UserId ||
            session.Action != "SigningSessionOpened" || session.EventData == null) return false;
        using var json = System.Text.Json.JsonDocument.Parse(session.EventData);
        var data = json.RootElement;
        bool Matches(string key, string? value) => value != null && data.TryGetProperty(key, out var item) &&
            item.ValueKind == System.Text.Json.JsonValueKind.String && item.ValueEquals(value);
        bool Accepted(string key) => data.TryGetProperty(key, out var item) && item.ValueKind == System.Text.Json.JsonValueKind.True;
        return Matches("ConsentVersion", SigningConvention.Version) && Matches("Text", SigningConvention.Text) &&
            Matches("Title", SigningConvention.Title) && Matches("SigningLabel", SigningConvention.SigningLabel) &&
            Matches("ConventionLabel", SigningConvention.ConventionLabel) &&
            Matches("ContractFileHash", lease.ContractFileHash) && Matches("ExternalSignerId", signer.ExternalSignerId) &&
            Matches("ExternalSigningRequestId", lease.ExternalSigningRequestId) &&
            Accepted("ElectronicSigningAccepted") && Accepted("ConventionAccepted") &&
            data.TryGetProperty("AcceptedAtUtc", out var time) && time.TryGetDateTime(out var at) && at <= session.CreatedAt;
    }

    internal static bool InSigningWindow(LeaseHistory session, DateTime signedAt)
    {
        if (session.EventData == null || signedAt < session.CreatedAt || signedAt > DateTime.UtcNow.AddSeconds(30)) return false;
        using var json = System.Text.Json.JsonDocument.Parse(session.EventData);
        return json.RootElement.TryGetProperty("ExpiresAt", out var expires) && expires.TryGetDateTime(out var until) &&
            signedAt < until && signedAt < session.CreatedAt.AddMinutes(30);
    }

    private async Task SaveAsync(Lease lease)
    {
        lease.UpdatedAt = DateTime.UtcNow;
        lease.BillingVersion = Guid.NewGuid();
        await _db.SaveChangesAsync();
    }

    public async Task RefreshAsync(Guid leaseId, Guid userId)
    {
        var lease = await _db.Leases.Include(l => l.Signatures).SingleOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException();
        if (!lease.Signatures.Any(s => s.UserId == userId)) throw new UnauthorizedAccessException();
        if (lease.ExternalSigningRequestId != null && lease.SignatureProvider == _provider.Name)
            await ReconcileAsync(lease);
    }

    public async Task HandleSignerCompletedAsync(string externalRequestId, string signerEmail, string? externalSignerId = null)
    {
        if (string.IsNullOrWhiteSpace(externalRequestId)) return;
        var lease = await _db.Leases.Include(l => l.Signatures).SingleOrDefaultAsync(l =>
            l.ExternalSigningRequestId == externalRequestId && l.SignatureProvider == _provider.Name);
        if (lease == null)
        {
            if (_mandates != null && await _mandates.HandleAsync(externalRequestId)) return;
            if (_exits != null) await _exits.ProviderEventAsync(externalRequestId);
            return;
        }
        var next = lease.Signatures.OrderBy(s => s.SequenceOrder).FirstOrDefault(s => !s.Signed);
        if (externalSignerId != null && next != null && next.ExternalSignerId != externalSignerId) return;
        await ReconcileAsync(lease);
    }

    private async Task RequireAuthorityAsync(Lease lease)
    {
        if (lease.AuthorityRevision == null) return;
        var app = await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId)
            ?? throw new InvalidOperationException("Falta a candidatura.");
        LeaseValidator.ValidateDeclaration(lease, app);
    }

    private async Task ReconcileAsync(Lease lease)
    {
        if (lease.ContractType != "Official" || lease.ManagementEndedAt != null) return;
        var people = lease.Signatures.OrderBy(s => s.SequenceOrder).ToList();
        var current = people.FirstOrDefault(s => !s.Signed);
        if (current == null)
        {
            if (lease.Status == LeaseStatus.AwaitingPayment && lease.ContractSignedAt != null)
                await SyncCatalogAsync(lease);
            return;
        }
        if (GetExpectedUploadRole(lease.Status) != current.Role || current.VerificationError is "Expired" or "Rejected") return;
        await RequireAuthorityAsync(lease);
        var id = lease.ExternalSigningRequestId!;
        var snapshot = await _provider.InspectAsync(id);
        if (snapshot.RequestId != id) throw new InvalidOperationException("Pedido de assinatura inválido.");
        if (snapshot.Status is ProviderSigningStatus.Expired or ProviderSigningStatus.Rejected)
        {
            current.VerificationError = snapshot.Status.ToString();
            lease.History.Add(new LeaseHistory
            {
                LeaseId = lease.Id, Action = "SigningStopped", ActorId = Guid.Empty,
                Message = snapshot.Status == ProviderSigningStatus.Expired ? "Pedido de assinatura expirado." : "Pedido de assinatura recusado ou cancelado."
            });
            await SaveAsync(lease);
            return;
        }

        string? path = null;
        string? hash = null;
        string? auditHash = null;
        PdfSignatureInfo? verifiedSeal = null;
        var evidence = snapshot.Recipients.OrderBy(r => r.Order).ToList();
        var last = people[^1] == current;
        try
        {
            if ((snapshot.OriginalHash != null && snapshot.OriginalHash != lease.ContractFileHash) ||
                people.Count != lease.RequiredSignaturesCount || evidence.Count != people.Count ||
                evidence.Select(r => r.Id).Distinct().Count() != people.Count)
                throw new InvalidOperationException("A minuta ou os destinatários foram alterados.");
            DateTime? previous = null;
            for (int i = 0; i < people.Count; i++)
            {
                var person = people[i];
                var remote = evidence[i];
                if (person.ExternalSignerId != remote.Id || remote.Order != person.SequenceOrder ||
                    (person.Signed && person.SignedAt != remote.SignedAt) ||
                    (remote.SignedAt != null && (previous > remote.SignedAt || person.SequenceOrder > current.SequenceOrder ||
                     person.ChallengeId != Session(lease, person, remote.Email, remote.Name))))
                    throw new InvalidOperationException("Não foi possível confirmar a ordem e a identidade dos signatários.");
                previous = remote.SignedAt;
            }
            if (evidence[people.IndexOf(current)].SignedAt == null) return;
            if (_provider is DocumensoSigningProvider)
            {
                var session = await _db.LeaseHistories.AsNoTracking()
                    .Where(h => h.LeaseId == lease.Id && h.ActorId == current.UserId && h.Action == "SigningSessionOpened")
                    .OrderByDescending(h => h.CreatedAt).FirstOrDefaultAsync();
                if (session == null || !HasCurrentConsent(session, lease, current))
                    throw new InvalidOperationException("Não foi possível confirmar a aceitação da convenção nesta minuta.");
                if (!InSigningWindow(session, evidence[people.IndexOf(current)].SignedAt!.Value))
                    throw new InvalidOperationException("A assinatura ocorreu fora do período autorizado.");
            }
            var original = await ReadOriginalAsync(lease);
            if (last)
            {
                if (snapshot.Status != ProviderSigningStatus.Completed) return;
                var signed = await _provider.DownloadSignedDocumentAsync(id);
                var seal = _configuration[$"ElectronicSignature:{_provider.Name}:SealSha256"];
                if (_provider is DocumensoSigningProvider && string.IsNullOrWhiteSpace(seal))
                    throw new InvalidOperationException("O certificado do serviço de assinatura não está configurado.");
                var result = await _verification.VerifySealAsync(signed, seal);
                if (!result.IsValid) throw new InvalidOperationException("Não foi possível validar o certificado do PDF final.");
                ContractEvidence.RequireSameContract(original, signed, id, evidence.Select(r => r.Email).ToArray(),
                    requireCertificate: _provider is DocumensoSigningProvider { IsLocal: false });
                var audit = _provider is DocumensoSigningProvider documenso
                    ? await documenso.ReadAuditAsync(id, evidence) : null;
                hash = ContractEvidence.Hash(signed);
                if (audit != null) auditHash = ContractEvidence.Hash(audit);
                if (_archive != null)
                {
                    var version = await _archive.SaveAsync(lease.Id, Purpose.Signed, signed);
                    if (audit != null)
                        await _archive.SaveAsync(lease.Id, Purpose.SigningAudit, audit, version.Id);
                    path = version.Locator;
                }
                else
                {
                    path = await ContractEvidence.SaveAsync(_configuration["Storage:ContractPath"], lease.Id, signed);
                    if (audit != null)
                    {
                        var encrypted = TrustRent.Shared.Security.EncryptionHelperV2.Encrypt(System.Text.Encoding.UTF8.GetString(audit));
                        await File.WriteAllTextAsync(path + ".audit.enc", encrypted);
                    }
                }
                verifiedSeal = result.Signatures[^1];
                lease.ProviderSealSha256 = verifiedSeal.Fingerprint;
                lease.ProviderSealCheckedAt = DateTime.UtcNow;
                lease.OriginalContractPath ??= lease.ContractFilePath;
            }
        }
        catch (InvalidOperationException)
        {
            if (current.VerificationError != "Review")
            {
                current.VerificationError = "Review";
                await SaveAsync(lease);
            }
            throw;
        }

        current.Signed = true;
        current.SignedAt = evidence[people.IndexOf(current)].SignedAt;
        current.SignatureRef = $"embedded_{_provider.Name}_{id}_{current.ExternalSignerId}";
        lease.History.Add(new LeaseHistory
        {
            LeaseId = lease.Id, ActorId = current.UserId, Action = "ProviderSignatureRecorded",
            Message = "Assinatura registada no Documenso.",
            EventData = System.Text.Json.JsonSerializer.Serialize(new
            {
                current.SequenceOrder, current.SignedAt, current.SignatureRef, lease.ContractFileHash,
                FinalHash = hash, AuditSha256 = auditHash, lease.ProviderSealSha256,
                VerifiedTimestampUtc = verifiedSeal?.VerifiedTimestampUtc,
                VerifiedArchiveTimestampUtc = verifiedSeal?.VerifiedArchiveTimestampUtc, TimestampSignerSha256 = verifiedSeal?.TimestampSignerSha256
            })
        });
        current.SignatureVerified = false;
        current.VerificationError = null;
        current.UpdatedAt = DateTime.UtcNow;
        UpdateLegacySignatureFields(lease, current.Role, current.SignedAt!.Value, current.SignatureRef);
        if (last)
        {
            foreach (var person in people)
            {
                person.SignedFilePath = path;
                person.SignedFileHash = hash;
            }
            lease.Status = LeaseStatus.AwaitingPayment;
            lease.ContractSignedAt = current.SignedAt;
            lease.ContractFilePath = path;
            lease.History.Add(new LeaseHistory
            {
                LeaseId = lease.Id, ActorId = Guid.Empty, Action = "AwaitingPayment",
                Message = "Assinaturas registadas pelo prestador. PDF final conferido. Aguarda pagamento inicial."
            });
        }
        else lease.Status = GetPendingUploadStatus(people.First(s => !s.Signed).Role);

        if (_provider is DocumensoSigningProvider)
        {
            // Addresses come from the provider snapshot checked against each PIN session.
            // The final signer receives the completion notice in place of a duplicate alert.
            for (var index = 0; index < people.Count; index++)
            {
                if (!last && people[index] != current) continue;
                _db.SigningDeliveries.Add(new SigningDelivery
                {
                    LeaseId = lease.Id, SignerId = people[index].UserId, Final = last,
                    EncryptedEmail = TrustRent.Shared.Security.EncryptionHelperV2.Encrypt(evidence[index].Email),
                    RecordedAt = current.SignedAt.Value, RetryAt = DateTime.UtcNow
                });
            }
        }
        await SaveAsync(lease);
        if (last) await SyncCatalogAsync(lease);
        _logger.LogInformation("Signing step recorded for lease {LeaseId}, role {Role}", lease.Id, current.Role);
    }

    private Task SyncCatalogAsync(Lease lease) => _catalogAccess.UpdateApplicationStatusAsync(
        lease.ApplicationId, (int)ApplicationStatus.AwaitingPayment, Guid.Empty, "Aguarda Pagamento",
        "Contrato assinado. O inquilino deve efetuar o pagamento inicial para ativar a gestão.");

    public async Task HandleWebhookAsync(string providerName, string requestBody, string signatureHeader)
    {
        using var activity = Telemetry.Source.StartActivity("SigningWebhook");
        activity?.SetTag("document.provider", providerName);
        var secret = _configuration[$"ElectronicSignature:{providerName}:WebhookSecret"];
        if (providerName != _provider.Name || string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(signatureHeader) ||
            !_provider.VerifyWebhookSignature(requestBody, signatureHeader, secret))
            throw new UnauthorizedAccessException("Assinatura da notificação inválida.");
        var evt = _provider.ParseWebhookEvent(requestBody);
        if (evt.EventType != WebhookEventType.Ignored)
            await HandleSignerCompletedAsync(evt.ExternalRequestId, evt.SignerEmail, evt.ExternalSignerId);
    }

    private async Task<(string Email, string Name)> RecipientAsync(Lease lease, LeaseSignature signer)
    {
        if (signer.Role == LeaseSignatoryRole.Guarantor && lease.GuarantorUserId == null)
        {
            var app = await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId);
            if (app?.GuarantorRecordId != signer.UserId || app.GuarantorUserId.HasValue ||
                string.IsNullOrWhiteSpace(app.GuarantorGuestEmail) || string.IsNullOrWhiteSpace(app.GuarantorGuestName))
                throw new InvalidOperationException("Faltam os dados do fiador convidado.");
            return (app.GuarantorGuestEmail.Trim(), app.GuarantorGuestName.Trim());
        }
        var user = await _userService.GetProfileDtoAsync(signer.UserId);
        if (string.IsNullOrWhiteSpace(user?.Email) || string.IsNullOrWhiteSpace(user.Name))
            throw new InvalidOperationException("Faltam os dados de um dos signatários.");
        return (user.Email.Trim(), user.Name.Trim());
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

    private static void UpdateLegacySignatureFields(Lease lease, LeaseSignatoryRole role, DateTime signedAt, string signatureRef)
    {
        switch (role)
        {
            case LeaseSignatoryRole.Landlord:
                lease.LandlordSigned = true;
                lease.LandlordSignedAt = signedAt;
                lease.LandlordSignatureRef = signatureRef;
                break;
            case LeaseSignatoryRole.Tenant:
                lease.TenantSigned = true;
                lease.TenantSignedAt = signedAt;
                lease.TenantSignatureRef = signatureRef;
                break;
            // CoTenant and Guarantor don't have legacy fields
        }
    }
}

public class EmbeddedSigningDto
{
    public string SigningUrl { get; set; } = string.Empty;
    public string? ReturnUrl { get; set; }
    public string Provider { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
}
