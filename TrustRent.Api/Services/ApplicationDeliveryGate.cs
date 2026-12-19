using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Storage;

namespace TrustRent.Api.Services;

public sealed class ApplicationDeliveryGate(AdminDbContext admin, LeasingDbContext db,
    ApplicationDocuments? room = null) : IDeliveryGate
{
    public async Task RequireBeforeStartAsync(Guid applicationId, Guid leaseId, CancellationToken ct = default)
    {
        var policy = await TrustPolicy.LoadAsync(admin);
        if (!policy.ApplicationDocuments && !await db.Deliveries.AnyAsync(d => d.ApplicationId == applicationId, ct))
            return;
        if (room == null) throw new InvalidOperationException("A entrega de documentos está temporariamente indisponível.");
        await room.RequireAsync(applicationId, leaseId, ct);
    }
}
