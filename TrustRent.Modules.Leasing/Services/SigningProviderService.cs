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

namespace TrustRent.Modules.Leasing.Services;

public interface ISigningProviderService
{
    /// <summary>
    /// Initiate or resume embedded signing for a lease. Returns the embedded signing URL
    /// for the current signer.
    /// </summary>
    Task<EmbeddedSigningDto> InitiateEmbeddedSigningAsync(Guid leaseId, Guid userId);

    /// <summary>
    /// Handle a webhook event from a signing provider when a signer completes.
    /// Downloads the signed PDF, updates the signature row, transitions status.
    /// </summary>
    Task HandleSignerCompletedAsync(string externalRequestId, string signerEmail, string? externalSignerId = null);

    /// <summary>
    /// Handle a generic webhook event from a signing provider.
    /// Verifies HMAC, then delegates to the appropriate handler.
    /// </summary>
    Task HandleWebhookAsync(string providerName, string requestBody, string signatureHeader);

}

public class SigningProviderService : ISigningProviderService
{
    private readonly ISigningProvider _provider;
    private readonly LeasingDbContext _db;
    private readonly ICatalogAccessService _catalogAccess;
    private readonly IContractGenerationService _contractGenerationService;
    private readonly ILeaseService _leaseService;
    private readonly IUserService _userService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SigningProviderService> _logger;

    public SigningProviderService(
        ISigningProvider provider,
        LeasingDbContext db,
        ICatalogAccessService catalogAccess,
        IContractGenerationService contractGenerationService,
        ILeaseService leaseService,
        IUserService userService,
        IConfiguration configuration,
        ILogger<SigningProviderService> logger)
    {
        _provider = provider;
        _db = db;
        _catalogAccess = catalogAccess;
        _contractGenerationService = contractGenerationService;
        _leaseService = leaseService;
        _userService = userService;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<EmbeddedSigningDto> InitiateEmbeddedSigningAsync(Guid leaseId, Guid userId)
    {
        var lease = await _db.Leases
            .Include(l => l.Signatures)
            .FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");

        // Validate: user is the expected signer for the current status
        var expectedRole = GetExpectedUploadRole(lease.Status);
        if (expectedRole == null)
            throw new InvalidOperationException("O contrato não está numa fase de assinatura.");

        var signature = lease.Signatures
            .FirstOrDefault(s => s.UserId == userId && s.Role == expectedRole.Value);
        if (signature == null)
            throw new UnauthorizedAccessException("Não és o signatário esperado para esta fase.");

        if (lease.ContractType != "Official" || lease.Signatures.OrderBy(s => s.SequenceOrder).FirstOrDefault(s => !s.Signed) != signature ||
            (lease.SignatureProvider != null && lease.SignatureProvider != _provider.Name))
            throw new InvalidOperationException("O pedido não corresponde à etapa de assinatura.");
        if (signature.Signed)
            throw new InvalidOperationException("Já assinaste este contrato.");

        // If no external request has been created yet, initiate one
        if (string.IsNullOrEmpty(lease.ExternalSigningRequestId))
        {
            if (string.IsNullOrEmpty(lease.ContractFilePath) || !File.Exists(lease.ContractFilePath))
                throw new InvalidOperationException("O contrato ainda não foi gerado.");

            if (lease.Signatures.Any(s => s.Signed))
                throw new InvalidOperationException("Continua com o método de assinatura já iniciado.");
            var contractPdf = await _contractGenerationService.GetContractBytesAsync(lease.ContractFilePath);
            if (lease.ContractFileHash != null && lease.ContractFileHash !=
                Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(contractPdf)))
                throw new InvalidOperationException("A minuta não corresponde à versão gerada.");

            // Resolve actual name and email from UserService for each signer.
            // Sequential awaits are required: UserService reads through the SAME scoped
            // IdentityDbContext (UnitOfWork -> UserRepository), and EF Core DbContext is
            // not thread-safe — concurrent GetProfileDtoAsync calls throw "A second operation
            // was started on this context instance before a previous operation completed".
            // Signer count is tiny (1-4), so resolving profiles one at a time is negligible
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

            var result = await _provider.InitiateSigningAsync(
                contractPdf,
                $"Contrato de Arrendamento - {leaseId}",
                signers);

            lease.SignatureProvider = _provider.Name;
            lease.ExternalSigningRequestId = result.ExternalRequestId;
            lease.UpdatedAt = DateTime.UtcNow;

            // Store ExternalSignerId (provider's recipient ID) on each LeaseSignature
            if (result.RecipientIds != null)
            {
                foreach (var rs in resolvedSigners)
                {
                    if (result.RecipientIds.TryGetValue(rs.Email, out var recipientId))
                    {
                        rs.Signature.ExternalSignerId = recipientId;
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Documenso: recipient ID not returned for email {Email} (userId {UserId}).",
                            rs.Email, rs.Signature.UserId);
                    }
                }
            }

            await _db.SaveChangesAsync();
        }

