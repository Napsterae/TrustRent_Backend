using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Storage;

namespace TrustRent.Api.Services;

public sealed class ApplicationDeliveryGate(AdminDbContext admin, LeasingDbContext db,
    ApplicationDocuments? room = null) : IDeliveryGate
{
    public Task RequireBeforeActivationAsync(Guid applicationId, Guid leaseId, CancellationToken ct = default) =>
        RequireAsync(applicationId, leaseId, false, ct);

    public Task RequireBeforeStartAsync(Guid applicationId, Guid leaseId, CancellationToken ct = default) =>
        RequireAsync(applicationId, leaseId, true, ct);

    public async Task<string?> DashboardRequirementAsync(Guid applicationId, Guid leaseId, Guid actor, CancellationToken ct)
    {
        var policy = await TrustPolicy.LoadAsync(admin);
        if (!policy.ApplicationDocuments && !await db.Deliveries.AnyAsync(d => d.ApplicationId == applicationId, ct))
            return null;
        return room == null ? "Review" : await room.DashboardRequirementAsync(applicationId, leaseId, actor, ct);
    }

    private async Task RequireAsync(Guid applicationId, Guid leaseId, bool freeze, CancellationToken ct)
    {
        var policy = await TrustPolicy.LoadAsync(admin);
        if (!policy.ApplicationDocuments && !await db.Deliveries.AnyAsync(d => d.ApplicationId == applicationId, ct))
            return;
        if (room == null) throw new InvalidOperationException("A entrega de documentos está temporariamente indisponível.");
        await room.RequireAsync(applicationId, leaseId, freeze, ct);
    }
}
