using Microsoft.Extensions.Configuration;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Storage;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public interface IOwnerSigningEvents
{
    Task<bool> HandleAsync(string envelope);
}

public sealed class OwnerSigning(ISigningProvider provider, ISignedPdfVerificationService verification,
    IConfiguration configuration, DocumentArchive? archive = null)
{
    public const string Version = "owner-authority-v1";
    public const string Convention = "Aceito assinar eletronicamente esta autorização através da WeKaza e a utilização do documento e dos respetivos registos eletrónicos como meios de prova da minha declaração, autoria e integridade, sem prejuízo dos direitos que a lei me reconhece.";

    public async Task PrepareAsync(OwnerMandate record, string manager, string property, string terms)
    {
        var document = ContractGenerationService.MandateDocument(record, manager, property, terms);
        SignaturePlacement.Find(document, 1);
        record.TermsHash = ContractEvidence.Hash(document);
        record.OriginalLocator = await SaveDocument(record, document, false, null);
    }

    private async Task<string> SaveDocument(OwnerMandate record, byte[] pdf, bool signed, byte[]? audit)
    {
        if (archive != null)
        {
            var stored = await archive.SaveAsync(record.Id, signed ? Purpose.Signed : Purpose.Original, pdf);
            if (audit != null) await archive.SaveAsync(record.Id, Purpose.SigningAudit, audit, stored.Id);
            return stored.Locator;
        }
        var path = await ContractEvidence.SaveAsync(configuration["Storage:ContractPath"], record.Id, pdf);
        if (audit != null)
            await File.WriteAllTextAsync(path + ".audit.enc", TrustRent.Shared.Security.EncryptionHelperV2.Encrypt(
                System.Text.Encoding.UTF8.GetString(audit)));
        return path;
    }

    public async Task<byte[]> ReadAsync(OwnerMandate record, bool signed)
    {
        var locator = (signed ? record.SignedLocator : record.OriginalLocator) ?? throw new KeyNotFoundException();
        var bytes = DocumentArchive.IsStored(locator)
            ? await (archive ?? throw new InvalidOperationException("Arquivo indisponível.")).ReadContractAsync(record.Id, locator)
            : await File.ReadAllBytesAsync(locator);
        ContractEvidence.RequireHash(bytes, signed ? record.SignedHash : record.TermsHash);
        return bytes;
    }

    private string? Seal()
    {
        var seal = configuration["ElectronicSignature:Documenso:SealSha256"]?.Trim();
        if (provider.Name != "Documenso" || provider is DocumensoSigningProvider &&
            (seal is not { Length: 64 } || !seal.All(Uri.IsHexDigit) ||
             string.IsNullOrWhiteSpace(configuration["ElectronicSignature:Documenso:WebhookSecret"])))
            throw new InvalidOperationException("O serviço de assinatura não está configurado.");
        return seal;
    }

    public async Task<string> OpenAsync(OwnerMandate record, SigningAcceptance consent)
    {
        if (record.SignedAt != null || !record.Current(record.Revision, DateTime.UtcNow) ||
            consent.Version != Version || !consent.ElectronicSigningAccepted || !consent.ConventionAccepted ||
            consent.ContractFileHash != record.TermsHash)
            throw new InvalidOperationException("Revê esta autorização e confirma a convenção.");
        Seal();
        var original = await ReadAsync(record, false);
        if (record.EnvelopeId == null)
        {
            var result = await provider.InitiateSigningAsync(original, $"Autorização · {record.Id}",
                [new(record.Id, record.Email, record.Name, LeaseSignatoryRole.CoLandlord, 1)]);
            if (string.IsNullOrWhiteSpace(result.ExternalRequestId) || result.RecipientIds?.Count != 1 ||
                !result.RecipientIds.TryGetValue(record.Email, out var recipient) || string.IsNullOrWhiteSpace(recipient))
                throw new InvalidOperationException("O prestador não confirmou o signatário.");
            record.EnvelopeId = result.ExternalRequestId;
            record.Recipient = recipient;
        }
        var link = await provider.GetEmbeddedUrlAsync(record.EnvelopeId, record.Email);
        var now = DateTime.UtcNow;
        if (link.RecipientId != record.Recipient || link.OriginalHash != record.TermsHash ||
            link.RecipientName != record.Name || link.ExpiresAt <= now ||
            !Uri.TryCreate(link.EmbeddedUrl, UriKind.Absolute, out var url) ||
            !(url.Scheme == "https" || url.IsLoopback && url.Scheme == "http"))
            throw new InvalidOperationException("O documento ou signatário não corresponde à autorização.");
        record.ConventionVersion = Version;
        record.OpenedAt = now;
        record.ExpiresAt = new[] { now.AddMinutes(30), link.ExpiresAt, record.InviteUntil }.Min();
        return link.EmbeddedUrl;
    }

    public async Task RefreshAsync(OwnerMandate record)
    {
        if (record.EnvelopeId is not string envelope || record.ClosedAt != null || record.SignedAt != null) return;
        var seal = Seal();
        var snapshot = await provider.InspectAsync(envelope);
        const string error = "Não foi possível verificar a autorização assinada.";
        if (snapshot.RequestId != envelope || snapshot.OriginalHash != record.TermsHash ||
            snapshot.Recipients.Count != 1) throw new InvalidOperationException(error);
        var signer = snapshot.Recipients.Single();
        if (signer.Id != record.Recipient || signer.Order != 1 || signer.Name != record.Name ||
            !string.Equals(signer.Email, record.Email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(error);
        if (snapshot.Status is ProviderSigningStatus.Expired or ProviderSigningStatus.Rejected)
        {
            record.ClosedAt = DateTime.UtcNow;
            record.ClosedBy = snapshot.Status.ToString();
            return;
        }
        if (snapshot.Status != ProviderSigningStatus.Completed) return;
        if (record.ConventionVersion != Version || signer.SignedAt is not DateTime at ||
            record.OpenedAt == null || record.ExpiresAt == null || at < record.OpenedAt ||
            at >= record.ExpiresAt || at > DateTime.UtcNow.AddSeconds(30)) throw new InvalidOperationException(error);
        var original = await ReadAsync(record, false);
        var signed = await provider.DownloadSignedDocumentAsync(envelope);
        var check = await verification.VerifySealAsync(signed, seal);
        if (!check.IsValid || check.Signatures.Count == 0) throw new InvalidOperationException(error);
        ContractEvidence.RequireSameContract(original, signed, envelope, [record.Email],
            requireCertificate: provider is DocumensoSigningProvider { IsLocal: false });
        var audit = provider is DocumensoSigningProvider documenso
            ? await documenso.ReadAuditAsync(envelope, [signer]) : null;
        record.SignedLocator = await SaveDocument(record, signed, true, audit);
        record.SignedHash = ContractEvidence.Hash(signed);
        record.AuditHash = audit == null ? null : ContractEvidence.Hash(audit);
        record.SignedAt = at;
    }
}
