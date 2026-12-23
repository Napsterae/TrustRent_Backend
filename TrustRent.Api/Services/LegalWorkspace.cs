using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Communications;
using static TrustRent.Modules.Leasing.Services.RepairWorkflow;

namespace TrustRent.Api.Services;

public sealed record LegalIntake(Guid Revision, bool Paused);
public sealed record LegalUpdate(Guid Revision, string Kind, string? Content = null, int? FeeCents = null,
    DateTimeOffset? Consultation = null, Guid? ProposalId = null, bool Confirmed = false);

public sealed partial class RepairPartners
{
    private static readonly string[] ProgressOptions = ["Em análise", "Aguarda documentos", "Em preparação", "Concluído"];

    public async Task SetIntakeAsync(Guid user, LegalIntake input, CancellationToken ct)
    {
        if (!LegalEnabled) throw new KeyNotFoundException();
        await EmailAsync(user, ct);
        var profile = await db.RepairPartners.SingleOrDefaultAsync(p => p.Id == user && p.IsLawyer &&
            p.Status == PartnerStatus.Approved, ct) ?? throw new KeyNotFoundException();
        Check(profile.Revision == input.Revision);
        profile.LegalIntakePaused = input.Paused;
        profile.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
    }

    private async Task<LegalRequest> RequireSharedAsync(Guid id, Guid user, CancellationToken ct)
    {
        var row = await CaseAsync(id, user, ct);
        if (row.Status != LegalStatus.Shared) throw new UnauthorizedAccessException();
        var lease = await LegalLeaseAsync(row.LeaseId, row.RequesterId, ct, row.Historical);
        if (Parties(lease).Contains(row.LawyerId) || !await db.RepairPartners.AsNoTracking().AnyAsync(
                p => p.Id == row.LawyerId && p.IsLawyer && p.Status == PartnerStatus.Approved, ct))
            throw new UnauthorizedAccessException();
        if (user != row.LawyerId) await EmailAsync(row.LawyerId, ct);
        return row;
    }

    public async Task<object> WorkspaceAsync(Guid id, Guid user, int skip, CancellationToken ct)
    {
        var row = await RequireSharedAsync(id, user, ct);
        Check(skip >= 0);
        const int size = 40;
        var query = db.LegalEntries.AsNoTracking().Where(e => e.RequestId == id);
        var page = await query.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
            .Skip(skip).Take(size + 1).ToListAsync(ct);
        var proposals = await query.Where(e => e.Id == row.PendingConsultationId || e.Id == row.PendingFeeId ||
            e.Id == row.AgreedFeeId).ToListAsync(ct);
        await ConfirmLegalAccessAsync(row, ct);
        Audit(row, user, "openWorkspace");
        await db.SaveChangesAsync(ct);
        return new
        {
            row.Revision, row.ExpiresAt, row.IncludeContract, row.IncludePayments, row.Progress,
            row.ConsultationAtUtc, progressOptions = ProgressOptions,
            canRenew = row.RequesterId == user && row.ExpiresAt <= DateTime.UtcNow.AddDays(7),
            fee = proposals.SingleOrDefault(e => e.Id == row.PendingFeeId),
            acceptedFee = proposals.SingleOrDefault(e => e.Id == row.AgreedFeeId),
            appointment = proposals.SingleOrDefault(e => e.Id == row.PendingConsultationId),
            entries = page.Take(size), next = page.Count > size ? skip + size : (int?)null,
        };
    }

