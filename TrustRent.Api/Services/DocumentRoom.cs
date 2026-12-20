using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Leasing.Storage;

namespace TrustRent.Api.Services;

public sealed class RoomConflictException(string message) : InvalidOperationException(message);

public sealed partial class ApplicationDocuments
{
    public const string StatementVersion = "energy-receipt-1";
    public const string Statement = "Confirmo que recebi o certificado energético deste imóvel e que tive a possibilidade de guardar uma cópia.";
    private const string Locked = "A assinatura ou confirmação já começou. Não é possível substituir documentos.";
    private const string Missing = "É necessário disponibilizar o certificado energético atual e obter a confirmação de cada inquilino antes de continuar.";

    private static bool CurrentCertificate(Scope scope) => scope.EnergyBinding != null &&
        scope.Expiry?.Date >= TrustRent.Modules.Leasing.Services.NoticeDeliveryRules.LocalDate(DateTime.UtcNow).ToDateTime(TimeOnly.MinValue);

    private static bool Allowed(Purpose kind, TrustPolicy policy) => kind switch
    {
        Purpose.Energy => true,
        Purpose.Condominium => policy.AllowCondominiumRules,
        Purpose.Inventory => policy.AllowInventory,
        Purpose.Instructions => policy.AllowInstructions,
        _ => false
    };

    private IQueryable<DocumentDelivery> Current(Guid id) => leases.Deliveries.Include(d => d.File)
        .Include(d => d.Receipts).Where(d => d.ApplicationId == id && d.SupersededAt == null);

    private Task LockAsync(Guid id, CancellationToken ct) => leases.Database.IsNpgsql()
        ? leases.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({BitConverter.ToInt64(id.ToByteArray())})", ct)
        : Task.CompletedTask;

    private static bool HasCapacity(Purpose kind, List<DocumentDelivery> current, int max)
    {
        if (kind == Purpose.Energy || current.Any(d => d.Purpose == kind)) return true;
        // Reserve one place for the mandatory certificate even before it is uploaded.
        return current.Count(d => d.Purpose != Purpose.Energy && TemporaryFiles.Available(d.File, DateTime.UtcNow)) < max - 1;
    }

    public async Task<object?> DescribeAsync(Guid id, Guid actor, CancellationToken ct)
    {
        var scope = await ResolveAsync(id, ct);
        if (scope == null || !scope.Parties.Contains(actor)) return null;
        var policy = await TrustPolicy.LoadAsync(admin);
        var all = await Current(id).AsNoTracking().ToListAsync(ct);
        if ((!policy.ApplicationDocuments || !scope.Accepting) && all.Count == 0) return null;
        var owner = actor == scope.Parties[0];
        var now = DateTime.UtcNow;
        var locked = all.Any(d => d.LockedAt.HasValue) || !scope.Accepting;
        var visible = all.Where(d => d.File.Audience == scope.Audience).ToList();
        foreach (var delivery in visible) TemporaryFiles.Update(delivery.File, now, scope.CompletedAt, false);
        var files = visible.Select(d => new
        {
            d.Id, kind = d.Purpose.ToString(), d.SharedAt, d.File.ExpiresAt,
            available = TemporaryFiles.Available(d.File, now),
            matches = d.Purpose != Purpose.Energy || (CurrentCertificate(scope) && d.CertificateBinding == scope.EnergyBinding),
            opened = d.Receipts.Any(r => r.UserId == actor && r.OpenedAt.HasValue),
            confirmed = d.Receipts.Any(r => r.UserId == actor && r.ConfirmedAt.HasValue),
            confirmedCount = owner ? d.Receipts.Count(r => r.ConfirmedAt.HasValue) : (int?)null,
            requiredCount = owner ? d.Receipts.Count : (int?)null
        }).ToArray();
        return new
        {
            owner, locked, policy.MaxPdfMb, statement = Statement, statementVersion = StatementVersion,
            certificateCurrent = CurrentCertificate(scope),
            categories = Enum.GetValues<Purpose>().Where(k => Allowed(k, policy) && HasCapacity(k, all, policy.MaxDocuments)).Select(k => k.ToString()),
            files, required = !locked
        };
    }

