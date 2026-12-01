namespace TrustRent.Shared.Contracts.Interfaces;

/// <summary>
/// Cross-module retention service for GDPR art. 5(1)(e) erasure of rejected rental
/// applicants' personal data and income-validation artifacts after the configured window.
/// </summary>
public interface IRejectedApplicantRetentionService
{
    Task<int> PurgeRejectedApplicantsAsync(CancellationToken ct = default);
}