    public async Task UpdateWorkspaceAsync(Guid id, Guid user, LegalUpdate input, CancellationToken ct)
    {
        var row = await RequireSharedAsync(id, user, ct);
        Check(input.Revision == row.Revision);
        var now = DateTime.UtcNow;
        var lawyer = user == row.LawyerId;
        var entry = new LegalEntry { RequestId = id, FromLawyer = lawyer, Kind = input.Kind, CreatedAt = now };
        switch (input.Kind)
        {
            case "message":
                entry.Content = Description(input.Content);
                break;
            case "progress" when lawyer:
                Check(ProgressOptions.Contains(input.Content));
                row.Progress = entry.Content = input.Content!;
                break;
            case "fee" when lawyer:
                Check(row.AgreedFeeId == null && input.FeeCents is > 0 and <= 100000000,
                    "Confirma o valor dos honorários e se já existe uma proposta aceite.");
                entry.Content = Description(input.Content);
                entry.FeeCents = input.FeeCents;
                row.PendingFeeId = entry.Id;
                break;
            case "acceptFee" or "declineFee" when !lawyer:
                Check(row.PendingFeeId.HasValue && input.ProposalId == row.PendingFeeId);
                entry.ProposalId = row.PendingFeeId;
                if (input.Kind == "acceptFee")
                {
                    Check(input.Confirmed, "Confirma o valor e o âmbito dos honorários.");
                    row.AgreedFeeId = row.PendingFeeId;
                }
                row.PendingFeeId = null;
                break;
            case "consultation":
                var time = input.Consultation?.UtcDateTime;
                Check(time > now && time < row.ExpiresAt, "Escolhe uma data futura dentro do prazo de acesso.");
                entry.Content = Description(input.Content);
                entry.ConsultationAtUtc = time;
                row.PendingConsultationId = entry.Id;
                break;
            case "acceptConsultation" or "declineConsultation":
                Check(row.PendingConsultationId.HasValue && input.ProposalId == row.PendingConsultationId);
                var offer = await db.LegalEntries.SingleAsync(e => e.Id == input.ProposalId && e.RequestId == id, ct);
                Check(lawyer != offer.FromLawyer, "Apenas a outra pessoa pode responder à proposta.");
                entry.ProposalId = offer.Id;
                if (input.Kind == "acceptConsultation")
                {
                    Check(offer.ConsultationAtUtc > now, "Este horário já passou.");
                    row.ConsultationAtUtc = entry.ConsultationAtUtc = offer.ConsultationAtUtc;
                }
                row.PendingConsultationId = null;
                break;
            case "renew" when !lawyer:
                Check(input.Confirmed && row.ExpiresAt <= now.AddDays(7), "Confirma a renovação nos últimos sete dias.");
                row.ExpiresAt = row.ExpiresAt.AddDays(30);
                entry.Content = $"Até {row.ExpiresAt:dd/MM/yyyy HH:mm} UTC";
                break;
            default:
                throw new UnauthorizedAccessException();
        }
        await PublishAsync(row, user, entry, ct);
    }

    private static string Description(string? text)
    {
        var value = text?.Trim();
        Check(value?.Length is > 0 and <= 2000 && !value.Contains('\0'), "Escreve entre 1 e 2000 caracteres.");
        return value!;
    }

    private async Task PublishAsync(LegalRequest row, Guid user, LegalEntry entry, CancellationToken ct)
    {
        Check(row.ExpiresAt > DateTime.UtcNow);
        row.Revision = Guid.NewGuid();
        db.LegalEntries.Add(entry);
        Audit(row, user, entry.Kind);
        await db.SaveChangesAsync(ct);
        var requester = row.RequesterId == user;
        await mail.NotifyAsync([requester ? row.LawyerId : row.RequesterId], "Tens uma atualização no teu pedido privado.",
            requester ? "/parceiros?apoio=" + row.Id : "/apoio-juridico/" + row.LeaseId,
            CommunicationEmailTemplateKeys.LegalUpdate, requester ? "partnerLegal" : "legal", requester ? row.Id : row.LeaseId);
    }

    public async Task UploadLegalAsync(Guid id, Guid user, Guid revision, string label,
        Func<Task<byte[]>> read, IApplicationPdfScanner scanner, CancellationToken ct)
    {
        var row = await RequireSharedAsync(id, user, ct);
        Check(row.Revision == revision);
        var entry = new LegalEntry { RequestId = id, FromLawyer = row.LawyerId == user,
            Kind = "document", Content = Description(label) };
        Check(entry.Content.Length <= 120 && await db.LegalEntries.CountAsync(
            e => e.RequestId == id && e.Kind == "document", ct) < 30, "Limite de 30 documentos por pedido e 120 caracteres por título.");
        var bytes = await read();
        await scanner.InspectAsync(bytes, null, ct);
        await ConfirmLegalAccessAsync(row, ct);
        db.LegalAttachments.Add(new LegalAttachment { Id = entry.Id, Content = Convert.ToBase64String(bytes) });
        await PublishAsync(row, user, entry, ct);
    }

    public async Task<byte[]> DownloadLegalAsync(Guid id, Guid user, Guid file, CancellationToken ct)
    {
        var row = await RequireSharedAsync(id, user, ct);
        var content = await (from entry in db.LegalEntries.AsNoTracking()
                             join pdf in db.LegalAttachments on entry.Id equals pdf.Id
                             where entry.RequestId == id && entry.Id == file && entry.Kind == "document"
                             select pdf.Content).SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException();
        await ConfirmLegalAccessAsync(row, ct);
        Audit(row, user, "downloadDocument");
        await db.SaveChangesAsync(ct);
        return Convert.FromBase64String(content);
    }
}
