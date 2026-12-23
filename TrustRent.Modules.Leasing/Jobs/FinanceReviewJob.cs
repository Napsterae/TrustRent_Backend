using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Jobs;

public sealed class FinanceReviewJob(LeasingDbContext db, ILogger<FinanceReviewJob> logger)
{
    public record Counts(int UnresolvedPayments, int ExternalReports, int ActivationCredits);

    public async Task<Counts> ReadAsync(DateTime now, CancellationToken ct)
    {
        var cutoff = now.AddHours(-48);
        var payments = await db.Payments.CountAsync(p =>
            p.RequiresReconciliation || p.DisputedAmount != 0 || p.DisputeDebits != 0 ||
            (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Processing) &&
            (p.UpdatedAt ?? p.CreatedAt) <= cutoff, ct);
        var reports = await db.Set<FinanceEntry>().CountAsync(e => e.RentPeriod != null &&
            e.ClosedAt == null && e.AcceptedAt == null, ct);
        var credits = await db.ActivationCredits.CountAsync(c => c.State == CreditState.Review ||
            c.State == CreditState.RefundPending && c.UpdatedAt <= cutoff, ct);
        return new(payments, reports, credits);
    }

    [DisableConcurrentExecution(90)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        var counts = await ReadAsync(DateTime.UtcNow, ct);
        if (counts is { UnresolvedPayments: 0, ExternalReports: 0, ActivationCredits: 0 }) return;
        logger.LogWarning("Finance review needed. Payments {UnresolvedPayments}, external reports {ExternalReports}, activation credits {ActivationCredits}",
            counts.UnresolvedPayments, counts.ExternalReports, counts.ActivationCredits);
    }
}
