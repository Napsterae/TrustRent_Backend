using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Modules.Leasing.Jobs;

public interface IMonthlyRentCollectionJob
{
    Task ExecuteAsync();
    Task RetryRentAsync(Guid leaseId, Guid tenantId, DateTime billingPeriod, int attempt, decimal? customAmount = null);
}

public class MonthlyRentCollectionJob : IMonthlyRentCollectionJob
{
    private readonly LeasingDbContext _db;
    private readonly IStripePaymentService _paymentService;
    private readonly ILogger<MonthlyRentCollectionJob> _logger;
    private readonly LeaseBoundaryProcessor _boundaries;
    private readonly RentIncreaseProcessor _increases;
    private readonly IArrearsService? _arrearsService;

    // Optional parameter preserved for unit-test compatibility; DI always injects IArrearsService.
    public MonthlyRentCollectionJob(
        LeasingDbContext db,
        IStripePaymentService paymentService,
        ILogger<MonthlyRentCollectionJob> logger,
        RentIncreaseProcessor increases,
        INotificationService notifications,
        IArrearsService? arrearsService = null)
    {
        _increases = increases;
        _boundaries = new LeaseBoundaryProcessor(db, notifications, logger);
        _db = db;
        _paymentService = paymentService;
        _logger = logger;
        _arrearsService = arrearsService;
    }

    public async Task ExecuteAsync()
    {
        var today = LeaseDecisionPolicy.Today;
        await _boundaries.ProcessAsync(today);
        await _increases.ApplyDueAsync(today);
        _logger.LogInformation("Starting monthly rent collection for {Date}", today);

        // Collect rent on the same day-of-month as lease start date.
        // Handle months with fewer days: a lease starting on the 31st collects on the
        // last day of shorter months (e.g. Feb 28/29, Apr 30).
        var dueLeases = await _db.Leases.AsNoTracking().Include(l => l.Disputes)
            .Where(l => l.Status == LeaseStatus.Active
                && l.EndDate > today)
            .ToListAsync();

        // Filter in-memory for the day-of-month match with edge-case handling
        var dueToday = dueLeases.Where(l => RentSchedule.IsBillable(l, today)
            && !RentDisputePolicy.Held(l, today) && RentSchedule.DueDate(l, today) == today).ToList();

        _logger.LogInformation("Found {Count} leases due for rent collection (of {Total} active leases)",
            dueToday.Count, dueLeases.Count);

        foreach (var lease in dueToday)
        {
            foreach (var (tenantId, amount) in RentSchedule.GetExpectedPayers(lease, RentSchedule.PeriodRent(lease, today, lease.MonthlyRent)))
            {
                if (amount <= 0) continue;
                try
                {
                    await _paymentService.CreateMonthlyRentPaymentAsync(lease.Id, tenantId, today, 0, amount);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to collect rent for lease {LeaseId} and payer {TenantId}", lease.Id, tenantId);
                }
            }
        }

        if (_arrearsService != null)
        {
            try
            {
                await _arrearsService.UpdateLateStatesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to update late rent states after monthly collection");
            }
        }

        _logger.LogInformation("Monthly rent collection completed");
    }

    /// <summary>
    /// Retry a failed monthly rent payment. Called by Hangfire after a scheduled retry delay.
    /// Passes the attempt number so CreateMonthlyRentPaymentAsync generates a distinct
    /// idempotency key (e.g. rent_..._r1) — each retry creates a fresh PaymentIntent.
    /// The billing-period-wide success check prevents duplicate charges if a prior attempt
    /// already succeeded.
    /// </summary>
    public async Task RetryRentAsync(Guid leaseId, Guid tenantId, DateTime billingPeriod, int attempt, decimal? customAmount = null)
    {
        _logger.LogInformation("Retrying monthly rent collection for lease {LeaseId} (attempt {Attempt}, period {Period})",
            leaseId, attempt, billingPeriod.ToString("yyyy-MM"));

        try
        {
            var result = await _paymentService.CreateMonthlyRentPaymentAsync(leaseId, tenantId, billingPeriod, attempt, customAmount);
            if (result != null)
            {
                _logger.LogInformation("Retry {Attempt} succeeded for lease {LeaseId}", attempt, leaseId);
            }
            else
            {
                _logger.LogInformation("Retry {Attempt} skipped for lease {LeaseId} — payment already succeeded or not needed", attempt, leaseId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Retry {Attempt} failed for lease {LeaseId}", attempt, leaseId);
            // If the Stripe payment fails, the HandlePaymentFailedAsync webhook handler
            // will schedule the next retry. If CreateMonthlyRentPaymentAsync itself throws
            // (e.g., no payment method), the retry chain ends — the tenant must update
            // their payment method and pay on demand.
        }
    }
}