        // Get the embedded URL for the current signer
        var currentSignature = lease.Signatures
            .First(s => s.UserId == userId && s.Role == expectedRole.Value);

        var signerEmail = (await RecipientAsync(lease, currentSignature)).Email;
        var urlResult = await _provider.GetEmbeddedUrlAsync(
            lease.ExternalSigningRequestId!,
            signerEmail);

        return new EmbeddedSigningDto
        {
            EmbeddedUrl = urlResult.EmbeddedUrl,
            Provider = _provider.Name,
            ExpiresAt = urlResult.ExpiresAt
        };
    }

    public async Task HandleSignerCompletedAsync(string externalRequestId, string signerEmail, string? externalSignerId = null)
    {
        // 1. Find lease by ExternalSigningRequestId
        var lease = await _db.Leases
            .Include(l => l.Signatures)
            .FirstOrDefaultAsync(l => l.ExternalSigningRequestId == externalRequestId)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado para o ExternalSigningRequestId fornecido.");

        // A notification identifies a recipient. Never infer consent from sequence alone.
        var signature = lease.Signatures.OrderBy(s => s.SequenceOrder).FirstOrDefault(s => !s.Signed);
        if (signature == null || lease.ContractType != "Official" || lease.SignatureProvider != _provider.Name ||
            signature.Role != GetExpectedUploadRole(lease.Status)) return;
        if (!string.IsNullOrWhiteSpace(externalSignerId))
        {
            if (signature.ExternalSignerId != externalSignerId ||
                lease.Signatures.Count(s => s.ExternalSignerId == externalSignerId) != 1) return;
        }
        else if (string.IsNullOrWhiteSpace(signerEmail) ||
                 !StringComparer.OrdinalIgnoreCase.Equals((await RecipientAsync(lease, signature)).Email, signerEmail.Trim()))
            return;

        // 3. Download signed PDF from provider
        var signedPdf = await _provider.DownloadSignedDocumentAsync(externalRequestId);
        if (signedPdf == null || signedPdf.Length == 0)
            throw new InvalidOperationException("Provider returned empty signed document.");

        var documentHash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(signedPdf));
        if (lease.Signatures.Count(s => !s.Signed) == 1 && documentHash == lease.ContractFileHash)
            throw new InvalidOperationException("The provider returned the unsigned original as the final document.");

        // 4. SaveSignedPdf (reuse existing helper pattern)
        var party = signature.Role.ToString().ToLowerInvariant();
        var signedFilePath = SaveSignedPdf(signedPdf, lease.Id, party, $"signed_{party}.pdf");

        var now = DateTime.UtcNow;

        // 5. Update LeaseSignature
        signature.Signed = true;
        signature.SignedAt = now;
        // SignatureRef must be unique per signer: IX_LeaseSignatures_SignatureRef is a unique
        // index. A document's signers previously all got the same `embedded_{provider}_{requestId}`
        // value, so the second signer's UPDATE violated the constraint ("duplicate key value
        // violates unique constraint \"IX_LeaseSignatures_SignatureRef\""). Differentiate with the
        // provider-scoped recipient id (ExternalSignerId), falling back to role + sequence order.
        var signatureRefSuffix = !string.IsNullOrEmpty(signature.ExternalSignerId)
            ? signature.ExternalSignerId
            : $"{signature.Role}_{signature.SequenceOrder}";
        signature.SignatureRef = $"embedded_{_provider.Name}_{externalRequestId}_{signatureRefSuffix}";
        signature.SignedFilePath = signedFilePath;
        signature.SignedFileHash = documentHash;
        // A provider event records completion, not independent certificate validation.
        signature.SignatureVerified = false;
        signature.UpdatedAt = now;

        // 6. Update legacy Lease fields
        UpdateLegacySignatureFields(lease, signature.Role, now, signature.SignatureRef);

        // 7. Transition status
        var moreSigners = lease.Signatures.Any(s => !s.Signed);
        if (moreSigners)
        {
            var nextRole = lease.Signatures
                .Where(s => !s.Signed)
                .OrderBy(s => s.SequenceOrder)
                .First().Role;
            lease.Status = GetPendingUploadStatus(nextRole);
        }
        else
        {
            // All signed — activate
            lease.Status = LeaseStatus.AwaitingPayment;
            lease.ContractSignedAt = now;
            lease.ContractFilePath = signedFilePath;

            lease.History.Add(new LeaseHistory
            {
                LeaseId = lease.Id,
                ActorId = Guid.Empty,
                Action = "AwaitingPayment",
                Message = "Contrato assinado por todas as partes via assinatura digital integrada. Aguarda pagamento inicial do inquilino."
            });

            // Mirror the legacy upload path (LeaseService.ActivateLeaseAsync): sync the APPLICATION
            // to AwaitingPayment using the same action/message strings, so the frontend renders the
            // initial payment panel (which only appears when application.status == "AwaitingPayment").
            // UpdateApplicationStatusAsync also writes the ApplicationHistory audit row.
            await _catalogAccess.UpdateApplicationStatusAsync(
                lease.ApplicationId,
                (int)ApplicationStatus.AwaitingPayment,
                Guid.Empty,
                "Aguarda Pagamento",
                "Termos aceites por ambas as partes. O inquilino deve efetuar o pagamento inicial para ativar o arrendamento.");

            // TODO Phase 2/3: Send notifications to tenant/landlord
        }

        lease.UpdatedAt = now;
        await _db.SaveChangesAsync();

        _logger.LogInformation(
            "Signer {Email} completed for lease {LeaseId}. Status now: {Status}",
            signerEmail, lease.Id, lease.Status);
    }

    public async Task HandleWebhookAsync(string providerName, string requestBody, string signatureHeader)
    {
        using var activity = Telemetry.Source.StartActivity("SigningWebhook");
        activity?.SetTag("document.provider", providerName);
        // Resolve webhook secret from configuration
        var secret = _configuration[$"ElectronicSignature:{providerName}:WebhookSecret"];
        if (providerName != _provider.Name || string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(signatureHeader) ||
            !_provider.VerifyWebhookSignature(requestBody, signatureHeader, secret))
            throw new UnauthorizedAccessException("Assinatura da notificação inválida.");

        var webhookEvent = _provider.ParseWebhookEvent(requestBody);

        switch (webhookEvent.EventType)
        {
            case WebhookEventType.SignerCompleted:
                await HandleSignerCompletedAsync(
                    webhookEvent.ExternalRequestId,
                    webhookEvent.SignerEmail,
                    webhookEvent.ExternalSignerId);
                break;

            case WebhookEventType.AllCompleted:
                // Aggregate completion with no recipient cannot stand in for a signature.
                await HandleSignerCompletedAsync(
                    webhookEvent.ExternalRequestId,
                    webhookEvent.SignerEmail,
                    webhookEvent.ExternalSignerId);
                break;

            case WebhookEventType.Rejected:
                _logger.LogWarning(
                    "Signing rejected for request {ExternalRequestId}.",
                    webhookEvent.ExternalRequestId);
                break;

            case WebhookEventType.Expired:
                _logger.LogWarning(
                    "Signing expired for request {ExternalRequestId}.",
                    webhookEvent.ExternalRequestId);
                break;
        }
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

    private string SaveSignedPdf(byte[] pdfBytes, Guid leaseId, string party, string originalFileName)
    {
        var dir = Path.Combine(_configuration["Storage:ContractPath"] ?? "contracts", "signed", leaseId.ToString());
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
    public string EmbeddedUrl { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
}
