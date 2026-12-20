using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class SigningReceipt
{
    public static string VerificationUrl(Microsoft.Extensions.Configuration.IConfiguration config)
    {
        var origin = config["ElectronicSignature:Documenso:ReturnOrigin"];
        if (string.IsNullOrWhiteSpace(origin)) origin = "https://wekaza.pt";
        var uri = new Uri(origin);
        if ((uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Origem de verificação inválida.");
        return new Uri(uri, "/verificar").AbsoluteUri;
    }

    public static async Task<DateTime?> MatchAsync(LeasingDbContext db, string hex, CancellationToken token = default)
    {
        if (hex.Length != 64 || !hex.All(Uri.IsHexDigit)) return null;
        var hash = Convert.ToBase64String(Convert.FromHexString(hex));
        var lease = await db.Leases.AsNoTracking().Include(l => l.Signatures)
            .FirstOrDefaultAsync(l => l.Signatures.Any(s => s.SignedFileHash == hash), token);
        return lease != null && IsCompleted(lease, hash) ? lease.ContractSignedAt : null;
    }

    internal static bool IsCompleted(Lease lease, string hash) =>
        lease.ContractType == "Official" && lease.SignatureProvider == "Documenso" &&
        lease.ContractSignedAt.HasValue && lease.ProviderSealCheckedAt.HasValue && lease.ProviderSealSha256?.Length == 64 &&
        lease.RequiredSignaturesCount >= 2 && lease.Signatures.Count == lease.RequiredSignaturesCount &&
        (lease.RequiredSignaturesCount <= 4 || ValidExtendedRoster(lease)) &&
        lease.Signatures.All(s => s.Signed && s.SignedAt.HasValue && s.VerificationError == null &&
            s.SignedFileHash == hash && s.SignedFilePath != null && s.SignedFilePath == lease.ContractFilePath);

    private static bool ValidExtendedRoster(Lease lease)
    {
        var signers = lease.Signatures.OrderBy(s => s.SequenceOrder).ToArray();
        if (signers.Any(s => s.UserId == Guid.Empty) ||
            signers.Select(s => s.UserId).Distinct().Count() != signers.Length ||
            !signers.Select(s => s.SequenceOrder).SequenceEqual(Enumerable.Range(1, signers.Length))) return false;
        var expected = new List<(LeaseSignatoryRole, Guid)>
        {
            (LeaseSignatoryRole.Landlord, lease.LandlordId), (LeaseSignatoryRole.Tenant, lease.TenantId)
        };
        if (lease.CoTenantId is Guid co) expected.Add((LeaseSignatoryRole.CoTenant, co));
        if ((lease.GuarantorUserId ?? lease.GuarantorRecordId) is Guid guarantor)
            expected.Add((LeaseSignatoryRole.Guarantor, guarantor));
        return signers.Take(expected.Count).Select(s => (s.Role, s.UserId)).SequenceEqual(expected) &&
            signers.Skip(expected.Count).All(s => s.Role is LeaseSignatoryRole.CoLandlord or LeaseSignatoryRole.ConsentingOwner);
    }

    public static async Task<byte[]> CreateAsync(LeasingDbContext db, Guid id, Guid actor, Guid? guestApplication = null,
        TrustRent.Modules.Leasing.Contracts.Interfaces.IContractGenerationService? documents = null)
    {
        var lease = await db.Leases.AsNoTracking().Include(l => l.Signatures)
            .SingleOrDefaultAsync(l => l.Id == id && l.Signatures.Any(s => s.UserId == actor));
        if (lease == null || (guestApplication.HasValue && (lease.ApplicationId != guestApplication ||
            lease.GuarantorRecordId != actor || lease.GuarantorUserId.HasValue)))
            throw new UnauthorizedAccessException();
        var hash = lease.Signatures.First().SignedFileHash;
        if (hash == null || !IsCompleted(lease, hash)) throw new InvalidOperationException();
        var signed = documents != null
            ? await documents.GetContractBytesAsync(id, lease.ContractFilePath!)
            : await File.ReadAllBytesAsync(lease.ContractFilePath!);
        ContractEvidence.RequireHash(signed, hash);
        var events = await db.LeaseHistories.AsNoTracking().Where(h => h.LeaseId == id &&
            (h.Action == "SigningSessionOpened" || h.Action == "ProviderSignatureRecorded")).OrderBy(h => h.CreatedAt).ToListAsync();
        return Render(lease, events, hash);
    }

    private static string? Field(LeaseHistory? entry, string name)
    {
        if (entry?.EventData == null) return null;
        using var content = JsonDocument.Parse(entry.EventData);
        return content.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    private static string Utc(DateTime? time) => time?.ToString("dd/MM/yyyy HH:mm:ss 'UTC'") ?? "Sem registo";
    private static string Hex(string hash) => Convert.ToHexString(Convert.FromBase64String(hash));

    internal static byte[] Render(Lease lease, List<LeaseHistory> events, string hash)
    {
        const string teal = "#115D59";
        var completion = events.LastOrDefault(e => e.Action == "ProviderSignatureRecorded" && Field(e, "FinalHash") == hash);
        return Document.Create(document => document.Page(page =>
        {
            page.Size(QuestPDF.Helpers.PageSizes.A4);
            page.Margin(44);
            page.DefaultTextStyle(s => s.FontSize(10).FontColor("#172F35").LineHeight(1.3f));
            page.Header().Row(row =>
            {
                row.RelativeItem().Text("WeKaza").FontSize(20).Bold().FontColor(teal);
                row.AutoItem().AlignMiddle().Text("ARRENDAMENTO   /   REGISTO DE ASSINATURAS").FontSize(9).SemiBold();
            });
            page.Content().PaddingVertical(18).Column(c =>
            {
                c.Item().Text("Comprovativo de assinatura eletrónica").FontSize(20).Bold();
                c.Item().PaddingVertical(5).Text($"Contrato {lease.Id}");
                c.Item().Text($"Documenso  ·  {lease.ExternalSigningRequestId}");
                c.Item().PaddingVertical(14).Background("#ECF6F4").Padding(12)
                    .Text($"Conclusão registada em {Utc(lease.ContractSignedAt)}").SemiBold().FontColor(teal);
                foreach (var s in lease.Signatures.OrderBy(s => s.SequenceOrder))
                {
                    var consent = events.LastOrDefault(e => e.ActorId == s.UserId && e.Action == "SigningSessionOpened" &&
                        Field(e, "ContractFileHash") == lease.ContractFileHash && Field(e, "ExternalSignerId") == s.ExternalSignerId &&
                        Field(e, "ExternalSigningRequestId") == lease.ExternalSigningRequestId);
                    var role = s.Role switch
                    {
                        LeaseSignatoryRole.Landlord => "Senhorio", LeaseSignatoryRole.Tenant => "Arrendatário",
                        LeaseSignatoryRole.CoTenant => "Coarrendatário", LeaseSignatoryRole.Guarantor => "Fiador",
                        LeaseSignatoryRole.CoLandlord => "Senhorio adicional",
                        LeaseSignatoryRole.ConsentingOwner => "Comproprietário · assentimento",
                        _ => "Outorgante"
                    };
                    c.Item().PaddingTop(7).Text($"{s.SequenceOrder}. {role}   ·   Assinatura em {Utc(s.SignedAt)}").SemiBold();
                    var version = Field(consent, "ConsentVersion");
                    if (DateTime.TryParse(Field(consent, "AcceptedAtUtc"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var accepted))
                        c.Item().Text($"Convenção e assinatura eletrónica aceites ({version})   ·   {Utc(accepted)}").FontSize(9);
                    else
                        c.Item().Text($"Consentimento {version} e confirmação do código   ·   {Utc(consent?.CreatedAt)}").FontSize(9);
                }
                c.Item().PaddingTop(17).Text("Integridade dos documentos").FontSize(14).Bold().FontColor(teal);
                void Digest(string label, string value)
                {
                    c.Item().PaddingTop(6).Text(label + "  ·  SHA-256").SemiBold();
                    c.Item().Text(value).FontSize(8);
                }
                Digest("Minuta", Hex(lease.ContractFileHash!));
                Digest("Contrato final", Hex(hash));
                Digest("Certificado do serviço", lease.ProviderSealSha256!);
                if (Field(completion, "AuditSha256") is { } audit) Digest("Registo de eventos", Hex(audit));
                c.Item().PaddingTop(10).Text($"Selo verificado pela WeKaza em {Utc(lease.ProviderSealCheckedAt)}.");
                if (DateTimeOffset.TryParse(Field(completion, "VerifiedTimestampUtc"), out var stamp))
                {
                    c.Item().Text($"Selo temporal verificado em {Utc(stamp.UtcDateTime)}.");
                    if (DateTimeOffset.TryParse(Field(completion, "VerifiedArchiveTimestampUtc"), out var archived))
                        c.Item().Text($"Selo temporal de arquivo verificado em {Utc(archived.UtcDateTime)}.");
                    Digest("Certificado do selo temporal", Field(completion, "TimestampSignerSha256")!);
                }
                else c.Item().Text("Sem confirmação independente da hora do selo.");
                c.Item().PaddingTop(16).Text("Guarde o PDF original e este comprovativo. Consulte a página de verificação da WeKaza para comparar o ficheiro final. O selo do serviço não certifica individualmente a identidade dos outorgantes. Se não reconhecer uma assinatura, contacte o apoio da WeKaza.").FontSize(9);
            });
            page.Footer().Text("WeKaza   ·   Comprovativo emitido separadamente do contrato").FontSize(8).FontColor(teal);
        })).GeneratePdf();
    }
}
