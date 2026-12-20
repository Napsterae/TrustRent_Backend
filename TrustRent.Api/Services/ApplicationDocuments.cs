using Hangfire;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Storage;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Services;

// Internal boundary for the application room. No unscanned HTTP upload handler.
public sealed partial class ApplicationDocuments(CatalogDbContext catalog, LeasingDbContext leases,
    AdminDbContext admin, TemporaryFiles temporary, INotificationService notifications,
    ILogger<ApplicationDocuments> logger)
{
    private sealed record Scope(Guid[] Parties, string Audience, DateTime? CompletedAt, bool Accepting,
        string? Number, DateTime? Expiry, string? EnergyBinding, Guid? LeaseId);

    private async Task<Scope?> ResolveAsync(Guid id, CancellationToken ct)
    {
        var app = await catalog.Applications.AsNoTracking().Include(a => a.Property).SingleOrDefaultAsync(a => a.Id == id, ct);
        if (app?.Property == null || app.DataPurgedAt != null || app.Status is not
            (ApplicationStatus.Accepted or ApplicationStatus.LeaseStartDateProposed or ApplicationStatus.LeaseStartDateConfirmed
            or ApplicationStatus.GeneratingContract or ApplicationStatus.ContractPendingSignature
            or ApplicationStatus.AwaitingPayment or ApplicationStatus.LeaseActive)) return null;

        var parties = new List<Guid> { app.Property.LandlordId, app.TenantId };
        if (app.CoTenantJoinedAt != null && app.CoTenantUserId is Guid second) parties.Add(second);
        if (parties.Contains(Guid.Empty) || parties.Distinct().Count() != parties.Count) return null;
        var binding = Encoding.UTF8.GetBytes($"{id:N}/{app.PropertyId:N}/" + string.Join("/", parties));
        var audience = Convert.ToHexString(SHA256.HashData(binding));
        var lease = await leases.Leases.AsNoTracking().Include(l => l.TermAcceptances)
            .SingleOrDefaultAsync(l => l.ApplicationId == id && (app.LeaseId == null || l.Id == app.LeaseId), ct);
        if (lease == null && app.LeaseId != null) return null;
        DateTime? completed = null;
        if (lease != null)
        {
            if (lease.Status == LeaseStatus.Cancelled || lease.LandlordId != parties[0] || lease.TenantId != parties[1]
                || lease.CoTenantId != (parties.Count == 3 ? parties[2] : (Guid?)null)) return null;
            if (lease.ContractType == "Official") completed = lease.ContractSignedAt;
            if (lease.ContractType == "Informal")
            {
                var required = new Guid?[] { lease.LandlordId, lease.TenantId, lease.CoTenantId,
                    lease.GuarantorUserId ?? lease.GuarantorRecordId };
                if (required.Where(u => u.HasValue).All(u => lease.TermAcceptances.Any(a => a.UserId == u)))
                    completed = lease.TermAcceptances.Max(a => a.AcceptedAt);
            }
        }
        var property = app.Property;
        var bindingText = $"{property.Id:N}/{property.EnergyCertificateNumber}/{property.EnergyClass}/{property.EnergyCertificateExpiryDate:yyyyMMdd}";
        var energy = string.IsNullOrWhiteSpace(property.EnergyClass) || string.IsNullOrWhiteSpace(property.EnergyCertificateNumber)
            ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bindingText)));
        return new Scope(parties.ToArray(), audience, completed, !app.Property.IsBlocked && completed == null &&
            string.IsNullOrEmpty(lease?.ExternalSigningRequestId) && lease?.TermAcceptances.Count is null or 0 &&
            app.Status is not (ApplicationStatus.AwaitingPayment or ApplicationStatus.LeaseActive),
            property.EnergyCertificateNumber, property.EnergyCertificateExpiryDate, energy, lease?.Id);
    }

    private async Task<byte[]> ReadAsync(Guid id, Guid fileId, Guid actor, CancellationToken ct)
    {
        var scope = await ResolveAsync(id, ct);
        if (scope == null || !scope.Parties.Contains(actor)) throw new FileNotFoundException();
        var file = await leases.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == fileId && d.ScopeId == id, ct)
            ?? throw new FileNotFoundException();
        var now = DateTime.UtcNow;
        TemporaryFiles.Update(file, now, scope.CompletedAt, false);
        return await temporary.ReadAsync(file, scope.Audience, now, ct);
    }

    [DisableConcurrentExecution(300)]
    public async Task SweepAsync(CancellationToken ct)
    {
        var ids = await leases.Documents.AsNoTracking().Where(d => d.Slot != null && d.State != DocumentState.Removed)
            .Select(d => d.Id).ToListAsync(ct);
        var failed = 0;
        foreach (var id in ids)
        {
            try
            {
                var file = await leases.Documents.SingleAsync(d => d.Id == id, ct);
                var scope = await ResolveAsync(file.ScopeId, ct);
                var now = DateTime.UtcNow;
                var revoked = scope == null || file.Audience != scope.Audience || file.State == DocumentState.Failed ||
                    (file.CreatedAt <= now.AddHours(-1) && (file.State == DocumentState.Writing ||
                        !await leases.Deliveries.AnyAsync(d => d.Id == id && d.SupersededAt == null, ct)));
                if (TemporaryFiles.Update(file, now, scope?.CompletedAt, revoked)) await leases.SaveChangesAsync(ct);
                if (scope != null && TemporaryFiles.Available(file, now))
                {
                    var delivery = await leases.Deliveries.Include(d => d.Receipts)
                        .SingleOrDefaultAsync(d => d.Id == id && d.SupersededAt == null, ct);
                    if (delivery != null) await NotifyRecipientsAsync(delivery, ct);
                }
                if (scope != null && file.WarnedAt == null && file.WarnAt <= now && TemporaryFiles.Available(file, now))
                {
                    for (var index = 0; index < scope.Parties.Length; index++)
                    {
                        var bit = 1 << index;
                        if ((file.WarningRecipients & bit) != 0) continue;
                        await notifications.SendNotificationAsync(scope.Parties[index], "application",
                            $"O acesso a um documento da candidatura termina em {file.ExpiresAt:dd/MM/yyyy HH:mm} UTC. Guarda uma cópia se precisares.", file.ScopeId);
                        file.WarningRecipients |= bit;
                        file.Revision = Guid.NewGuid();
                        await leases.SaveChangesAsync(ct);
                    }
                    file.WarnedAt = now;
                    await leases.SaveChangesAsync(ct);
                }
                await temporary.PurgeAsync(file, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Temporary file maintenance failed for {RecordId} ({Failure})", id, ex.GetType().Name);
                failed++;
            }
            finally { leases.ChangeTracker.Clear(); }
        }
        if (failed > 0) throw new InvalidOperationException($"Temporary storage failures: {failed}");
    }
}
