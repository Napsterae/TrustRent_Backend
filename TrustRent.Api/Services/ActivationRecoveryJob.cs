using Hangfire;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Services;

// Repair interrupted handoffs between the leasing transaction, catalog and background worker.
// Never create an intent, accept terms, sign a document or infer payment in this job.
public sealed class ActivationRecoveryJob(LeasingDbContext leasing, CatalogDbContext catalog,
    ICatalogAccessService access, IBackgroundJobClient jobs)
{
    public async Task ExecuteAsync()
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-5);
        var candidates = await catalog.Applications.AsNoTracking().Where(a =>
            a.Status == ApplicationStatus.LeaseStartDateProposed ||
            a.Status == ApplicationStatus.LeaseStartDateConfirmed ||
            a.Status == ApplicationStatus.GeneratingContract ||
            a.Status == ApplicationStatus.ContractPendingSignature ||
            a.Status == ApplicationStatus.AwaitingPayment)
            .Select(a => new { a.Id, a.Status, a.LeaseId }).ToDictionaryAsync(a => a.Id);
        if (candidates.Count == 0) return;
        var ids = candidates.Keys.ToArray();
        var leases = await leasing.Leases.AsNoTracking().Where(l => ids.Contains(l.ApplicationId) &&
            l.RequiresServiceActivation && l.ManagementEndedAt == null && (l.UpdatedAt ?? l.CreatedAt) < cutoff &&
            l.Status != LeaseStatus.Cancelled && l.Status != LeaseStatus.Expired && l.Status != LeaseStatus.TerminatedEarly)
            .ToListAsync();
        foreach (var lease in leases)
        {
            var app = candidates[lease.ApplicationId];
            if (app.LeaseId.HasValue && app.LeaseId != lease.Id) continue;
            if (lease.Status != LeaseStatus.AwaitingServiceActivation && !ServicePricing.Activated(lease)) continue;
            var expected = lease.Status switch
            {
                LeaseStatus.AwaitingServiceActivation => ApplicationStatus.LeaseStartDateConfirmed,
                LeaseStatus.GeneratingContract => ApplicationStatus.GeneratingContract,
                LeaseStatus.AwaitingSignatures or LeaseStatus.PendingLandlordSignature or LeaseStatus.PendingTenantSignature
                    or LeaseStatus.PendingCoTenantSignature or LeaseStatus.PendingGuarantorSignature => ApplicationStatus.ContractPendingSignature,
                LeaseStatus.AwaitingPayment => ApplicationStatus.AwaitingPayment,
                LeaseStatus.Active => ApplicationStatus.LeaseActive,
                _ => app.Status
            };
            if (Stage(expected) > Stage(app.Status))
                await access.UpdateApplicationStatusAsync(app.Id, (int)expected, Guid.Empty,
                    "Sincronização da candidatura", "Estado recuperado a partir do arrendamento.");
            if (lease.Status == LeaseStatus.GeneratingContract && lease.ContractType == "Official" &&
                lease.ContractGeneratedAt == null && Stage(app.Status) <= Stage(ApplicationStatus.GeneratingContract))
                jobs.Enqueue<IContractGenerationJob>(worker => worker.GenerateContractAsync(lease.Id));
        }
    }

    private static int Stage(ApplicationStatus status) => status switch
    {
        ApplicationStatus.LeaseStartDateProposed => 1,
        ApplicationStatus.LeaseStartDateConfirmed => 2,
        ApplicationStatus.GeneratingContract => 3,
        ApplicationStatus.ContractPendingSignature => 4,
        ApplicationStatus.AwaitingPayment => 5,
        ApplicationStatus.LeaseActive => 6,
        _ => 0
    };
}
