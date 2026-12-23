using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Hangfire;
using QuestPDF;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Stripe;
using System.Globalization;
using System.Text.Json;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared;
using TrustRent.Shared.Communications;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public partial class StripePaymentService : IStripePaymentService
{
    private readonly LeasingDbContext _db;
    private readonly ILeaseAccessService _leaseAccessService;
    private readonly ILeaseActivationService _leaseActivationService;
    private readonly IStripeAccountService _stripeAccountService;
    private readonly INotificationService _notificationService;
    private readonly ILogger<StripePaymentService> _logger;
    private readonly IBackgroundJobClient _backgroundJobs;
    private readonly ICommunicationContentService? _communicationContentService;
    private readonly IEmailService? _emailService;
    private readonly IUserService? _userService;
    private readonly ICatalogAccessService? _catalogAccess;
    private readonly IConfiguration _configuration;
    private readonly TrustRent.Modules.Leasing.Storage.IDeliveryGate? _delivery;
    private readonly IActivationRefunds? _activationRefunds;
    private readonly int _platformFeePerMonth;

    public StripePaymentService(
        LeasingDbContext db,
        ILeaseAccessService leaseAccessService,
        ILeaseActivationService leaseActivationService,
        IStripeAccountService stripeAccountService,
        INotificationService notificationService,
        IConfiguration configuration,
        ILogger<StripePaymentService> logger,
        IBackgroundJobClient backgroundJobs,
        ICommunicationContentService? communicationContentService = null,
        IEmailService? emailService = null,
        IUserService? userService = null,
        ICatalogAccessService? catalogAccess = null,
        ILeaseService? leaseService = null,
        TrustRent.Modules.Leasing.Storage.IDeliveryGate? delivery = null,
        IActivationRefunds? activationRefunds = null)
    {
        _activationRefunds = activationRefunds;
        _leaseService = leaseService;
        _delivery = delivery;
        _db = db;
        _leaseAccessService = leaseAccessService;
        _leaseActivationService = leaseActivationService;
        _stripeAccountService = stripeAccountService;
        _notificationService = notificationService;
        _logger = logger;
        _backgroundJobs = backgroundJobs;
        _communicationContentService = communicationContentService;
        _emailService = emailService;
        _userService = userService;
        _catalogAccess = catalogAccess;
        _configuration = configuration;
        _platformFeePerMonth = configuration.GetValue<int>("Stripe:PlatformFeePerMonth", 3000);
        StripeConfiguration.ApiKey = configuration["Stripe:SecretKey"];
    }

    #region Customer & Payment Methods

    public async Task<string> EnsureCustomerAsync(Guid userId, string email, string name)
    {
        // Search for existing customer by metadata before creating a new one
        var searchService = new CustomerSearchOptions { Query = $"metadata['trustrent_user_id']:'{userId}'" };
        var searchResult = await new CustomerService().SearchAsync(searchService);
        if (searchResult.Data.Count > 0)
            return searchResult.Data[0].Id;

        var options = new CustomerCreateOptions
        {
            Email = email,
            Name = name,
            Metadata = new Dictionary<string, string> { ["trustrent_user_id"] = userId.ToString() }
        };

        var service = new CustomerService();
        var customer = await service.CreateAsync(options,
            new RequestOptions { IdempotencyKey = $"customer_{userId:N}" });
        return customer.Id;
    }

    public async Task<SetupIntentDto> CreateSetupIntentAsync(Guid userId)
    {
        var user = await _userService!.GetProfileAsync(userId)
            ?? throw new InvalidOperationException("Utilizador não encontrado.");
        var customerId = user.StripeCustomerId;
        if (string.IsNullOrWhiteSpace(customerId))
        {
            customerId = await EnsureCustomerAsync(userId, user.Email, user.Name);
            await _userService.BindStripeCustomerAsync(userId, customerId);
        }
        var options = new SetupIntentCreateOptions
        {
            Customer = customerId,
            Usage = "off_session",
            PaymentMethodTypes = new List<string> { "card", "revolut_pay" },
            Metadata = new Dictionary<string, string> { ["trustrent_user_id"] = userId.ToString() }
        };

        var service = new SetupIntentService();
        var intent = await service.CreateAsync(options);

        return new SetupIntentDto(intent.ClientSecret);
    }

    public async Task<TenantPaymentMethodDto> SavePaymentMethodAsync(Guid userId, string stripePaymentMethodId)
    {
        // Obter detalhes do método de pagamento do Stripe
        var pmService = new PaymentMethodService();
        var pm = await pmService.GetAsync(stripePaymentMethodId);

        var user = await _userService!.GetProfileAsync(userId);
        if (string.IsNullOrWhiteSpace(pm.CustomerId) || pm.CustomerId != user?.StripeCustomerId)
            throw new InvalidOperationException("Adiciona o método de pagamento através da tua conta.");
        var existing = await _db.TenantPaymentMethods
            .FirstOrDefaultAsync(t => t.StripePaymentMethodId == stripePaymentMethodId);
        if (existing != null)
        {
            if (existing.UserId != userId) throw new InvalidOperationException("Método indisponível.");
            return MapPaymentMethodToDto(existing);
        }

        var isFirst = !await _db.TenantPaymentMethods.AnyAsync(t => t.UserId == userId);

        // Determinar tipo e dados de exibição
        var type = pm.Type ?? "card";
        string displayName;
        string? cardBrand = null, cardLast4 = null;
        int? cardExpMonth = null, cardExpYear = null;

        switch (type)
        {
            case "card":
                cardBrand = pm.Card?.Brand ?? "unknown";
                cardLast4 = pm.Card?.Last4 ?? "0000";
                cardExpMonth = (int)(pm.Card?.ExpMonth ?? 0);
                cardExpYear = (int)(pm.Card?.ExpYear ?? 0);
                displayName = $"{cardBrand?.ToUpperInvariant()} •••• {cardLast4}";
                break;
            case "revolut_pay":
                displayName = "Revolut Pay";
                break;
            default:
                displayName = type.Replace("_", " ").ToUpperInvariant();
                break;
        }

        // If this is the user's first method, it's automatically the default.
        // If the user already has methods, unset the old default and set this one as default —
        // the user explicitly chose to save and use this method.
        if (!isFirst)
        {
            var oldDefaults = await _db.TenantPaymentMethods
                .Where(t => t.UserId == userId && t.IsDefault)
                .ToListAsync();
            foreach (var old in oldDefaults)
                old.IsDefault = false;
        }

        var method = new TenantPaymentMethod
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            StripePaymentMethodId = stripePaymentMethodId,
            Type = type,
            DisplayName = displayName,
            CardBrand = cardBrand,
            CardLast4 = cardLast4,
            CardExpMonth = cardExpMonth,
            CardExpYear = cardExpYear,
            IsDefault = true, // Always set as default — user explicitly saved this method
            CreatedAt = DateTime.UtcNow
        };

        _db.TenantPaymentMethods.Add(method);
        await _db.SaveChangesAsync();

        return MapPaymentMethodToDto(method);
    }

    public async Task<IEnumerable<TenantPaymentMethodDto>> GetSavedPaymentMethodsAsync(Guid userId)
    {
        var methods = await _db.TenantPaymentMethods
            .Where(t => t.UserId == userId)
            .OrderByDescending(t => t.IsDefault)
            .ThenByDescending(t => t.CreatedAt)
            .ToListAsync();

        return methods.Select(MapPaymentMethodToDto);
    }

    public async Task RemovePaymentMethodAsync(Guid userId, Guid paymentMethodDbId)
    {
        var method = await _db.TenantPaymentMethods
            .FirstOrDefaultAsync(t => t.Id == paymentMethodDbId && t.UserId == userId)
            ?? throw new InvalidOperationException("Método de pagamento não encontrado.");

        // Desanexar do Stripe
        var pmService = new PaymentMethodService();
        await pmService.DetachAsync(method.StripePaymentMethodId);

        _db.TenantPaymentMethods.Remove(method);

        // Se era default, promover outro
        if (method.IsDefault)
        {
            var next = await _db.TenantPaymentMethods
                .Where(t => t.UserId == userId && t.Id != paymentMethodDbId)
                .OrderByDescending(t => t.CreatedAt)
                .FirstOrDefaultAsync();
            if (next != null)
                next.IsDefault = true;
        }

        await _db.SaveChangesAsync();
    }

    public async Task SetDefaultPaymentMethodAsync(Guid userId, Guid paymentMethodDbId)
    {
        var methods = await _db.TenantPaymentMethods
            .Where(t => t.UserId == userId)
            .ToListAsync();

        foreach (var m in methods)
            m.IsDefault = m.Id == paymentMethodDbId;

        await _db.SaveChangesAsync();
    }

    #endregion

    #region Payments

    public async Task<PaymentBreakdownDto> GetInitialPaymentBreakdownAsync(Guid leaseId, Guid userId)
    {
        var lease = await _leaseAccessService.GetLeaseAccessContextAsync(leaseId)
            ?? throw new InvalidOperationException("Lease não encontrado.");

        // Role determination (same convention as the lease payment list): tenant,
        // co-tenant or landlord. Anyone else is not a lease party.
        var fullLease = await _db.Leases.AsNoTracking().FirstOrDefaultAsync(l => l.Id == leaseId);
        var isCoTenant = fullLease?.CoTenantId == userId;
        if (lease.TenantId != userId && !isCoTenant && lease.LandlordId != userId)
            throw new UnauthorizedAccessException("Sem permissão para ver este lease.");

        var breakdown = CalculateBreakdown(lease.MonthlyRent, lease.AdvanceRentMonths, lease.Deposit ?? 0);

        if (lease.TenantId == userId && lease.LeaseStatus == "AwaitingPayment")
        {
            var attempts = await _db.Payments.AsNoTracking().Where(p => p.LeaseId == leaseId &&
                p.Type == PaymentType.InitialPayment && (p.Status != PaymentStatus.Failed || p.RequiresReconciliation))
                .Take(2).ToListAsync();
            if (attempts.Count > 0)
            {
                var current = attempts[0];
                var review = attempts.Count > 1 || current.TenantId != userId || current.RequiresReconciliation ||
                    current.Status is PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded ||
                    current.DisputedAmount > 0 || current.DisputeDebits > 0 || current.Amount != breakdown.Total ||
                    current.Currency != "eur";
                breakdown = breakdown with { ExistingInitialPaymentId = current.TenantId == userId ? current.Id : null, NeedsReview = review };
            }
        }

        // Tenants must not see the platform fee or the landlord net.
        if (lease.TenantId == userId || isCoTenant)
            return breakdown with { PlatformFee = null, LandlordReceives = null };

        return breakdown;
    }

    public async Task<PaymentClientSecretDto> CreateInitialPaymentAsync(Guid leaseId, Guid tenantId, string? paymentMethodId)
    {
        using var activity = Telemetry.Source.StartActivity("StripePayment");
        activity?.SetTag("payment.type", "initial");
        activity?.SetTag("lease.id", leaseId.ToString());
        var lease = await _leaseAccessService.GetLeaseAccessContextAsync(leaseId)
            ?? throw new InvalidOperationException("Lease não encontrado.");

        if (lease.TenantId != tenantId)
            throw new UnauthorizedAccessException("Apenas o inquilino pode efetuar este pagamento.");

        if (lease.LeaseStatus != "AwaitingPayment")
            throw new InvalidOperationException($"O lease não está em estado de pagamento pendente. Estado atual: {lease.LeaseStatus}");

        var paymentState = await GetInitialPaymentBreakdownAsync(leaseId, tenantId);
        if (paymentState.NeedsReview)
            throw new InvalidOperationException("O pagamento inicial precisa de conferência. Contacta o apoio.");

        string? savedCustomer = null;
        if (!string.IsNullOrWhiteSpace(paymentMethodId))
        {
            if (!await _db.TenantPaymentMethods.AnyAsync(m => m.UserId == tenantId &&
                    m.StripePaymentMethodId == paymentMethodId))
                throw new InvalidOperationException("Seleciona um método de pagamento da tua conta.");
            savedCustomer = (await _userService!.GetProfileAsync(tenantId))?.StripeCustomerId;
            if (string.IsNullOrWhiteSpace(savedCustomer))
                throw new InvalidOperationException("Volta a adicionar o método de pagamento à tua conta.");
        }

        // Verificar se já existe pagamento pendente ou concluído
        var existingPayment = await _db.Payments
            .Where(p => p.LeaseId == leaseId && p.Type == PaymentType.InitialPayment)
            .OrderByDescending(p => p.Status != PaymentStatus.Failed)
            .ThenByDescending(p => p.CreatedAt).FirstOrDefaultAsync();

        var piService = new PaymentIntentService();

        if (existingPayment != null)
        {
            if (existingPayment.Status is PaymentStatus.Succeeded or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
                throw new InvalidOperationException("Pagamento inicial já foi efetuado.");

            var existingPi = await StripeGetPaymentIntentAsync(existingPayment.StripePaymentIntentId);
            if (existingPi.Status != "canceled")
            {
                ValidateIntent(existingPayment, existingPi);
                existingPi = await ConfirmPaymentIntentIfNeededAsync(piService, existingPayment, existingPi, paymentMethodId, savedCustomer);
                if (existingPi.Status == "succeeded")
                {
                    ValidateIntent(existingPayment, existingPi);
                    existingPayment.AmountReceived = existingPi.AmountReceived / 100m;
                    await HandlePaymentSucceededAsync(existingPi.Id);
                }
                return new PaymentClientSecretDto(existingPi.ClientSecret, existingPayment.Id,
                    existingPayment.Amount, existingPayment.Currency, existingPi.Status);
            }
            await HandlePaymentCanceledAsync(existingPi.Id);
        }

        var fullLease = await _db.Leases.AsNoTracking().SingleOrDefaultAsync(l => l.Id == leaseId);
        if (fullLease == null || fullLease.StartDate == default)
            throw new InvalidOperationException("Falta a data de início do arrendamento.");
        if (fullLease.RequiresServiceActivation && !ServicePricing.Activated(fullLease))
            throw new InvalidOperationException("Falta a ativação da gestão pelo senhorio.");
        var breakdown = CalculateBreakdown(lease.MonthlyRent, lease.AdvanceRentMonths, lease.Deposit ?? 0);

        // Encontrar conta Stripe do proprietário para este imóvel
        var stripeAccount = await _stripeAccountService.GetAccountForPropertyAsync(lease.PropertyId);
        if (stripeAccount == null || stripeAccount.UserId != lease.LandlordId || !stripeAccount.ChargesEnabled || !stripeAccount.PayoutsEnabled)
        {
            stripeAccount = await _stripeAccountService.GetDefaultAccountAsync(lease.LandlordId);
        }

        if (stripeAccount == null || stripeAccount.UserId != lease.LandlordId || !stripeAccount.ChargesEnabled || !stripeAccount.PayoutsEnabled)
            throw new InvalidOperationException("O proprietário não tem uma conta de recebimento configurada. Contacte o proprietário.");

        var amountInCents = (long)(breakdown.Total * 100);
        var feeInCents = (long)(breakdown.PlatformFee!.Value * 100);

        var metadata = new Dictionary<string, string>
        {
            ["trustrent_lease_id"] = leaseId.ToString(),
            ["trustrent_tenant_id"] = tenantId.ToString(),
            ["trustrent_landlord_id"] = lease.LandlordId.ToString(),
            ["rent_amount"] = breakdown.MonthlyRent.ToString("F2"),
            ["advance_rent_amount"] = breakdown.AdvanceRent.ToString("F2"),
            ["deposit_amount"] = breakdown.Deposit.ToString("F2"),
            ["platform_fee"] = breakdown.PlatformFee!.Value.ToString("F2"),
            ["billing_period"] = fullLease.StartDate.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            ["type"] = "initial_payment"
        };

        var piOptions = new PaymentIntentCreateOptions
        {
            Amount = amountInCents,
            Currency = "eur",
            ApplicationFeeAmount = feeInCents,
            TransferData = new PaymentIntentTransferDataOptions
            {
                Destination = stripeAccount.StripeAccountId
            },
            Metadata = metadata,
            // Let Stripe resolve the enabled payment method types from the account's payment
            // method configuration instead of hardcoding them. The previous explicit list
            // ("card", "mbway", "multibanco", "revolut_pay") is serialized by Stripe.net as
            // indexed params (payment_method_types[0]=card&payment_method_types[1]=mbway&...),
            // and Stripe rejects "mbway" in that form ("The payment method type \"mbway\" is
            // invalid...") even when it is activated on the account — the same list succeeds
            // with bracket-less repeated params, which the SDK does not emit for this option.
            AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
            {
                Enabled = true
            }
        };

        // Persist the provider ID before confirmation, including a declined saved card.
        piOptions.Customer = savedCustomer;

        // Route the create through the testable seam (StripeCreatePaymentIntentAsync), exactly
        // like the monthly-rent path, so unit tests can inspect the create options.
        var initialKey = $"initial_{leaseId}_{await _db.Payments.CountAsync(p =>
            p.LeaseId == leaseId && p.Type == PaymentType.InitialPayment && p.Status == PaymentStatus.Failed)}";
        var paymentIntent = await StripeCreatePaymentIntentAsync(piOptions, new RequestOptions { IdempotencyKey = initialKey });

        var payment = new Models.Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = leaseId,
            TenantId = tenantId,
            LandlordId = lease.LandlordId,
            StripePaymentIntentId = paymentIntent.Id,
            IdempotencyKey = initialKey,
            StripeDestination = stripeAccount.StripeAccountId,
            Type = PaymentType.InitialPayment,
            Amount = breakdown.Total,
            PlatformFee = breakdown.PlatformFee!.Value,
            LandlordAmount = breakdown.LandlordReceives!.Value,
            RentAmount = breakdown.MonthlyRent,
            DepositAmount = breakdown.Deposit,
            AdvanceRentAmount = breakdown.AdvanceRent,
            Currency = "eur",
            Status = PaymentStatus.Pending,
            Metadata = JsonSerializer.Serialize(metadata),
            CreatedAt = DateTime.UtcNow
        };

        RentSchedule.SetAllocation(payment, fullLease, fullLease.StartDate);
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync();
        paymentIntent = await ConfirmPaymentIntentIfNeededAsync(piService, payment, paymentIntent, paymentMethodId, savedCustomer);
        if (paymentIntent.Status == "succeeded")
        {
            ValidateIntent(payment, paymentIntent);
            payment.AmountReceived = paymentIntent.AmountReceived / 100m;
            await HandlePaymentSucceededAsync(paymentIntent.Id);
        }

        _logger.LogInformation(
            "PaymentIntent {PaymentIntentId} criado para lease {LeaseId}: {Amount}€",
            paymentIntent.Id, leaseId, breakdown.Total);

        return new PaymentClientSecretDto(
            paymentIntent.ClientSecret,
            payment.Id,
            payment.Amount,
            payment.Currency,
            paymentIntent.Status
        );
    }

    public async Task<PaymentDto?> CreateMonthlyRentPaymentAsync(Guid leaseId, Guid tenantId, DateTime billingPeriod, int attempt = 0, decimal? customAmount = null) =>
        await CollectRentAsync(leaseId, tenantId, billingPeriod, attempt, customAmount, false);

    public Task<PaymentDto?> PayHeldRentAsync(Guid leaseId, Guid userId, DateTime dueDate, decimal confirmedAmount, int previousAttempts = 0) =>
        CollectRentAsync(leaseId, userId, dueDate, previousAttempts, confirmedAmount, true);

    private async Task<PaymentDto?> CollectRentAsync(Guid leaseId, Guid tenantId, DateTime billingPeriod,
        int attempt, decimal? customAmount, bool voluntary)
    {
        // Validate customAmount — must be positive if provided (for split payments)
        if (customAmount.HasValue && customAmount.Value <= 0)
            throw new ArgumentOutOfRangeException(nameof(customAmount), "Custom amount must be positive.");

        using var activity = Telemetry.Source.StartActivity("StripePayment");
        activity?.SetTag("payment.type", "monthly_rent");
        activity?.SetTag("lease.id", leaseId.ToString());
        activity?.SetTag("billing.period", billingPeriod.ToString("yyyy-MM"));
        activity?.SetTag("payment.attempt", attempt.ToString());
        if (customAmount.HasValue)
            activity?.SetTag("payment.custom_amount", customAmount.Value.ToString("F2"));

        var lease = await _db.Leases
            .FirstOrDefaultAsync(l => l.Id == leaseId);

        if (lease == null)
            throw new InvalidOperationException("Lease não encontrado.");

        if (lease.TenantId != tenantId && lease.CoTenantId != tenantId)
            throw new UnauthorizedAccessException("Apenas inquilinos podem pagar renda.");

        if (lease.Status == LeaseStatus.ManagementEnded || lease.ManagementEndedAt != null) return null;
        if (lease.Status != LeaseStatus.Active)
            throw new InvalidOperationException("Lease não está ativo.");

        // Billing-period-wide check: if ANY payment for this lease + tenant + billing period
        // already succeeded, skip — regardless of idempotency key or attempt number.
        // This prevents duplicate charges across retries.
        var periodStart = new DateTime(billingPeriod.Year, billingPeriod.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var dueDate = RentSchedule.DueDate(lease, periodStart);
        if (!RentSchedule.IsBillable(lease, periodStart) || dueDate > LeaseDecisionPolicy.Today)
            return null;
        if (voluntary)
        {
            await _db.Entry(lease).Collection(l => l.Disputes).LoadAsync();
            var offers = await RentDisputePolicy.OffersAsync(_db, lease, tenantId, LeaseDecisionPolicy.Today);
            if (!offers.Any(o => o.DueDate == billingPeriod && o.Amount == customAmount && o.PreviousAttempts == attempt))
                throw new InvalidOperationException("Confirma novamente o período e o valor da renda.");
        }
        else if (await RentDisputePolicy.HeldAsync(_db, leaseId, dueDate)) return null;

        var split = lease.CoTenantId.HasValue && lease.TenantSharePercentage.HasValue;
        var history = await _db.Payments.AsNoTracking()
            .Where(p => p.LeaseId == leaseId && p.Type == PaymentType.MonthlyRent &&
                (p.TenantId == tenantId || (!split && p.Status != PaymentStatus.Failed)))
            .ToListAsync();
        if (history.Any(p => RentSchedule.UnassignedReceipt(p) && p.CreatedAt.Date >= periodStart))
            return null;
        var period = history.Where(p => RentSchedule.BillingPeriod(p) == periodStart).ToArray();
        if (period.Any(p => p.TenantId != tenantId)) return null;
        // Refunds are intentional reversals. Never silently collect the same share again.
        if (period.Any(p => p.Status is PaymentStatus.Succeeded or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded))
            return null;

        // Historical retries use the rent that was in force on that period's due date.
        var periodRent = await _db.RentIncreaseRequests.AsNoTracking()
            .Where(r => r.LeaseId == leaseId && r.Applied && r.EffectiveDate.Date > dueDate)
            .OrderBy(r => r.EffectiveDate).Select(r => (decimal?)r.CurrentRent).FirstOrDefaultAsync() ?? lease.MonthlyRent;

        periodRent = RentSchedule.PeriodRent(lease, periodStart, periodRent);
        var share = RentSchedule.GetExpectedPayers(lease, periodRent).SingleOrDefault(p => p.TenantId == tenantId);
        if (share.Amount <= 0) return null;
        if (customAmount.HasValue && customAmount != share.Amount)
            throw new InvalidOperationException("O valor não corresponde à quota da renda deste período.");

        // Generate deterministic idempotency key for this lease + tenant + billing period + attempt.
        // Attempt 0 uses the base key; retries append _r{attempt} so each retry gets a fresh
        // PaymentIntent on Stripe (the previous one failed/canceled).
        var idempotencyKey = attempt == 0
            ? $"rent_{leaseId}_{tenantId}_{billingPeriod:yyyy-MM}"
            : $"rent_{leaseId}_{tenantId}_{billingPeriod:yyyy-MM}_r{attempt}";

        if (voluntary)
        {
            if (customAmount != periodRent) throw new InvalidOperationException("O valor da renda mudou.");
            idempotencyKey += "_voluntary";
        }

        var outstanding = period.FirstOrDefault(p => p.Status is PaymentStatus.Pending or PaymentStatus.Processing);
        if (outstanding != null && outstanding.IdempotencyKey != idempotencyKey)
            return MapPaymentToDto(outstanding, includeFee: false);

        // 1. Check local DB for existing payment with this idempotency key
        var existingPayment = await _db.Payments
            .FirstOrDefaultAsync(p => p.IdempotencyKey == idempotencyKey);

        if (existingPayment != null)
        {
            // Already succeeded — skip
            if (existingPayment.Status == PaymentStatus.Succeeded)
            {
                _logger.LogInformation("Monthly rent already succeeded for lease {LeaseId} period {Period} (idempotency key {Key})",
                    leaseId, billingPeriod.ToString("yyyy-MM"), idempotencyKey);
                return MapPaymentToDto(existingPayment, includeFee: false);
            }

            // Pending or Processing — check Stripe for the actual status.
            // Skip the Stripe API call if the PI ID is still a pending_ placeholder
            // (Stripe call hasn't completed yet — can't reconcile, return as-is).
            if (!string.IsNullOrEmpty(existingPayment.StripePaymentIntentId) && !existingPayment.StripePaymentIntentId.StartsWith("pending_"))
            {
                try
                {
                    await ReconcileIntentAsync(existingPayment.StripePaymentIntentId);
                    return MapPaymentToDto(existingPayment, includeFee: false);
                }
                catch (StripeException ex)
                {
                    _logger.LogWarning(ex, "Failed to reconcile payment {PaymentId} from Stripe — returning as-is", existingPayment.Id);
                    return MapPaymentToDto(existingPayment, includeFee: false);
                }
            }
            else
            {
                // A placeholder blocks another attempt until provider reconciliation.
                // Return as-is; the next run will try again.
                _logger.LogInformation("Payment {PaymentId} still has pending_ placeholder — returning as-is", existingPayment.Id);
                return MapPaymentToDto(existingPayment, includeFee: false);
            }
        }

        // 2. Pre-check Stripe for existing PaymentIntents with matching metadata.
        // This catches payments that were created on Stripe but never saved locally (connection drop).
        try
        {
            var searchOptions = new PaymentIntentSearchOptions
            {
                Query = $"metadata['trustrent_lease_id']:'{leaseId}' AND metadata['billing_period']:'{billingPeriod:yyyy-MM}' AND metadata['trustrent_tenant_id']:'{tenantId}'"
            };
            var searchResult = await StripeSearchPaymentIntentsAsync(searchOptions);

            var stripePi = searchResult.Data
                .Where(pi => pi.Status is not ("canceled" or "requires_payment_method"))
                .OrderByDescending(pi => pi.Status == "succeeded").FirstOrDefault();
            if (stripePi != null)
            {
                // A voluntary payment must not silently adopt a different Stripe instruction.
                if (voluntary) throw new InvalidOperationException("Confirma o pagamento existente antes de voltar a pagar.");
                _logger.LogWarning("Found orphaned Stripe PaymentIntent {PiId} for lease {LeaseId} period {Period} — reconciling",
                    stripePi.Id, leaseId, billingPeriod.ToString("yyyy-MM"));

                var offsetText = stripePi.Metadata?.GetValueOrDefault("repair_offset_cents") ?? "0";
                if (!long.TryParse(offsetText, NumberStyles.None, CultureInfo.InvariantCulture, out var offsetCents) ||
                    stripePi.Currency != "eur" || stripePi.Amount <= 0 ||
                    (decimal)stripePi.Amount + offsetCents != share.Amount * 100 ||
                    (stripePi.Status == "succeeded" && stripePi.AmountReceived != stripePi.Amount) ||
                    stripePi.Metadata?.GetValueOrDefault("trustrent_lease_id") != leaseId.ToString() ||
                    stripePi.Metadata?.GetValueOrDefault("trustrent_tenant_id") != tenantId.ToString() ||
                    stripePi.Metadata?.GetValueOrDefault("billing_period") != periodStart.ToString("yyyy-MM", CultureInfo.InvariantCulture) ||
                    stripePi.Metadata?.GetValueOrDefault("type") != "monthly_rent")
                    throw new InvalidOperationException("O pagamento encontrado não corresponde à quota em cobrança.");
                var known = await _db.Payments.SingleOrDefaultAsync(p => p.StripePaymentIntentId == stripePi.Id);
                if (known != null)
                {
                    if (known.RepairOffset != offsetCents / 100m)
                        throw new InvalidOperationException("Confirma a dedução de reparação da cobrança original.");
                    ValidateIntent(known, stripePi);
                    if (stripePi.Status == "succeeded")
                    {
                        known.AmountReceived = stripePi.AmountReceived / 100m;
                        await _db.SaveChangesAsync();
                        await HandlePaymentSucceededAsync(stripePi.Id);
                    }
                    return MapPaymentToDto(known, includeFee: false);
                }

                // Keep the original reservation identifier for future verified replays.
                var originalId = Guid.NewGuid();
                if (stripePi.Metadata.TryGetValue("wekaza_payment_id", out var reservationId) &&
                    (!Guid.TryParse(reservationId, out originalId) || originalId == Guid.Empty ||
                     await _db.Payments.AnyAsync(p => p.Id == originalId)))
                    throw new InvalidOperationException("Verifica a reserva original antes de reconciliar a cobrança.");
                var recoveredOffset = offsetCents / 100m;
                if (recoveredOffset > 0)
                {
                    if (stripePi.ApplicationFeeAmount > stripePi.Amount ||
                        await RepairCredit.ForCollectionAsync(_db, leaseId, tenantId, recoveredOffset) != recoveredOffset)
                        throw new InvalidOperationException("O crédito de reparação exige reconciliação.");
                    lease.BillingVersion = Guid.NewGuid();
                }
                var reconciledPayment = new Payment
                {
                    Id = originalId,
                    LeaseId = leaseId,
                    TenantId = tenantId,
                    LandlordId = lease.LandlordId,
                    StripePaymentIntentId = stripePi.Id,
                    IdempotencyKey = idempotencyKey,
                    Type = PaymentType.MonthlyRent,
                    Amount = (decimal)stripePi.Amount / 100m,
                    ActivationDiscount = int.TryParse(stripePi.Metadata?.GetValueOrDefault("activation_discount_cents"), out var cents)
                        ? Math.Clamp(cents / 100m, 0m, ServicePricing.StandardFee) : 0m,
                    PlatformFee = stripePi.ApplicationFeeAmount.HasValue ? (decimal)stripePi.ApplicationFeeAmount.Value / 100m : 0m,
                    LandlordAmount = (decimal)stripePi.Amount / 100m - (stripePi.ApplicationFeeAmount.HasValue ? (decimal)stripePi.ApplicationFeeAmount.Value / 100m : 0m),
                    RentAmount = stripePi.Amount / 100m,
                    RepairOffset = recoveredOffset,
                    Currency = "eur",
                    Status = stripePi.Status switch
                    {
                        "succeeded" => PaymentStatus.Succeeded,
                        "processing" => PaymentStatus.Processing,
                        "requires_action" => PaymentStatus.Pending,
                        "requires_payment_method" => PaymentStatus.Failed,
                        "canceled" => PaymentStatus.Failed,
                        _ => PaymentStatus.Pending
                    },
                    PaidAt = stripePi.Status == "succeeded" ? DateTime.UtcNow : null,
                    CreatedAt = DateTime.UtcNow,
                    RetryAttempt = voluntary ? 0 : attempt,
                    Metadata = JsonSerializer.Serialize(stripePi.Metadata)
                };

                RentSchedule.SetAllocation(reconciledPayment, lease, periodStart);
                if (stripePi.Status == "succeeded") reconciledPayment.AmountReceived = stripePi.AmountReceived / 100m;
                _db.Payments.Add(reconciledPayment);
                await _db.SaveChangesAsync();

                if (reconciledPayment.Status == PaymentStatus.Succeeded)
                    await NotifyPaymentSucceededAsync(reconciledPayment);

                return MapPaymentToDto(reconciledPayment, includeFee: false);
            }
        }
        catch (StripeException ex)
        {
            throw new InvalidOperationException("Não foi possível confirmar os pagamentos anteriores. Tenta novamente.", ex);
        }

        // 3. No existing payment found — create a new one
        var paymentMethod = await _db.TenantPaymentMethods
            .FirstOrDefaultAsync(pm => pm.UserId == tenantId && pm.IsDefault);

        if (paymentMethod == null)
            throw new InvalidOperationException("Nenhum método de pagamento configurado.");

        var stripeAccount = await _stripeAccountService.GetAccountForPropertyAsync(lease.PropertyId);
        if (stripeAccount == null || stripeAccount.UserId != lease.LandlordId || !stripeAccount.ChargesEnabled || !stripeAccount.PayoutsEnabled)
        {
            stripeAccount = await _stripeAccountService.GetDefaultAccountAsync(lease.LandlordId);
        }

        if (stripeAccount == null || stripeAccount.UserId != lease.LandlordId || !stripeAccount.ChargesEnabled || !stripeAccount.PayoutsEnabled)
            throw new InvalidOperationException("O proprietário não tem uma conta de recebimento configurada. Contacte o proprietário.");

        var rent = share.Amount;
        var amountInCents = checked((long)(rent * 100));
        var feeShare = RentSchedule.GetExpectedPayers(lease, _platformFeePerMonth / 100m)
            .Single(p => p.TenantId == tenantId).Amount;
        if (lease.FinalRentStart == DateOnly.FromDateTime(dueDate)) feeShare = Math.Min(feeShare, rent);
        var discount = Math.Min(feeShare, await ServicePricing.ReserveMonthlyAsync(_db, lease, tenantId, periodStart));
        var feeInCents = checked((int)((feeShare - discount) * 100));
        if (feeInCents > amountInCents)
            throw new InvalidOperationException("A taxa não pode exceder a quota da renda.");

        // Keep the approved amount on manually confirmed held rents. Carry any excess
        // to the next automatic share and preserve the provider minimum and the service fee.
        var offset = voluntary ? 0m : await RepairCredit.ForCollectionAsync(_db, leaseId, tenantId,
            rent - Math.Max(0.50m, feeInCents / 100m));
        rent -= offset;
        amountInCents = checked((long)(rent * 100));

        var user = await _userService!.GetProfileAsync(tenantId);
        if (user == null || string.IsNullOrWhiteSpace(user.StripeCustomerId))
            throw new InvalidOperationException("Inquilino não tem conta Stripe configurada.");

        // Recheck after remote lookups, immediately before reserving this period.
        if (voluntary)
        {
            if (!await _db.LeaseDisputes.AsNoTracking().AnyAsync(d => d.LeaseId == leaseId &&
                d.HoldFrom <= dueDate && d.ResolvedAt == null)) return null;
        }
        else if (await RentDisputePolicy.HeldAsync(_db, leaseId, dueDate)) return null;

        // Save Payment record with Processing status BEFORE the Stripe call.
        // This ensures the idempotency key is in the DB even if the connection drops.
        // Use a unique placeholder for StripePaymentIntentId (pending_{guid}) because the column
        // has a unique index — string.Empty would collide if two payments are processed concurrently.
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = leaseId,
            TenantId = tenantId,
            LandlordId = lease.LandlordId,
            StripePaymentIntentId = $"pending_{Guid.NewGuid()}", // updated with real PI ID after Stripe call
            IdempotencyKey = idempotencyKey,
            StripeDestination = stripeAccount.StripeAccountId,
            Type = PaymentType.MonthlyRent,
            Amount = rent,
            ActivationDiscount = discount,
            PlatformFee = feeInCents / 100m,
            LandlordAmount = rent - (feeInCents / 100m),
            RentAmount = rent,
            RepairOffset = offset,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            RetryAttempt = voluntary ? 0 : attempt,
            CreatedAt = DateTime.UtcNow
        };

        RentSchedule.SetAllocation(payment, lease, periodStart);
        lease.BillingVersion = Guid.NewGuid();
        _db.Payments.Add(payment);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            // A concurrent call may have already created this payment — check and return it
            var raceWinner = await _db.Payments.FirstOrDefaultAsync(p => p.IdempotencyKey == idempotencyKey);
            if (raceWinner != null)
            {
                _logger.LogInformation("Concurrent monthly rent payment for lease {LeaseId} period {Period} — returning existing payment {PaymentId}",
                    leaseId, billingPeriod.ToString("yyyy-MM"), raceWinner.Id);
                return MapPaymentToDto(raceWinner, includeFee: false);
            }
            throw; // different DbUpdateException — rethrow
        }

        // Create the PaymentIntent on Stripe with the idempotency key
        PaymentIntent pi;
        payment.InitiatedAt = DateTime.UtcNow;
        try
        {
            pi = await StripeCreatePaymentIntentAsync(new PaymentIntentCreateOptions
            {
                Amount = amountInCents,
                Currency = "eur",
                Customer = user.StripeCustomerId,
                PaymentMethod = paymentMethod.StripePaymentMethodId,
                OffSession = true,
                Confirm = true,
                ApplicationFeeAmount = feeInCents > 0 ? feeInCents : null,
                TransferData = new PaymentIntentTransferDataOptions { Destination = stripeAccount.StripeAccountId },
                Metadata = new Dictionary<string, string>
                {
                    ["trustrent_lease_id"] = leaseId.ToString(),
                    ["trustrent_tenant_id"] = tenantId.ToString(),
                    ["type"] = "monthly_rent",
                    ["wekaza_payment_id"] = payment.Id.ToString(),
                    ["repair_offset_cents"] = ((long)(offset * 100)).ToString(CultureInfo.InvariantCulture),
                    ["activation_discount_cents"] = ((int)(discount * 100)).ToString(CultureInfo.InvariantCulture),
                    ["billing_period"] = billingPeriod.ToString("yyyy-MM")
                }
            }, new RequestOptions { IdempotencyKey = idempotencyKey });
        }
        catch (StripeException ex)
        {
            // Preserve a provider-created intent even when confirmation returned a card error.
            var declined = ex.StripeError?.PaymentIntent;
            if (declined != null && !string.IsNullOrWhiteSpace(declined.Id))
            {
                payment.StripePaymentIntentId = declined.Id;
                await _db.SaveChangesAsync();
                if (declined.Status == "requires_action")
                    await HandlePaymentRequiresActionAsync(declined.Id);
                else if (declined.Status is "requires_payment_method" or "canceled")
                    await HandlePaymentFailedAsync(declined.Id, ex.StripeError?.Message);
                else if (declined.Status == "succeeded")
                    await ReconcileIntentAsync(declined.Id);
                return MapPaymentToDto(payment, includeFee: false);
            }
            // A transport failure may hide a successful charge. Keep its reservation.
            payment.Status = ex.StripeError == null || (int)ex.HttpStatusCode >= 500
                ? PaymentStatus.Processing : PaymentStatus.Failed;
            payment.FailureReason = ex.StripeError?.Message ?? ex.Message;
            payment.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            _logger.LogError(ex, "Stripe PaymentIntent creation failed for lease {LeaseId} period {Period}",
                leaseId, billingPeriod.ToString("yyyy-MM"));
            throw;
        }

        ValidateAllocation(payment, pi);
        if (pi.Currency != payment.Currency || pi.Amount != payment.Amount * 100 ||
            (pi.Status == "succeeded" && pi.AmountReceived != pi.Amount))
            throw new InvalidOperationException("O pagamento não corresponde ao valor da renda.");

        // Update the Payment record with the Stripe result
        payment.StripePaymentIntentId = pi.Id;
        payment.Status = pi.Status switch
        {
            "succeeded" => PaymentStatus.Succeeded,
            "processing" => PaymentStatus.Processing,
            "requires_action" => PaymentStatus.Pending, // needs 3DS
            "requires_payment_method" => PaymentStatus.Failed, // payment method detached/invalid
            "canceled" => PaymentStatus.Failed,
            _ => PaymentStatus.Pending
        };
        if (payment.Status == PaymentStatus.Failed)
            payment.FailureReason = $"Stripe status: {pi.Status}";
        if (pi.Status == "succeeded") payment.AmountReceived = pi.AmountReceived / 100m;
        payment.PaidAt = pi.Status == "succeeded" ? DateTime.UtcNow : null;
        payment.UpdatedAt = DateTime.UtcNow;
        payment.Metadata = JsonSerializer.Serialize(pi.Metadata);
        await _db.SaveChangesAsync();

        _logger.LogInformation(
            "Monthly rent payment {PaymentIntentId} created for lease {LeaseId}: {Amount}€ (billing period {Period}, status {Status})",
            pi.Id, leaseId, rent, billingPeriod.ToString("yyyy-MM"), payment.Status);

        // If succeeded immediately, send notifications
        if (payment.Status == PaymentStatus.Succeeded)
        {
            await NotifyPaymentSucceededAsync(payment);
        }

        return MapPaymentToDto(payment, includeFee: false);
    }

    public async Task<PaymentDto?> GetPaymentByIdAsync(Guid paymentId, Guid userId)
    {
        var payment = await _db.Payments.FindAsync(paymentId);
        if (payment == null) return null;

        if (payment.TenantId != userId && payment.LandlordId != userId)
            throw new UnauthorizedAccessException("Sem permissão para ver este pagamento.");

        // Tenants must not see the platform fee / landlord net; landlords keep them.
        return MapPaymentToDto(payment, includeFee: payment.LandlordId == userId) with
        {
            IsPayer = payment.TenantId == userId,
            CollectionHeld = payment.Type == PaymentType.MonthlyRent && await RentDisputePolicy.HeldPaymentAsync(_db, payment),
            Voluntary = payment.IdempotencyKey?.EndsWith("_voluntary") == true
        };
    }

    public async Task<string?> GetPaymentClientSecretAsync(Guid paymentId, Guid userId)
    {
        var payment = await _db.Payments.FindAsync(paymentId);
        if (payment == null) return null;

        // Only the payer can authorize this instruction.
        if (payment.TenantId != userId)
            throw new UnauthorizedAccessException("Sem permissão para ver este pagamento.");

        if (await _db.Leases.AnyAsync(l => l.Id == payment.LeaseId && l.Status == LeaseStatus.ManagementEnded)) return null;
        if (payment.Type == PaymentType.MonthlyRent && (payment.TenantId != userId ||
            (payment.IdempotencyKey?.EndsWith("_voluntary") != true &&
             await RentDisputePolicy.HeldPaymentAsync(_db, payment)))) return null;

        // Only return the client secret for payments that need 3DS authentication
        if (payment.Status != PaymentStatus.Pending)
            return null;

        if (string.IsNullOrEmpty(payment.StripePaymentIntentId) || payment.StripePaymentIntentId.StartsWith("pending_"))
            return null;

        try
        {
            var pi = await StripeGetPaymentIntentAsync(payment.StripePaymentIntentId);
            if (pi.Status == "requires_action" || pi.Status == "requires_confirmation")
            {
                return pi.ClientSecret;
            }
        }
        catch (StripeException ex)
        {
            _logger.LogWarning(ex, "Failed to get client secret for payment {PaymentId}", paymentId);
        }

        return null;
    }

    public async Task<IEnumerable<PaymentDto>> GetPaymentsByLeaseAsync(Guid leaseId, Guid userId)
    {
        var lease = await _leaseAccessService.GetLeaseAccessContextAsync(leaseId)
            ?? throw new InvalidOperationException("Lease não encontrado.");

        // Check if user is the tenant, co-tenant, or landlord
        var fullLease = await _db.Leases.AsNoTracking().Include(l => l.Disputes).FirstOrDefaultAsync(l => l.Id == leaseId);
        var isCoTenant = fullLease?.CoTenantId == userId;

        if (lease.TenantId != userId && !isCoTenant && lease.LandlordId != userId)
            throw new UnauthorizedAccessException("Sem permissão para ver pagamentos deste lease.");

        // Apply the same payer boundary as the individual payment endpoint.
        var includeFee = lease.LandlordId == userId;
        var payments = await _db.Payments
            .Where(p => p.LeaseId == leaseId && (includeFee || p.TenantId == userId))
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync();

        return payments.Select(p => MapPaymentToDto(p, includeFee) with
        {
            IsPayer = p.TenantId == userId,
            CollectionHeld = fullLease != null && p.Type == PaymentType.MonthlyRent &&
                (RentSchedule.BillingPeriod(p) is not DateTime dueMonth || RentDisputePolicy.Held(fullLease, RentSchedule.DueDate(fullLease, dueMonth))),
            Voluntary = p.IdempotencyKey?.EndsWith("_voluntary") == true
        });
    }

    public async Task<PaymentDto?> RetryMonthlyRentPaymentAsync(Guid leaseId, Guid userId, Guid? paymentId = null)
    {
        var lease = await _db.Leases.FirstOrDefaultAsync(l => l.Id == leaseId)
            ?? throw new InvalidOperationException("Lease não encontrado.");

        if (lease.TenantId != userId && lease.CoTenantId != userId)
            throw new UnauthorizedAccessException("Apenas o inquilino pode pagar renda.");

        if (lease.Status == LeaseStatus.ManagementEnded || lease.ManagementEndedAt != null) return null;

        // Preserve the selected month even if a newer period has already been paid.
        var attempts = await _db.Payments.Where(p => p.LeaseId == leaseId && p.TenantId == userId &&
                p.Type == PaymentType.MonthlyRent)
            .OrderByDescending(p => p.CreatedAt).ToListAsync();
        var selected = paymentId.HasValue ? attempts.FirstOrDefault(p => p.Id == paymentId) : attempts.FirstOrDefault();
        if (selected == null) return null;
        var billingPeriod = RentSchedule.BillingPeriod(selected)
            ?? throw new InvalidOperationException("Período da renda por confirmar. Contacta o apoio antes de repetir o pagamento.");
        var recentPayment = attempts.First(p => RentSchedule.BillingPeriod(p) == billingPeriod);


        if (await RentDisputePolicy.HeldPaymentAsync(_db, recentPayment))
            throw new InvalidOperationException("Cobrança suspensa. Consulta a contestação no arrendamento.");

        // Already succeeded — return it
        if (recentPayment.Status is PaymentStatus.Succeeded or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            return MapPaymentToDto(recentPayment, includeFee: false);

        // Pending or Processing — check Stripe for actual status
        if (recentPayment.Status == PaymentStatus.Pending || recentPayment.Status == PaymentStatus.Processing)
        {
            // If the PI ID is still a pending_ placeholder, the Stripe call hasn't completed yet.
            // Return the payment as-is — don't create a duplicate.
            if (string.IsNullOrEmpty(recentPayment.StripePaymentIntentId) || recentPayment.StripePaymentIntentId.StartsWith("pending_"))
            {
                _logger.LogInformation("Payment {PaymentId} is still in-flight (pending_ placeholder) — returning as-is", recentPayment.Id);
                return MapPaymentToDto(recentPayment, includeFee: false);
            }

            try
            {
                await ReconcileIntentAsync(recentPayment.StripePaymentIntentId);
                return MapPaymentToDto(recentPayment, includeFee: false);
            }
            catch (StripeException ex)
            {
                _logger.LogWarning(ex, "Failed to check Stripe status for payment {PaymentId}", recentPayment.Id);
                return MapPaymentToDto(recentPayment, includeFee: false);
            }
        }

        // Failed — create a new payment attempt with incremented attempt number
        // The billing-period-wide success check in CreateMonthlyRentPaymentAsync prevents
        // duplicate charges if a prior attempt already succeeded.
        // Pass the original payment's RentAmount as customAmount so split payments charge the correct share.
        var nextAttempt = Math.Max(1, recentPayment.RetryAttempt + 1);
        var customAmount = recentPayment.RentAmount > 0 ? recentPayment.RentAmount + (decimal?)recentPayment.RepairOffset : null;

        _logger.LogInformation("Tenant {UserId} initiating on-demand retry for lease {LeaseId} (attempt {Attempt})",
            userId, leaseId, nextAttempt);

        // Update the original failed payment's RetryAttempt so the admin dashboard
        // reflects the correct attempt count and exhaustion status.
        recentPayment.RetryAttempt = nextAttempt;
        recentPayment.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        return await CreateMonthlyRentPaymentAsync(leaseId, userId, billingPeriod, nextAttempt, customAmount);
    }

    public async Task<byte[]> GenerateReceiptAsync(Guid paymentId, Guid userId)
    {
        var payment = await _db.Payments.FindAsync(paymentId)
            ?? throw new InvalidOperationException("Pagamento não encontrado.");

        if (payment.TenantId != userId && payment.LandlordId != userId)
            throw new UnauthorizedAccessException("Sem permissão para ver este pagamento.");

        if (payment.Status != PaymentStatus.Succeeded && payment.Status != PaymentStatus.Refunded && payment.Status != PaymentStatus.PartiallyRefunded)
            throw new InvalidOperationException("Comprovativo disponível apenas para pagamentos concluídos.");

        var lease = await _db.Leases.AsNoTracking().FirstOrDefaultAsync(l => l.Id == payment.LeaseId);
        var propertyTitle = "Contrato de arrendamento";
        if (lease is not null && _catalogAccess is not null)
        {
            var applicationContext = await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId);
            if (!string.IsNullOrWhiteSpace(applicationContext?.PropertyTitle))
                propertyTitle = applicationContext.PropertyTitle!;
        }

        var tenant = _userService is not null ? await _userService.GetProfileAsync(payment.TenantId) : null;
        var landlord = _userService is not null ? await _userService.GetProfileAsync(payment.LandlordId) : null;

        // Preferir o NIF congelado no lease (recolhido na candidatura); fallback ao perfil.
        var tenantNif = !string.IsNullOrWhiteSpace(lease?.TenantNif) ? lease.TenantNif : tenant?.Nif;
        var landlordNif = landlord?.Nif;

        var receiptNumber = $"REC-{payment.CreatedAt:yyyy}-{payment.Id.ToString()[..8].ToUpper()}";
        var paymentDate = RentTiming.ReceiptAt(payment)?.ToString("dd 'de' MMMM 'de' yyyy",
            System.Globalization.CultureInfo.GetCultureInfo("pt-PT")) ?? "por confirmar";
        var amountText = FormatCurrency(Math.Abs(payment.Amount));
        var paymentTypeLabel = payment.Type switch
        {
            PaymentType.InitialPayment => "Pagamento Inicial",
            PaymentType.MonthlyRent => RentSchedule.BillingPeriod(payment) is DateTime month
                ? $"Renda Mensal - {month:yyyy-MM}" : "Renda Mensal - período por confirmar",
            PaymentType.DepositRefund => "Reembolso de Caução",
            PaymentType.MonthlyRentRefund => "Reembolso de Renda",
            PaymentType.MutualExitRefund => "Reembolso por cessação por acordo",
            _ => "Pagamento"
        };

        // Generate PDF using QuestPDF
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

        var document = QuestPDF.Fluent.Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(50);
                page.DefaultTextStyle(x => x.FontSize(11));

                page.Header().Column(col =>
                {
                    col.Item().Text("WeKaza").FontSize(20).Bold();
                    col.Item().Text("Comprovativo de movimento").FontSize(14).SemiBold();
                    col.Item().LineHorizontal(1).LineColor(Colors.Grey.Lighten2);
                });

                page.Content().Column(col =>
                {
                    col.Spacing(10);
                    col.Item().Text($"Referência WeKaza · {receiptNumber}").SemiBold();
                    col.Item().Text($"Data: {paymentDate}");
                    col.Item().PaddingVertical(5);
                    col.Item().Text("Senhorio:").SemiBold();
                    col.Item().Text(landlord?.Name ?? "—");
                    col.Item().Text($"NIF: {(string.IsNullOrWhiteSpace(landlordNif) ? "—" : landlordNif)}");
                    col.Item().PaddingVertical(5);
                    col.Item().Text("Inquilino:").SemiBold();
                    col.Item().Text(tenant?.Name ?? "—");
                    col.Item().Text($"NIF: {(string.IsNullOrWhiteSpace(tenantNif) ? "—" : tenantNif)}");
                    col.Item().PaddingVertical(5);
                    col.Item().Text("Imóvel:").SemiBold();
                    col.Item().Text(propertyTitle);
                    col.Item().PaddingVertical(5);
                    col.Item().LineHorizontal(1).LineColor(Colors.Grey.Lighten2);
                    col.Item().Row(row =>
                    {
                        row.RelativeItem().Text("Descrição").SemiBold();
                        row.ConstantItem(120).AlignRight().Text("Valor").SemiBold();
                    });
                    col.Item().LineHorizontal(0.5f).LineColor(Colors.Grey.Lighten3);
                    col.Item().Row(row =>
                    {
                        row.RelativeItem().Text(paymentTypeLabel);
                        row.ConstantItem(120).AlignRight().Text(amountText);
                    });
                    col.Item().LineHorizontal(1).LineColor(Colors.Grey.Lighten2);

                    if (payment.RepairOffset > 0)
                    {
                        col.Item().Text($"Quota de renda · {FormatCurrency(payment.Amount + payment.RepairOffset)}");
                        col.Item().Text($"Dedução por reparações · −{FormatCurrency(payment.RepairOffset)}");
                    }
                    if (payment.Type == PaymentType.InitialPayment &&
                        payment.RentAmount + payment.AdvanceRentAmount + payment.DepositAmount == payment.Amount)
                    {
                        col.Item().Text($"Renda · {FormatCurrency(payment.RentAmount)}");
                        if (payment.AdvanceRentAmount > 0) col.Item().Text($"Adiantamento · {FormatCurrency(payment.AdvanceRentAmount)}");
                        if (payment.DepositAmount > 0) col.Item().Text($"Caução · {FormatCurrency(payment.DepositAmount)}");
                    }
                    if (payment.Status is PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
                    {
                        var status = payment.Status == PaymentStatus.Refunded ? "Reembolso total" : "Reembolso parcial";
                        col.Item().Text(payment.RefundedAmount > 0 ? $"{status} · {FormatCurrency(payment.RefundedAmount)}" : status);
                    }

                    col.Item().PaddingTop(15).Background("#fef3c7").Border(1).BorderColor("#f59e0b").Padding(10).Text(
                        "Documento informativo. Não substitui uma fatura nem o recibo de renda eletrónico a emitir, quando aplicável, no Portal das Finanças.")
                        .FontSize(9).FontColor("#92400e");
                });

                page.Footer().AlignCenter().Text(t => t.Span($"WeKaza — Plataforma de Arrendamento • Comprovativo gerado em {DateTime.UtcNow:dd/MM/yyyy}").FontSize(8).FontColor(Colors.Grey.Medium));
            });
        });

        return document.GeneratePdf();
    }

    #endregion

    #region Webhooks

    public async Task HandlePaymentSucceededAsync(string paymentIntentId)
    {
        using var activity = Telemetry.Source.StartActivity("StripeWebhook");
        activity?.SetTag("payment.type", "payment_succeeded");
        activity?.SetTag("payment.intent_id", paymentIntentId);
        var payment = await _db.Payments
            .FirstOrDefaultAsync(p => p.StripePaymentIntentId == paymentIntentId);

        if (payment == null)
        {
            var serviceLease = await _db.Leases.SingleOrDefaultAsync(l => l.ServiceIntentId == paymentIntentId);
            if (serviceLease != null)
            {
                if (serviceLease.ServicePaidAt == null)
                    await ConfirmActivationAsync(serviceLease.Id, serviceLease.LandlordId);
                return;
            }
            _logger.LogWarning("Webhook payment_intent.succeeded para PI desconhecido: {PaymentIntentId}", paymentIntentId);
            return;
        }

        if (payment.Status is PaymentStatus.Succeeded or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            // A crash can separate the persisted payment, lease and catalog writes.
            if (payment.Status == PaymentStatus.Succeeded && payment.Type == PaymentType.InitialPayment)
                await _leaseActivationService.ActivateLeaseAfterPaymentAsync(payment.LeaseId);
            _logger.LogInformation("Webhook duplicado payment_intent.succeeded ignorado para pagamento {PaymentId}", payment.Id);
            return;
        }

        payment.Status = PaymentStatus.Succeeded;
        payment.FailureReason = null;
        payment.MarkedLateAt = null;
        payment.PaidAt ??= DateTime.UtcNow;
        payment.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();

        _logger.LogInformation("Pagamento {PaymentId} confirmado para lease {LeaseId}", payment.Id, payment.LeaseId);

        // Se é pagamento inicial, ativar o lease
        if (payment.Type == PaymentType.InitialPayment)
        {
            await _leaseActivationService.ActivateLeaseAfterPaymentAsync(payment.LeaseId);
            return;
        }

        await NotifyPaymentSucceededAsync(payment);
    }

    public async Task HandlePaymentFailedAsync(string paymentIntentId, string? failureMessage)
    {
        using var activity = Telemetry.Source.StartActivity("StripeWebhook");
        activity?.SetTag("payment.type", "payment_failed");
        activity?.SetTag("payment.intent_id", paymentIntentId);
        var payment = await _db.Payments
            .FirstOrDefaultAsync(p => p.StripePaymentIntentId == paymentIntentId);

        if (payment == null)
        {
            _logger.LogWarning("Webhook payment_intent.payment_failed para PI desconhecido: {PaymentIntentId}", paymentIntentId);
            return;
        }

        if (payment.Status == PaymentStatus.Failed || payment.Status == PaymentStatus.Succeeded
            || payment.Status == PaymentStatus.Refunded || payment.Status == PaymentStatus.PartiallyRefunded)
        {
            _logger.LogInformation("Webhook payment_intent.payment_failed ignorado para pagamento {PaymentId} (estado terminal: {Status})", payment.Id, payment.Status);
            return;
        }

        payment.Status = PaymentStatus.Failed;
        payment.FailureReason = failureMessage;
        payment.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();

        _logger.LogWarning("Pagamento {PaymentId} falhou para lease {LeaseId}: {Reason}", payment.Id, payment.LeaseId, failureMessage);

        if (await _db.Leases.AnyAsync(l => l.Id == payment.LeaseId && l.Status == LeaseStatus.ManagementEnded) ||
            payment.IdempotencyKey?.EndsWith("_voluntary") == true ||
            await RentDisputePolicy.HeldPaymentAsync(_db, payment)) return;

        // Schedule retry for monthly rent payments (not initial payments or refunds)
        if (payment.Type == PaymentType.MonthlyRent && payment.RetryAttempt < 3 && RentSchedule.BillingPeriod(payment) is DateTime retryMonth)
        {
            var nextAttempt = payment.RetryAttempt + 1;
            var delay = nextAttempt switch
            {
                1 => TimeSpan.FromDays(3),
                2 => TimeSpan.FromDays(7),
                3 => TimeSpan.FromDays(14),
                _ => TimeSpan.FromDays(14)
            };

            // Update the payment record with the next retry attempt number
            payment.RetryAttempt = nextAttempt;
            await _db.SaveChangesAsync();

            // Schedule the retry via Hangfire — pass the attempt number and the original
            // payment's RentAmount as customAmount so split payments charge the correct share
            _backgroundJobs.Schedule<MonthlyRentCollectionJob>(
                job => job.RetryRentAsync(payment.LeaseId, payment.TenantId, retryMonth, nextAttempt, payment.RentAmount > 0 ? payment.RentAmount + payment.RepairOffset : null),
                delay);

            _logger.LogInformation(
                "Scheduled retry {Attempt}/3 for monthly rent payment {PaymentId} (lease {LeaseId}) in {Delay} days",
                nextAttempt, payment.Id, payment.LeaseId, delay.TotalDays);
        }

        // Notify after the retry attempt is bumped, so the notification includes the correct
        // retry schedule info (RetryAttempt reflects the next attempt number).
        await NotifyPaymentFailedAsync(payment);
    }

    public async Task HandlePaymentRequiresActionAsync(string paymentIntentId)
    {
        using var activity = Telemetry.Source.StartActivity("StripeWebhook");
        activity?.SetTag("payment.type", "requires_action");
        activity?.SetTag("payment.intent_id", paymentIntentId);

        var payment = await _db.Payments
            .FirstOrDefaultAsync(p => p.StripePaymentIntentId == paymentIntentId);

        if (payment == null)
        {
            _logger.LogWarning("Webhook payment_intent.requires_action para PI desconhecido: {PaymentIntentId}", paymentIntentId);
            return;
        }

        // Guard: if the payment already succeeded (webhook ordering race —
        // payment_intent.succeeded arrived before payment_intent.requires_action),
        // don't overwrite the success status.
        if (payment.Status is PaymentStatus.Succeeded or PaymentStatus.Refunded or PaymentStatus.PartiallyRefunded ||
            await _db.Leases.AnyAsync(l => l.Id == payment.LeaseId && l.Status == LeaseStatus.ManagementEnded))
        {
            _logger.LogInformation("Ignoring requires_action webhook for closed payment or management {PaymentId}", payment.Id);
            return;
        }

        if (payment.IdempotencyKey?.EndsWith("_voluntary") != true &&
            await RentDisputePolicy.HeldPaymentAsync(_db, payment)) return;

        // Guard: if already in Pending, only send a reminder if >1 hour since last notification
        // (prevents notification spam from duplicate Stripe webhooks)
        if (payment.Status == PaymentStatus.Pending)
        {
            if (payment.UpdatedAt.HasValue && (DateTime.UtcNow - payment.UpdatedAt.Value).TotalMinutes < 60)
            {
                _logger.LogInformation("Payment {PaymentId} already Pending — skipping notification (sent <1h ago)", payment.Id);
                return;
            }
            _logger.LogInformation("Payment {PaymentId} already Pending — sending reminder (>1h since last)", payment.Id);
        }

        payment.Status = PaymentStatus.Pending; // needs 3DS authentication
        payment.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        _logger.LogInformation("Payment {PaymentId} requires 3D Secure authentication (lease {LeaseId})", payment.Id, payment.LeaseId);

        // Notify tenant: they need to authenticate the payment in the app
        var amount = FormatCurrency(payment.Amount);
        var paymentUrl = BuildFrontendUrl($"/payments/{payment.Id}");
        var tenantMessage = payment.Type == PaymentType.MonthlyRent
            ? $"O teu pagamento de renda mensal de {amount} precisa de autenticação 3D Secure. Confirma em: {paymentUrl}"
            : $"O teu pagamento de {amount} precisa de autenticação 3D Secure. Confirma em: {paymentUrl}";

        var landlordMessage = payment.Type == PaymentType.MonthlyRent
            ? $"A cobrança da renda mensal de {amount} requer autenticação do inquilino. O inquilino foi notificado."
            : $"Um pagamento de {amount} associado ao arrendamento requer autenticação do inquilino.";

        await _notificationService.SendNotificationAsync(payment.TenantId, "payment", tenantMessage, payment.Id);
        await _notificationService.SendNotificationAsync(payment.LandlordId, "payment", landlordMessage, payment.Id);
        await TrySendPaymentStatusEmailAsync(payment, payment.TenantId, CommunicationEmailTemplateKeys.PaymentFailed, "requer autenticação");
        await TrySendPaymentStatusEmailAsync(payment, payment.LandlordId, CommunicationEmailTemplateKeys.PaymentFailed, "requer autenticação");
    }

    public async Task HandlePaymentProcessingAsync(string paymentIntentId)
    {
        var payment = await _db.Payments.FirstOrDefaultAsync(p => p.StripePaymentIntentId == paymentIntentId);
        if (payment == null) return;
        if (payment.Status == PaymentStatus.Succeeded || payment.Status == PaymentStatus.Failed
            || payment.Status == PaymentStatus.Refunded || payment.Status == PaymentStatus.PartiallyRefunded) return; // don't overwrite terminal states
        payment.Status = PaymentStatus.Processing;
        payment.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        _logger.LogInformation("Payment {PaymentId} entered processing state", payment.Id);
    }

    public async Task HandlePaymentCanceledAsync(string paymentIntentId)
    {
        var payment = await _db.Payments.FirstOrDefaultAsync(p => p.StripePaymentIntentId == paymentIntentId);
        if (payment == null) return;
        if (payment.Status == PaymentStatus.Succeeded || payment.Status == PaymentStatus.Failed
            || payment.Status == PaymentStatus.Refunded || payment.Status == PaymentStatus.PartiallyRefunded) return; // don't overwrite terminal states
        payment.Status = PaymentStatus.Failed;
        payment.FailureReason = "PaymentIntent cancelado";
        payment.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        _logger.LogWarning("Payment {PaymentId} was canceled", payment.Id);
    }

    #endregion

    #region Refunds

    public async Task<PaymentDto> RefundDepositAsync(Guid leaseId, decimal amount, Guid userId, Guid? version = null, Guid? retryOf = null)
    {
        var lease = await _leaseAccessService.GetLeaseAccessContextAsync(leaseId)
            ?? throw new InvalidOperationException("Lease não encontrado.");

        if (lease.LandlordId != userId)
            throw new UnauthorizedAccessException("Apenas o proprietário pode autorizar reembolso de caução.");

        var agreement = await _db.Leases.SingleAsync(l => l.Id == leaseId);
        if (agreement.LandlordId != userId) throw new UnauthorizedAccessException();
        // Serialize the balance check and reservation with other authorizations, revisions and objections.
        await using var reservation = _db.Database.IsNpgsql() && _db.Database.CurrentTransaction == null
            ? await _db.Database.BeginTransactionAsync() : null;
        if (_db.Database.IsNpgsql())
        {
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT 1 FROM leasing."Leases" WHERE "Id" = {leaseId} FOR UPDATE""");
            await _db.Entry(agreement).ReloadAsync();
            if (agreement.LandlordId != userId) throw new UnauthorizedAccessException();
        }
        if (!DepositPolicy.Ended(agreement) || version != agreement.LifecycleVersion)
            throw new InvalidOperationException("Confirma o fim do arrendamento e a versão atual do acerto.");
        if (await HandoverPolicy.UnderReviewAsync(_db, leaseId))
            throw new InvalidOperationException("Confirma a situação da contestação antes de movimentar a caução.");

        var initialPayment = await HandoverPolicy.RefundablePaymentAsync(_db, leaseId)
            ?? throw new InvalidOperationException("Confirma o pagamento inicial e as devoluções já registadas antes de avançar.");

        if (amount <= 0 || decimal.Round(amount, 2) != amount) throw new InvalidOperationException("Valor inválido.");
        if (initialPayment.RequiresReconciliation)
            throw new InvalidOperationException("Confirma a situação da cobrança antes de devolver a caução.");
        if (amount > initialPayment.DepositAmount)
            throw new InvalidOperationException($"O valor de reembolso ({amount}€) excede a caução ({initialPayment.DepositAmount}€).");

        var proposal = await DepositPolicy.CurrentAsync(_db, leaseId);
        if (amount != DepositPolicy.AuthorizedAmount(agreement, initialPayment, proposal))
            throw new InvalidOperationException("A devolução deve corresponder ao saldo aceite por todos os inquilinos.");
        var previousFailure = await _db.Payments.Where(p => p.LeaseId == leaseId && p.Type == PaymentType.DepositRefund &&
                p.FailedRefundVerifiedAt != null).OrderByDescending(p => p.CreatedAt)
            .Select(p => (Guid?)p.Id).FirstOrDefaultAsync();
        if (retryOf != previousFailure)
            throw new InvalidOperationException("Atualiza o acerto e autoriza expressamente a nova tentativa.");

        // Deposit is untaxed (PlatformFee = 0 on the initial payment's deposit
        // portion), so there is no application fee to refund here — the refund
        // returns the deposit amount to the tenant via the transfer reversal only.
        var refundOptions = new RefundCreateOptions
        {
            PaymentIntent = initialPayment.StripePaymentIntentId,
            Amount = (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero),
            ReverseTransfer = true,
            Metadata = new Dictionary<string, string>
            {
                ["type"] = "deposit_refund",
                ["trustrent_lease_id"] = leaseId.ToString()
            }
        };

        // Reserve once before contacting the provider. A concurrent dispute changes the same
        // lifecycle version. An uncertain outcome must be reconciled before another transfer.
        var refundPayment = new Models.Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = leaseId,
            TenantId = initialPayment.TenantId,
            LandlordId = lease.LandlordId,
            StripePaymentIntentId = $"refund_{initialPayment.Id:N}",
            IdempotencyKey = $"deposit_return_{initialPayment.Id:N}_{retryOf:N}",
            Type = PaymentType.DepositRefund,
            Amount = -amount,
            PlatformFee = 0,
            LandlordAmount = -amount,
            RentAmount = 0,
            DepositAmount = -amount,
            AdvanceRentAmount = 0,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _db.Payments.Add(refundPayment);
        agreement.LifecycleVersion = Guid.NewGuid();
        initialPayment.RequiresReconciliation = true;
        initialPayment.UpdatedAt = DateTime.UtcNow;
        _db.LeaseHistories.Add(new LeaseHistory
        {
            LeaseId = leaseId, ActorId = userId, Action = "DepositRefundAuthorized",
            EventData = System.Text.Json.JsonSerializer.Serialize(new { proposalId = proposal?.Id, retryOf, refundPayment.Id }),
            Message = $"Devolução da caução autorizada pelo senhorio — {amount:F2} €."
        });
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { throw new InvalidOperationException("O arrendamento mudou. Revê os movimentos e as contestações."); }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            throw new InvalidOperationException("Já existe uma devolução registada.");
        }

        if (reservation != null) await reservation.CommitAsync();
        refundOptions.Metadata["wekaza_refund_id"] = refundPayment.Id.ToString();
        Refund refund;
        try { refund = await StripeCreateRefundAsync(refundOptions); }
        catch (StripeException ex)
        {
            _logger.LogWarning(ex, "Deposit refund requires reconciliation for {PaymentId}", refundPayment.Id);
            throw new InvalidOperationException("Confirma o estado da devolução com o apoio antes de avançar.");
        }
        refundPayment.StripeTransferId = refund.Id;
        refundPayment.UpdatedAt = DateTime.UtcNow;
        if (refund.Status != "succeeded" || refund.PaymentIntentId != initialPayment.StripePaymentIntentId ||
            refund.Amount != refundOptions.Amount || refund.Currency != "eur" || string.IsNullOrWhiteSpace(refund.Id))
        {
            if (refund.Status is "failed" or "canceled") refundPayment.Status = PaymentStatus.Failed;
            await _db.SaveChangesAsync();
            throw new InvalidOperationException("Devolução ainda sem confirmação. Revê os movimentos com o apoio.");
        }
        refundPayment.Status = PaymentStatus.Succeeded;
        refundPayment.PaidAt = DateTime.UtcNow;
        initialPayment.RefundedAmount += amount;
        initialPayment.TransferReversed += amount;
        initialPayment.Status = initialPayment.RefundedAmount >= initialPayment.Amount ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        initialPayment.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();

        _logger.LogInformation("Reembolso de caução {Amount}€ efetuado para lease {LeaseId}", amount, leaseId);

        await NotifyDepositRefundAsync(refundPayment);

        return MapPaymentToDto(refundPayment);
    }

    private async Task NotifyPaymentSucceededAsync(Payment payment)
    {
        var amount = FormatCurrency(payment.Amount);
        var tenantMessage = payment.Type == PaymentType.MonthlyRent
            ? $"A tua renda mensal de {amount} foi confirmada com sucesso."
            : $"O teu pagamento de {amount} foi confirmado com sucesso."
            ;
        var landlordMessage = payment.Type == PaymentType.MonthlyRent
            ? $"Recebeste a confirmação da renda mensal de {amount}."
            : $"Foi confirmado um pagamento de {amount} associado ao teu arrendamento."
            ;

        await _notificationService.SendNotificationAsync(payment.TenantId, "payment", tenantMessage, payment.Id);
        await _notificationService.SendNotificationAsync(payment.LandlordId, "payment", landlordMessage, payment.Id);
        await TrySendPaymentStatusEmailAsync(payment, payment.TenantId, CommunicationEmailTemplateKeys.PaymentSucceeded, "confirmado");
        await TrySendPaymentStatusEmailAsync(payment, payment.LandlordId, CommunicationEmailTemplateKeys.PaymentSucceeded, "confirmado");
    }

    private async Task NotifyPaymentFailedAsync(Payment payment)
    {
        var amount = FormatCurrency(payment.Amount);
        var reasonSuffix = string.IsNullOrWhiteSpace(payment.FailureReason)
            ? string.Empty
            : $" Motivo: {payment.FailureReason}.";

        var paymentUrl = BuildFrontendUrl($"/payments/{payment.Id}");
        // RetryAttempt was already bumped to the NEXT attempt number by HandlePaymentFailedAsync
        // before calling this method. A retry is only scheduled if RetryAttempt < 3 (checked in
        // the scheduling block above). So RetryAttempt == 3 means retries are exhausted.
        var retryScheduled = payment.Type == PaymentType.MonthlyRent && payment.RetryAttempt > 0 && payment.RetryAttempt < 3;
        var retryInfo = retryScheduled
            ? $" Será feita uma nova tentativa automática em {payment.RetryAttempt switch { 1 => "3 dias", 2 => "7 dias", _ => "14 dias" }}. Podes pagar agora em: {paymentUrl}"
            : payment.Type == PaymentType.MonthlyRent
                ? $" Podes pagar agora em: {paymentUrl}"
                : string.Empty;

        var tenantMessage = payment.Type == PaymentType.MonthlyRent
            ? $"A renda mensal de {amount} falhou.{reasonSuffix}{retryInfo}"
            : $"O pagamento de {amount} não foi concluído.{reasonSuffix} Verifica o método de pagamento.";

        var landlordMessage = payment.Type == PaymentType.MonthlyRent
            ? retryScheduled
                ? $"A cobrança da renda mensal de {amount} falhou (tentativa {payment.RetryAttempt}/3).{reasonSuffix} Será feita uma nova tentativa em {payment.RetryAttempt switch { 1 => "3 dias", 2 => "7 dias", _ => "14 dias" }}."
                : $"A cobrança da renda mensal de {amount} falhou após 3 tentativas.{reasonSuffix} Contacta o inquilino."
            : $"Um pagamento de {amount} associado ao arrendamento falhou.{reasonSuffix}";

        await _notificationService.SendNotificationAsync(payment.TenantId, "payment", tenantMessage, payment.Id);
        await _notificationService.SendNotificationAsync(payment.LandlordId, "payment", landlordMessage, payment.Id);
        await TrySendPaymentStatusEmailAsync(payment, payment.TenantId, CommunicationEmailTemplateKeys.PaymentFailed, "falhou");
        await TrySendPaymentStatusEmailAsync(payment, payment.LandlordId, CommunicationEmailTemplateKeys.PaymentFailed, "falhou");
    }

    private async Task NotifyDepositRefundAsync(Payment refundPayment)
    {
        var amount = FormatCurrency(Math.Abs(refundPayment.Amount));
        await _notificationService.SendNotificationAsync(
            refundPayment.TenantId,
            "payment",
            $"Foi emitido um reembolso de caução no valor de {amount}.",
            refundPayment.Id);

        await _notificationService.SendNotificationAsync(
            refundPayment.LandlordId,
            "payment",
            $"O reembolso de caução de {amount} foi processado com sucesso.",
            refundPayment.Id);

        await TrySendPaymentStatusEmailAsync(refundPayment, refundPayment.TenantId, CommunicationEmailTemplateKeys.PaymentDepositRefunded, "reembolsado");
        await TrySendPaymentStatusEmailAsync(refundPayment, refundPayment.LandlordId, CommunicationEmailTemplateKeys.PaymentDepositRefunded, "reembolsado");
    }

    public async Task<PaymentDto> RefundMonthlyRentPaymentAsync(Guid paymentId, decimal amount, Guid userId)
    {
        var payment = await _db.Payments.FindAsync(paymentId)
            ?? throw new InvalidOperationException("Pagamento não encontrado.");

        if (payment.LandlordId != userId)
            throw new UnauthorizedAccessException("Apenas o proprietário pode autorizar reembolsos.");

        if (payment.Type != PaymentType.MonthlyRent)
            throw new InvalidOperationException("Apenas pagamentos de renda mensal podem ser reembolsados.");

        await using var tx = _db.Database.IsNpgsql() && _db.Database.CurrentTransaction == null
            ? await _db.Database.BeginTransactionAsync() : null;
        if (_db.Database.IsNpgsql())
        {
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT 1 FROM leasing."Leases" WHERE "Id" = {payment.LeaseId} FOR UPDATE""");
            await _db.Entry(payment).ReloadAsync();
            if (payment.LandlordId != userId || payment.Type != PaymentType.MonthlyRent)
                throw new UnauthorizedAccessException();
        }
        if (payment.Status != PaymentStatus.Succeeded || payment.RequiresReconciliation)
            throw new InvalidOperationException("Apenas pagamentos concluídos e conciliados podem ser reembolsados.");

        var exit = await _db.MutualExits.AsNoTracking().SingleOrDefaultAsync(e =>
            e.LeaseId == payment.LeaseId && e.ClosedAt == null);
        if (exit?.State is "Signing" or "NeedsReview" ||
            exit?.State is "Agreed" or "Completed" &&
            (exit.Returns.Any(x => x.PaymentId == payment.Id) || RentSchedule.BillingPeriod(payment) is not DateTime month ||
             DateOnly.FromDateTime(month.AddMonths(1)) > exit.Quote.Period.Start))
            throw new InvalidOperationException("Confirma o acerto da cessação antes de devolver esta renda.");
        var reservationKey = $"rent_return_{payment.Id:N}";
        if (await _db.Payments.AnyAsync(p => p.IdempotencyKey == reservationKey))
            throw new InvalidOperationException("Já existe uma devolução registada para esta cobrança.");

        if (amount <= 0 || decimal.Round(amount, 2) != amount) throw new InvalidOperationException("Valor inválido.");
        if (amount > payment.Amount)
            throw new InvalidOperationException($"O valor de reembolso ({amount}€) excede o pagamento ({payment.Amount}€).");

        // Full refund → tenant gets 100% back: RefundApplicationFee=true makes the
        // platform return its application fee, so the landlord is made whole (the
        // transfer reversal only takes the landlord's net). Partial refunds keep the
        // fee with the platform (the fee is only refunded once, and proportionally
        // returning it would require setting ApplicationFeeAmount on the refund —
        // not needed for the product rule, which only mandates full-amount refunds).
        var isFullRefund = amount >= payment.Amount;
        var refundOptions = new RefundCreateOptions
        {
            PaymentIntent = payment.StripePaymentIntentId,
            Amount = (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero),
            ReverseTransfer = true,
            RefundApplicationFee = isFullRefund && payment.PlatformFee > 0,
            Metadata = new Dictionary<string, string>
            {
                ["type"] = "monthly_rent_refund",
                ["trustrent_lease_id"] = payment.LeaseId.ToString(),
                ["original_payment_id"] = paymentId.ToString()
            }
        };

        var refundPayment = new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = payment.LeaseId,
            TenantId = payment.TenantId,
            LandlordId = payment.LandlordId,
            StripePaymentIntentId = $"refund_{payment.Id:N}",
            IdempotencyKey = reservationKey,
            Type = PaymentType.MonthlyRentRefund,
            Amount = -amount,
            // Full refund: Stripe executes RefundApplicationFee=true, so the platform
            // returns its fee (payment.PlatformFee) and only the landlord's net
            // (amount - PlatformFee) is reversed from the landlord via the transfer
            // reversal. Partial refunds keep the fee with the platform.
            PlatformFee = isFullRefund ? -payment.PlatformFee : 0m,
            LandlordAmount = isFullRefund ? -(amount - payment.PlatformFee) : -amount,
            RentAmount = 0,
            Currency = "eur",
            Status = PaymentStatus.Processing,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        // Reserve before issuing the refund. A timeout is not proof of failure.
        _db.Payments.Add(refundPayment);
        payment.RequiresReconciliation = true;
        payment.UpdatedAt = DateTime.UtcNow;
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException ||
            ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            throw new InvalidOperationException("O pagamento mudou. Confirma os movimentos antes de avançar.");
        }
        if (tx != null) await tx.CommitAsync();
        refundOptions.Metadata["wekaza_refund_id"] = refundPayment.Id.ToString();
        Refund refund;
        try { refund = await StripeCreateRefundAsync(refundOptions); }
        catch (StripeException ex)
        {
            throw new InvalidOperationException("A devolução aguarda confirmação da Stripe.", ex);
        }
        refundPayment.StripeTransferId = refund.Id;
        refundPayment.UpdatedAt = DateTime.UtcNow;
        if (refund.Status != "succeeded" || refund.PaymentIntentId != payment.StripePaymentIntentId ||
            refund.Amount != refundOptions.Amount || refund.Currency != "eur" || string.IsNullOrWhiteSpace(refund.Id))
        {
            if (refund.Status is "failed" or "canceled") refundPayment.Status = PaymentStatus.Failed;
            await _db.SaveChangesAsync();
            throw new InvalidOperationException("Devolução ainda sem confirmação. Revê os movimentos com o apoio.");
        }
        refundPayment.Status = PaymentStatus.Refunded;
        refundPayment.PaidAt = DateTime.UtcNow;
        payment.RefundedAmount = amount;
        payment.FeeRefunded = -refundPayment.PlatformFee;
        payment.TransferReversed = amount;
        if (amount >= payment.Amount)
            payment.Status = PaymentStatus.Refunded;
        else
            payment.Status = PaymentStatus.PartiallyRefunded;
        payment.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();

        _logger.LogInformation("Monthly rent refund {Amount}€ for payment {PaymentId} (lease {LeaseId})", amount, paymentId, payment.LeaseId);

        // Send refund-specific notifications (not deposit refund wording)
        var refundAmount = FormatCurrency(amount);
        await _notificationService.SendNotificationAsync(
            refundPayment.TenantId, "payment",
            $"Foi emitido um reembolso de renda no valor de {refundAmount}.",
            refundPayment.Id);
        await _notificationService.SendNotificationAsync(
            refundPayment.LandlordId, "payment",
            $"O reembolso de renda de {refundAmount} foi processado com sucesso.",
            refundPayment.Id);

        return MapPaymentToDto(refundPayment);
    }

    private async Task TrySendPaymentStatusEmailAsync(Payment payment, Guid recipientId, string templateKey, string paymentStatusLabel)
    {
        if (_communicationContentService is null || _emailService is null || _userService is null)
            return;

        var recipient = await _userService.GetProfileAsync(recipientId);
        if (recipient is null || string.IsNullOrWhiteSpace(recipient.Email))
            return;

        var lease = await _db.Leases.AsNoTracking().FirstOrDefaultAsync(item => item.Id == payment.LeaseId);
        var propertyTitle = "Contrato de arrendamento";
        if (lease is not null && _catalogAccess is not null)
        {
            var applicationContext = await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId);
            if (!string.IsNullOrWhiteSpace(applicationContext?.PropertyTitle))
                propertyTitle = applicationContext.PropertyTitle!;
        }

        var renderedTemplate = await _communicationContentService.RenderEmailTemplateAsync(
            templateKey,
            new Dictionary<string, string?>
            {
                ["PropertyTitle"] = propertyTitle,
                ["PaymentAmount"] = FormatCurrency(Math.Abs(payment.Amount)),
                ["PaymentTypeLabel"] = DescribePaymentType(payment.Type),
                ["PaymentStatusLabel"] = paymentStatusLabel,
                ["FailureReason"] = string.IsNullOrWhiteSpace(payment.FailureReason) ? "Sem detalhe adicional fornecido pelo processador de pagamentos." : payment.FailureReason,
                ["LeaseUrl"] = BuildFrontendUrl($"/payments/{payment.Id}")
            });

        await _emailService.SendEmailAsync(recipient.Email, renderedTemplate.Subject, renderedTemplate.BodyHtml);
    }

    private string BuildFrontendUrl(string relativePath)
    {
        var frontendBaseUrl = _configuration["Frontend:BaseUrl"]
            ?? _configuration["App:FrontendBaseUrl"]
            ?? "http://localhost:5173";

        return $"{frontendBaseUrl.TrimEnd('/')}/{relativePath.TrimStart('/')}";
    }

    private static string DescribePaymentType(PaymentType type)
        => type switch
        {
            PaymentType.InitialPayment => "pagamento inicial",
            PaymentType.MonthlyRent => "renda mensal",
            PaymentType.DepositRefund => "reembolso de caução",
            PaymentType.MonthlyRentRefund => "reembolso de renda",
            _ => "pagamento"
        };

    private static string FormatCurrency(decimal amount)
        => amount.ToString("C2", CultureInfo.GetCultureInfo("pt-PT"));

    #endregion

    #region Stripe API wrappers

    /// <summary>
    /// Creates a PaymentIntent on Stripe. Extracted as virtual for unit testing.
    /// </summary>
    protected virtual async Task<PaymentIntent> StripeCreatePaymentIntentAsync(
        PaymentIntentCreateOptions options, RequestOptions requestOptions)
    {
        return await new PaymentIntentService().CreateAsync(options, requestOptions);
    }

    /// <summary>
    /// Retrieves a PaymentIntent from Stripe by ID. Extracted as virtual for unit testing.
    /// </summary>
    protected virtual async Task<PaymentIntent> StripeGetPaymentIntentAsync(string paymentIntentId)
    {
        return await new PaymentIntentService().GetAsync(paymentIntentId);
    }

    /// <summary>
    /// Creates a Refund on Stripe. Extracted as virtual for unit testing.
    /// </summary>
    protected virtual async Task<Refund> StripeCreateRefundAsync(RefundCreateOptions options)
    {
        return await new RefundService().CreateAsync(options, new RequestOptions
        {
            IdempotencyKey = options.Metadata?.GetValueOrDefault("type") is "deposit_refund" or "exit_refund"
                ? $"{(options.Metadata["type"] == "deposit_refund" ? "deposit" : "exit")}_{options.Metadata["wekaza_refund_id"]}"
                : $"refund_{options.PaymentIntent}_{options.Amount}"
        });
    }

    /// <summary>
    /// Searches Stripe for PaymentIntents matching the query. Extracted as virtual for unit testing.
    /// </summary>
    protected virtual async Task<StripeSearchResult<PaymentIntent>> StripeSearchPaymentIntentsAsync(
        PaymentIntentSearchOptions options)
    {
        return await new PaymentIntentService().SearchAsync(options);
    }

    #endregion

    #region Private Helpers

    private async Task<PaymentIntent> ConfirmPaymentIntentIfNeededAsync(
        PaymentIntentService piService,
        Payment payment,
        PaymentIntent paymentIntent,
        string? paymentMethodId, string? customerId)
    {
        if (string.IsNullOrWhiteSpace(paymentMethodId))
            return paymentIntent;

        var confirmableStatuses = new[] { "requires_payment_method", "requires_confirmation" };
        if (!confirmableStatuses.Contains(paymentIntent.Status))
            return paymentIntent;

        if (paymentIntent.CustomerId == null)
            await piService.UpdateAsync(paymentIntent.Id, new PaymentIntentUpdateOptions { Customer = customerId });
        else if (paymentIntent.CustomerId != customerId)
            throw new InvalidOperationException("O cliente da cobrança não corresponde à tua conta.");
        try
        {
            payment.InitiatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            return await piService.ConfirmAsync(paymentIntent.Id, new PaymentIntentConfirmOptions
            {
                PaymentMethod = paymentMethodId, ReturnUrl = BuildFrontendUrl("/dashboard")
            });
        }
        catch (StripeException ex) when (ex.StripeError?.Type == "card_error")
        {
            await HandlePaymentFailedAsync(paymentIntent.Id, "O pagamento foi recusado.");
            throw new InvalidOperationException("O pagamento foi recusado. Confirma o método de pagamento.", ex);
        }
    }

    private PaymentBreakdownDto CalculateBreakdown(decimal monthlyRent, int advanceRentMonths, decimal deposit)
    {
        var advanceRent = monthlyRent * advanceRentMonths;
        var total = monthlyRent + advanceRent + deposit;

        // Taxa plataforma: 30€ (PlatformFeePerMonth em cêntimos / 100) por cada mês de renda
        // Mês corrente + meses antecipados. Caução não é taxada.
        var feePerMonth = _platformFeePerMonth / 100m;
        var platformFee = feePerMonth * (1 + advanceRentMonths);

        var landlordReceives = total - platformFee;

        return new PaymentBreakdownDto(
            MonthlyRent: monthlyRent,
            AdvanceRent: advanceRent,
            AdvanceRentMonths: advanceRentMonths,
            Deposit: deposit,
            PlatformFee: platformFee,
            Total: total,
            LandlordReceives: landlordReceives
        );
    }

    private static PaymentDto MapPaymentToDto(Models.Payment p, bool includeFee = true) => new(
        p.Id, p.LeaseId, p.Type, p.Amount,
        includeFee ? p.PlatformFee : null,
        includeFee ? p.LandlordAmount : null,
        p.RentAmount, p.DepositAmount, p.AdvanceRentAmount,
        p.Currency, p.Status, p.FailureReason, RentTiming.ReceiptAt(p), p.CreatedAt,
        p.StripePaymentIntentId, p.RetryAttempt, p.UpdatedAt,
        RentSchedule.BillingPeriod(p)?.ToString("yyyy-MM", CultureInfo.InvariantCulture),
        RentDueOn: p.RentDueOn, FirstAdvanceMonth: p.FirstAdvanceMonth, AdvanceMonths: p.AdvanceMonths,
        AmountReceived: p.AmountReceived,
        InitiatedAt: p.InitiatedAt, ProviderConfirmedAt: p.ProviderConfirmedAt, WebhookReceivedAt: p.WebhookReceivedAt,
        RecordedAt: p.PaidAt, RepairOffset: p.RepairOffset,
        ActivationDiscount: includeFee ? p.ActivationDiscount : null,
        RefundedAmount: p.RefundedAmount, FeeRefunded: includeFee ? p.FeeRefunded : null,
        TransferReversed: includeFee ? p.TransferReversed : null, DisputeStatus: p.DisputeStatus,
        DisputedAmount: p.DisputedAmount, RequiresReconciliation: p.RequiresReconciliation ||
            (p.Type == PaymentType.MonthlyRent && RentSchedule.BillingPeriod(p) == null)
    );

    private static TenantPaymentMethodDto MapPaymentMethodToDto(TenantPaymentMethod m) => new(
        m.Id, m.Type, m.DisplayName, m.StripePaymentMethodId,
        m.CardBrand, m.CardLast4, m.CardExpMonth, m.CardExpYear, m.IsDefault
    );

    #endregion
}
