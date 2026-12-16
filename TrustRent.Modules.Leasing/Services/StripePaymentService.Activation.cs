using Microsoft.EntityFrameworkCore;
using Stripe;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public partial class StripePaymentService
{
    private readonly ILeaseService? _leaseService;

    private async Task<Lease> LandlordLeaseAsync(Guid id, Guid actor)
    {
        var lease = await _db.Leases.SingleOrDefaultAsync(l => l.Id == id)
            ?? throw new KeyNotFoundException("Arrendamento não encontrado.");
        if (actor != lease.LandlordId) throw new UnauthorizedAccessException();
        return lease;
    }

    public async Task<ServicePricingDto> GetServicePricingAsync(Guid leaseId, Guid actor)
    {
        var lease = await LandlordLeaseAsync(leaseId, actor);
        var balance = await ServicePricing.BalanceAsync(_db, lease);
        var plan = ServicePricing.Tiered(lease) ? ServicePricing.Preview(lease) : null;
        return new(lease.ServiceTermsVersion ?? ServicePricing.VersionFor(lease), lease.RequiresServiceActivation ? ServicePricing.Activation(lease) : 0,
            _platformFeePerMonth / 100m, lease.RequiresServiceActivation ? ServicePricing.Discount : 0,
            balance.Used, balance.Reserved, balance.Available, lease.ServicePaidAt, lease.ManagementEndedAt,
            lease.RequiresServiceActivation ? ServicePricing.TermsFor(lease) : "",
            lease.RequiresServiceActivation ? (ServicePricing.Activation(lease) == 0 ? ServicePricing.FreeConsent : ServicePricing.Consent) : "", lease.ServiceAcceptedAt,
            plan?.TotalFees, plan?.TotalDiscount, lease.IsOpenEnded ? null : plan?.RegularMonths);
    }

    public async Task<PaymentClientSecretDto> BeginActivationAsync(Guid leaseId, Guid actor, string termsVersion)
    {
        var lease = await LandlordLeaseAsync(leaseId, actor);
        if (!lease.RequiresServiceActivation || lease.Status != LeaseStatus.AwaitingServiceActivation ||
            lease.ServicePaidAt != null || termsVersion != ServicePricing.VersionFor(lease) ||
            _platformFeePerMonth != ServicePricing.StandardFee * 100)
            throw new InvalidOperationException("Confirma os preços e o estado da candidatura.");
        var catalog = _catalogAccess ?? throw new InvalidOperationException("Serviço indisponível.");
        var application = await catalog.GetApplicationContextAsync(lease.ApplicationId)
            ?? throw new KeyNotFoundException("Candidatura não encontrada.");
        LeaseValidator.ValidateDeclaration(lease, application);
        LeaseValidator.ValidateEnergyCertificate(application.EnergyCertificateNumber, application.EnergyClass,
            application.EnergyCertificateExpiryDate);
        if (lease.ContractType == "Official")
        {
            var users = _userService ?? throw new InvalidOperationException("Serviço indisponível.");
            var landlord = await users.GetProfileAsync(lease.LandlordId);
            var tenant = await users.GetProfileAsync(lease.TenantId);
            LeaseValidator.ValidateContractDetails(lease, application, landlord, tenant);
        }

        var account = await _stripeAccountService.GetAccountForPropertyAsync(lease.PropertyId);
        if (account == null || account.UserId != actor || !account.ChargesEnabled || !account.PayoutsEnabled)
            account = await _stripeAccountService.GetDefaultAccountAsync(actor);
        if (account == null || account.UserId != actor || !account.ChargesEnabled || !account.PayoutsEnabled)
            throw new InvalidOperationException("Configura uma conta de recebimento ativa antes de pagar a ativação.");

        if (ServicePricing.Activation(lease) == 0)
        {
            var service = _leaseService ?? throw new InvalidOperationException("Serviço indisponível.");
            lease.ServiceTermsVersion = termsVersion;
            lease.ServiceAcceptedAt = DateTime.UtcNow;
            lease.BillingVersion = Guid.NewGuid();
            // The same scoped context persists consent and transition atomically. No Stripe charge.
            await service.CompleteServiceActivationAsync(lease.Id, null);
            return new("", lease.Id, 0, "eur", "activated");
        }

        var intent = lease.ServiceIntentId == null
            ? await StripeCreatePaymentIntentAsync(new PaymentIntentCreateOptions
            {
                Amount = (long)(ServicePricing.Activation(lease) * 100), Currency = "eur",
                Description = "WeKaza · Ativação da gestão do arrendamento",
                AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true, AllowRedirects = "never" },
                Metadata = new Dictionary<string, string>
                {
                    ["type"] = "management_activation", ["lease_id"] = lease.Id.ToString(),
                    ["landlord_id"] = actor.ToString(), ["terms"] = ServicePricing.VersionFor(lease)
                }
            }, new RequestOptions { IdempotencyKey = $"management_{leaseId}_{ServicePricing.VersionFor(lease)}" })
            : await StripeGetPaymentIntentAsync(lease.ServiceIntentId);
        if (lease.ServiceIntentId == null)
        {
            lease.ServiceIntentId = intent.Id;
            lease.ServiceTermsVersion = termsVersion;
            lease.ServiceAcceptedAt = DateTime.UtcNow;
            lease.BillingVersion = Guid.NewGuid();
            await _db.SaveChangesAsync();
        }

        return new(intent.ClientSecret, lease.Id, ServicePricing.Activation(lease), "eur", intent.Status);
    }

    public async Task<bool> ConfirmActivationAsync(Guid leaseId, Guid actor)
    {
        var lease = await LandlordLeaseAsync(leaseId, actor);
        if (ServicePricing.Activated(lease)) return true;
        if (lease.ServiceIntentId == null) throw new InvalidOperationException("Falta iniciar o pagamento.");
        var intent = await StripeGetPaymentIntentAsync(lease.ServiceIntentId);
        if (intent.Status != "succeeded") return false;
        if (intent.Id != lease.ServiceIntentId || intent.AmountReceived != ServicePricing.Activation(lease) * 100 ||
            intent.Currency != "eur" || intent.Metadata?.GetValueOrDefault("type") != "management_activation" ||
            intent.Metadata.GetValueOrDefault("lease_id") != lease.Id.ToString() ||
            intent.Metadata.GetValueOrDefault("landlord_id") != actor.ToString() ||
            intent.Metadata.GetValueOrDefault("terms") != ServicePricing.VersionFor(lease))
            throw new InvalidOperationException("Os dados da ativação não correspondem à candidatura.");

        var service = _leaseService ?? throw new InvalidOperationException("Serviço indisponível.");
        try { await service.CompleteServiceActivationAsync(lease.Id, intent.Id); }
        catch (DbUpdateConcurrencyException)
        {
            if (!await _db.Leases.AsNoTracking().AnyAsync(l => l.Id == leaseId && l.ServicePaidAt != null)) throw;
        }
        return true;
    }
}