    private async Task<(Scope Scope, TrustPolicy Policy)> UploadContextAsync(Guid id, Guid actor, Purpose purpose, CancellationToken ct)
    {
        var scope = await ResolveAsync(id, ct);
        if (scope == null || scope.Parties[0] != actor) throw new UnauthorizedAccessException();
        var policy = await TrustPolicy.LoadAsync(admin);
        if (!policy.ApplicationDocuments && !await Current(id).AnyAsync(ct)) throw new UnauthorizedAccessException();
        if (!scope.Accepting || await Current(id).AnyAsync(d => d.LockedAt != null, ct))
            throw new RoomConflictException(Locked);
        if (!Allowed(purpose, policy)) throw new InvalidDataException("Categoria de documento indisponível.");
        if (purpose == Purpose.Energy && !CurrentCertificate(scope))
            throw new InvalidDataException("Atualiza a referência, a classe e a validade do certificado no imóvel.");
        return (scope, policy);
    }

    public async Task<int> LimitAsync(Guid id, Guid actor, Purpose kind, CancellationToken ct) =>
        (await UploadContextAsync(id, actor, kind, ct)).Policy.MaxPdfMb * 1024 * 1024;

    public async Task<Guid> PublishAsync(Guid id, Guid actor, Purpose kind, byte[] pdf, Guid? previous,
        IApplicationPdfScanner scanner, CancellationToken ct)
    {
        var check = await UploadContextAsync(id, actor, kind, ct);
        if (pdf.Length > check.Policy.MaxPdfMb * 1024 * 1024) throw new InvalidDataException("O PDF excede o limite.");
        await scanner.InspectAsync(pdf, kind == Purpose.Energy ? check.Scope.Number : null, ct);
        await using var tx = leases.Database.IsNpgsql() ? await leases.Database.BeginTransactionAsync(ct) : null;
        await LockAsync(id, ct);
        var (scope, policy) = await UploadContextAsync(id, actor, kind, ct);
        var current = await Current(id).ToListAsync(ct);
        if (!HasCapacity(kind, current, policy.MaxDocuments))
            throw new RoomConflictException("Limite de documentos atingido. É necessário reservar espaço para o certificado.");
        var prior = current.SingleOrDefault(d => d.Purpose == kind);
        if (scope.Audience != check.Scope.Audience || scope.EnergyBinding != check.Scope.EnergyBinding
            || (prior?.Id != previous && !(previous == null && prior != null && prior.File.Audience != scope.Audience)))
            throw new RoomConflictException("Os dados mudaram. Atualiza a candidatura antes de continuar.");

        var now = DateTime.UtcNow;
        var stored = await temporary.SaveScannedAsync(id, kind, pdf, scope.Audience,
            new(policy.AfterCompletionDays, policy.InactivityDays, policy.WarningHours, policy.MaxDocuments, policy.MaxPdfMb),
            now, ct, prior?.Id);
        var newId = stored.Id;
        if (prior != null)
        {
            prior.SupersededAt = now;
            TemporaryFiles.Update(prior.File, now, null, true);
            await leases.SaveChangesAsync(ct);
        }
        var delivery = new DocumentDelivery
        {
            Id = newId, IssuerId = actor, ApplicationId = id, Purpose = kind, SharedAt = now,
            CertificateBinding = kind == Purpose.Energy ? scope.EnergyBinding : null,
            Receipts = scope.Parties.Skip(1).Select(person => new DocumentReceipt { UserId = person }).ToList()
        };
        leases.Deliveries.Add(delivery);
        await leases.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
        await NotifyRecipientsAsync(delivery, ct);
        return newId;
    }

    private async Task NotifyRecipientsAsync(DocumentDelivery delivery, CancellationToken ct)
    {
        foreach (var row in delivery.Receipts.Where(r => r.NotifiedAt == null))
        {
            try
            {
                await notifications.SendNotificationAsync(row.UserId, "application",
                    delivery.Purpose == Purpose.Energy
                        ? "Abre o certificado energético na candidatura e confirma a receção para o senhorio poder ativar a gestão."
                        : "O senhorio partilhou um documento do imóvel. Consulta a candidatura.", delivery.ApplicationId);
                row.NotifiedAt = DateTime.UtcNow;
                await leases.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Document notification pending for {Id}", delivery.Id);
            }
        }
    }

