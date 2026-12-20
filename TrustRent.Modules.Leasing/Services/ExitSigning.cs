using System.Text.Json;
using Microsoft.Extensions.Configuration;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Storage;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public sealed class ExitSigning(LeasingDbContext db, ISigningProvider provider, IUserService users,
    ISignedPdfVerificationService verification, IConfiguration configuration, DocumentArchive? archive = null)
{
    private static string Identity(string email, string name) =>
        ExitSettlement.Digest(email.Trim().ToLowerInvariant() + "|" + name.Trim());

    private async Task<List<SignerInfo>> People(MutualExit exit)
    {
        var signers = new List<SignerInfo>();
        foreach (var party in exit.Parties)
        {
            var profile = await users.GetProfileDtoAsync(party.UserId);
            if (string.IsNullOrWhiteSpace(profile?.Name) || string.IsNullOrWhiteSpace(profile.Email) ||
                party.IdentityHash != null && party.IdentityHash != Identity(profile.Email, profile.Name))
                throw new InvalidOperationException("Confirma a identidade dos signatários.");
            signers.Add(new(party.UserId, profile.Email.Trim(), profile.Name.Trim(),
                Enum.Parse<LeaseSignatoryRole>(party.Role), signers.Count + 1));
        }
        if (signers.Select(s => s.Email).Distinct(StringComparer.OrdinalIgnoreCase).Count() != signers.Count)
            throw new InvalidOperationException("Cada signatário necessita de um endereço próprio.");
        return signers;
    }

    public async Task PrepareAsync(Lease lease, MutualExit exit)
    {
        if (string.IsNullOrWhiteSpace(lease.ContractFileHash) || lease.ContractSignedAt == null ||
            provider.Name != "Documenso") throw new InvalidOperationException("Confirma o contrato assinado original.");
        var people = await People(exit);
        exit.PartiesJson = JsonSerializer.Serialize(exit.Parties.Select((p, i) =>
            p with { IdentityHash = Identity(people[i].Email, people[i].Name) }));
        var document = ContractGenerationService.ExitDocument(lease, exit, people.Select(p => p.Name).ToList());
        SignaturePlacement.Find(document, people.Count);
        exit.TermsHash = ContractEvidence.Hash(document);
        exit.OriginalLocator = await SaveDocument(exit, document, false, null);
    }

    private async Task<string> SaveDocument(MutualExit exit, byte[] pdf, bool signed, byte[]? audit)
    {
        if (archive != null)
        {
            var record = await archive.SaveAsync(exit.Id, signed ? Purpose.Signed : Purpose.Original, pdf);
            if (audit != null) await archive.SaveAsync(exit.Id, Purpose.SigningAudit, audit, record.Id);
            return record.Locator;
        }
        var path = await ContractEvidence.SaveAsync(configuration["Storage:ContractPath"], exit.Id, pdf);
        if (audit != null)
            await File.WriteAllTextAsync(path + ".audit.enc", TrustRent.Shared.Security.EncryptionHelperV2.Encrypt(
                System.Text.Encoding.UTF8.GetString(audit)));
        return path;
    }

    public async Task<byte[]> ReadAsync(MutualExit exit, bool signed)
    {
        var locator = (signed ? exit.SignedLocator : exit.OriginalLocator) ?? throw new KeyNotFoundException();
        var bytes = DocumentArchive.IsStored(locator)
            ? await (archive ?? throw new InvalidOperationException("Arquivo indisponível.")).ReadContractAsync(exit.Id, locator)
            : await File.ReadAllBytesAsync(locator);
        ContractEvidence.RequireHash(bytes, signed ? exit.SignedHash : exit.TermsHash);
        return bytes;
    }

    public async Task<string> OpenAsync(Lease lease, MutualExit exit, Guid actor)
    {
        var parties = exit.Parties;
        var index = Array.FindIndex(parties, p => p.SignedAt == null);
        if (index < 0 || parties[index].UserId != actor || !exit.Official || exit.State != "Signing" ||
            parties.Any(p => !p.AcceptedAt.HasValue)) throw new UnauthorizedAccessException();
        var people = await People(exit);
        var seal = configuration["ElectronicSignature:Documenso:SealSha256"]?.Trim();
        if (provider.Name != "Documenso" || provider is DocumensoSigningProvider &&
            (seal is not { Length: 64 } || !seal.All(Uri.IsHexDigit) ||
             string.IsNullOrWhiteSpace(configuration["ElectronicSignature:Documenso:WebhookSecret"])))
            throw new InvalidOperationException("O serviço de assinatura não está configurado.");
        var original = await ReadAsync(exit, false);
        if (exit.EnvelopeId == null)
        {
            var result = await provider.InitiateSigningAsync(original, $"Cessação por acordo · {lease.Id}", people);
            if (string.IsNullOrWhiteSpace(result.ExternalRequestId) || result.ExternalRequestId == lease.ExternalSigningRequestId ||
                result.RecipientIds?.Count != people.Count || result.RecipientIds.Values.Distinct().Count() != people.Count ||
                people.Any(p => !result.RecipientIds.TryGetValue(p.Email, out var id) || string.IsNullOrWhiteSpace(id)))
                throw new InvalidOperationException("O prestador não confirmou os signatários.");
            exit.EnvelopeId = result.ExternalRequestId;
            for (var i = 0; i < parties.Length; i++)
                parties[i] = parties[i] with { Recipient = result.RecipientIds[people[i].Email] };
        }
        var now = DateTime.UtcNow;
        var link = await provider.GetEmbeddedUrlAsync(exit.EnvelopeId, people[index].Email);
        if (link.RecipientId != parties[index].Recipient || link.OriginalHash != exit.TermsHash ||
            link.RecipientName != people[index].Name || link.ExpiresAt <= now ||
            !Uri.TryCreate(link.EmbeddedUrl, UriKind.Absolute, out var url) ||
            !(url.Scheme == "https" || url.IsLoopback && url.Scheme == "http"))
            throw new InvalidOperationException("A sessão não corresponde à minuta ou ao signatário.");
        parties[index] = parties[index] with { OpenedAt = now, ExpiresAt = link.ExpiresAt };
        exit.PartiesJson = JsonSerializer.Serialize(parties);
        return link.EmbeddedUrl;
    }

    public async Task<string> RefreshAsync(Lease lease, MutualExit exit)
    {
        var envelope = exit.EnvelopeId ?? throw new InvalidOperationException("Falta o pedido de assinatura.");
        var snapshot = await provider.InspectAsync(envelope);
        var parties = exit.Parties;
        var remote = snapshot.Recipients.OrderBy(x => x.Order).ToArray();
        const string error = "Não foi possível verificar o acordo assinado.";
        if (snapshot.RequestId != envelope || snapshot.OriginalHash != exit.TermsHash || parties.Length != remote.Length)
            throw new InvalidOperationException(error);
        var changed = false;
        for (var i = 0; i < parties.Length; i++)
        {
            var person = parties[i];
            var r = remote[i];
            if (r.Order != i + 1 || r.Id != person.Recipient || r.Name == null || person.IdentityHash != Identity(r.Email, r.Name) ||
                person.SignedAt != null && r.SignedAt != person.SignedAt)
                throw new InvalidOperationException(error);
            if (r.SignedAt is not DateTime at) continue;
            if (person.OpenedAt == null || person.ExpiresAt == null || at < person.OpenedAt ||
                at >= person.ExpiresAt || at >= person.OpenedAt.Value.AddMinutes(30) || at > DateTime.UtcNow.AddSeconds(30) ||
                i > 0 && (remote[i - 1].SignedAt == null || remote[i - 1].SignedAt > at))
                throw new InvalidOperationException(error);
            if (!person.SignedAt.HasValue) changed = true;
            parties[i] = person with { SignedAt = at };
        }
        exit.PartiesJson = JsonSerializer.Serialize(parties);
        if (snapshot.Status is ProviderSigningStatus.Expired or ProviderSigningStatus.Rejected)
        {
            exit.State = snapshot.Status == ProviderSigningStatus.Expired ? "Expired" : "Declined";
            exit.ClosedAt = DateTime.UtcNow;
            return "Assinatura encerrada sem alterar o arrendamento.";
        }
        if (snapshot.Status != ProviderSigningStatus.Completed)
            return changed ? "Assinatura registada. O próximo interveniente já pode assinar." : "";
        if (parties.Any(p => p.SignedAt == null)) throw new InvalidOperationException(error);
        var original = await ReadAsync(exit, false);
        var signed = await provider.DownloadSignedDocumentAsync(envelope);
        var seal = configuration["ElectronicSignature:Documenso:SealSha256"]?.Trim();
        if (provider is DocumensoSigningProvider && string.IsNullOrWhiteSpace(seal)) throw new InvalidOperationException(error);
        var check = await verification.VerifySealAsync(signed, seal);
        if (!check.IsValid || check.Signatures.Count == 0) throw new InvalidOperationException(error);
        ContractEvidence.RequireSameContract(original, signed, envelope, remote.Select(p => p.Email).ToArray(),
            requireCertificate: provider is DocumensoSigningProvider { IsLocal: false });
        var audit = provider is DocumensoSigningProvider documenso ? await documenso.ReadAuditAsync(envelope, remote) : null;
        exit.SignedLocator = await SaveDocument(exit, signed, true, audit);
        exit.SignedHash = ContractEvidence.Hash(signed);
        exit.AuditHash = audit == null ? null : ContractEvidence.Hash(audit);
        try { await ExitSettlement.ValidateAsync(db, lease, exit); }
        catch (InvalidOperationException)
        {
            exit.State = "NeedsReview";
            return "O acordo foi assinado, mas os dados mudaram. Contacta o apoio para conferir o acerto.";
        }
        ExitSettlement.Schedule(lease, exit);
        return "Acordo verificado.";
    }
}
