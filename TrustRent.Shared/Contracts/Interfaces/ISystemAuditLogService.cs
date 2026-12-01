namespace TrustRent.Shared.Contracts.Interfaces;

/// <summary>
/// Cross-module bridge allowing automated background jobs (e.g. GDPR retention)
/// to append immutable entries to the Admin AuditLog with a system actor.
/// </summary>
public interface ISystemAuditLogService
{
    Task WriteAsync(
        string action,
        string entityType,
        string? entityId,
        string? beforeJson,
        string? afterJson,
        string? reason,
        CancellationToken ct = default);
}
