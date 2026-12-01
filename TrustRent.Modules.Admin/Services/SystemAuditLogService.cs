using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Modules.Admin.Services;

public class SystemAuditLogService : ISystemAuditLogService
{
    private readonly IAuditLogService _audit;

    public SystemAuditLogService(IAuditLogService audit)
    {
        _audit = audit;
    }

    public Task WriteAsync(
        string action,
        string entityType,
        string? entityId,
        string? beforeJson,
        string? afterJson,
        string? reason,
        CancellationToken ct = default)
        => _audit.WriteAsync(
            adminUserId: Guid.Empty,
            action: action,
            entityType: entityType,
            entityId: entityId,
            beforeJson: beforeJson,
            afterJson: afterJson,
            reason: reason,
            ip: null,
            userAgent: null,
            correlationId: null,
            ct: ct);
}
