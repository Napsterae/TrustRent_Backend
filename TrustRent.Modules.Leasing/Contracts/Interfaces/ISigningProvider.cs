using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Contracts.Interfaces;

public interface ISigningProvider
{
    string Name { get; }
    Task<SigningSnapshot> InspectAsync(string externalRequestId);

    /// <summary>
    /// Create a signing request in the provider with all signers in sequence.
    /// </summary>
    Task<InitiateSigningResult> InitiateSigningAsync(
        byte[] contractPdf,
        string documentName,
        List<SignerInfo> signers);

    /// <summary>
    /// Get the standard signing URL for a specific signer.
    /// </summary>
    Task<EmbeddedUrlResult> GetEmbeddedUrlAsync(
        string externalRequestId,
        string signerEmail);

    /// <summary>
    /// Download the completed document.
    /// </summary>
    Task<byte[]> DownloadSignedDocumentAsync(string externalRequestId);

    /// <summary>
    /// Get the current signing status from the provider.
    /// </summary>
    Task<ProviderSigningStatus> GetStatusAsync(string externalRequestId);

    /// <summary>
    /// Verify webhook signature (HMAC or similar).
    /// </summary>
    bool VerifyWebhookSignature(string requestBody, string signatureHeader, string secret);

    /// <summary>
    /// Parse webhook payload into a normalized event.
    /// </summary>
    WebhookEvent ParseWebhookEvent(string requestBody);
}

public record RecipientEvidence(string Id, string Email, int Order, DateTime? SignedAt, string? Name = null);
public record SigningSnapshot(string RequestId, ProviderSigningStatus Status, IReadOnlyList<RecipientEvidence> Recipients, string? OriginalHash = null);

public record SignerInfo(Guid UserId, string Email, string Name, LeaseSignatoryRole Role, int SequenceOrder);
public record InitiateSigningResult(
    string ExternalRequestId,
    DateTime ExpiresAt,
    IReadOnlyDictionary<string, string>? RecipientIds = null);

public record EmbeddedUrlResult(string EmbeddedUrl, DateTime ExpiresAt, string? RecipientId = null, string? OriginalHash = null, string? ReturnUrl = null, string? RecipientName = null);

public record WebhookEvent(
    string ExternalRequestId,
    string SignerEmail,
    WebhookEventType EventType,
    DateTime? CompletedAt,
    string? ExternalSignerId = null);

public enum WebhookEventType
{
    SignerCompleted,
    AllCompleted,
    Rejected,
    Expired,
    Ignored
}

public enum ProviderSigningStatus
{
    Pending,
    PartiallySigned,
    Completed,
    Expired,
    Rejected
}