    public async Task<byte[]> OpenAsync(Guid id, Guid fileId, Guid actor, bool download, CancellationToken ct)
    {
        var delivery = await Current(id).SingleOrDefaultAsync(d => d.Id == fileId, ct) ?? throw new FileNotFoundException();
        var receipt = delivery.Receipts.SingleOrDefault(r => r.UserId == actor);
        if (receipt == null && delivery.IssuerId != actor) throw new FileNotFoundException();
        var bytes = await ReadAsync(id, fileId, actor, ct);
        if (receipt != null)
        {
            receipt.OpenedAt ??= DateTime.UtcNow;
            if (download) receipt.DownloadRequestedAt ??= DateTime.UtcNow;
            await leases.SaveChangesAsync(ct);
        }
        return bytes;
    }

    public async Task ConfirmAsync(Guid id, Guid fileId, Guid actor, string version, CancellationToken ct)
    {
        await using var tx = leases.Database.IsNpgsql() ? await leases.Database.BeginTransactionAsync(ct) : null;
        await LockAsync(id, ct);
        var scope = await ResolveAsync(id, ct);
        var delivery = await Current(id).SingleOrDefaultAsync(d => d.Id == fileId && d.Purpose == Purpose.Energy, ct);
        var receipt = delivery?.Receipts.SingleOrDefault(r => r.UserId == actor);
        if (scope == null || delivery == null || receipt == null || delivery.File.Audience != scope.Audience)
            throw new FileNotFoundException();
        if (version != StatementVersion || receipt.OpenedAt == null || !CurrentCertificate(scope) ||
            !TemporaryFiles.Available(delivery.File, DateTime.UtcNow) || delivery.CertificateBinding != scope.EnergyBinding)
            throw new RoomConflictException("Abre o certificado atual antes de confirmar a receção.");
        if (receipt.ConfirmedAt == null)
        {
            receipt.ConfirmedAt = DateTime.UtcNow;
            receipt.StatementVersion = version;
            TemporaryFiles.Update(delivery.File, receipt.ConfirmedAt.Value, null, false, receipt.ConfirmedAt);
            await leases.SaveChangesAsync(ct);
        }
        if (tx != null) await tx.CommitAsync(ct);
    }

    private static bool ValidCertificate(Scope scope, DocumentDelivery? delivery) =>
        delivery != null && delivery.File.Audience == scope.Audience && CurrentCertificate(scope) &&
        delivery.CertificateBinding == scope.EnergyBinding && TemporaryFiles.Available(delivery.File, DateTime.UtcNow);

    private static bool ConfirmedBy(DocumentDelivery delivery, Guid user) =>
        delivery.Receipts.Any(r => r.UserId == user && r.ConfirmedAt.HasValue &&
            r.StatementVersion == StatementVersion && r.OpenedAt.HasValue);

    internal async Task<string?> DashboardRequirementAsync(Guid id, Guid leaseId, Guid actor, CancellationToken ct)
    {
        var scope = await ResolveAsync(id, ct);
        if (scope == null || scope.LeaseId != leaseId || !scope.Parties.Contains(actor)) return "Review";
        if (!scope.Accepting) return null;
        var delivery = await Current(id).AsNoTracking().SingleOrDefaultAsync(d => d.Purpose == Purpose.Energy, ct);
        if (delivery == null || !ValidCertificate(scope, delivery)) return "Share";
        var missing = scope.Parties.Skip(1).Where(user => !ConfirmedBy(delivery, user)).ToArray();
        return missing.Length == 0 ? null : missing.Contains(actor) ? "Confirm" : "Wait";
    }

    internal async Task RequireAsync(Guid id, Guid leaseId, bool freeze, CancellationToken ct)
    {
        if (leases.Database.CurrentTransaction != null) await LockAsync(id, ct);
        var scope = await ResolveAsync(id, ct);
        var current = Current(id);
        // Preflight must not cache receipt state or freeze the file before a signing session exists.
        if (!freeze) current = current.AsNoTracking();
        var delivery = await current.SingleOrDefaultAsync(d => d.Purpose == Purpose.Energy, ct);
        if (scope == null || scope.LeaseId != leaseId || !scope.Accepting || delivery == null ||
            !ValidCertificate(scope, delivery) || !scope.Parties.Skip(1).All(actor => ConfirmedBy(delivery, actor)))
            throw new RoomConflictException(Missing);
        // Verify that the exact original is still retrievable before issuing the envelope.
        _ = await temporary.ReadAsync(delivery.File, scope.Audience, DateTime.UtcNow, ct);
        if (!freeze) return;
        delivery.LockedAt = DateTime.UtcNow;
        delivery.LeaseId = leaseId;
    }
}
