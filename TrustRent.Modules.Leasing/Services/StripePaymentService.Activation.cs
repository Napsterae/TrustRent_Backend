using Microsoft.EntityFrameworkCore;
using Stripe;
using System.Text.Json;
using TrustRent.Modules.Leasing.Jobs;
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

    private async Task<ServicePricingDto> OfferAsync(Lease lease)
    {
        var credits = await new ActivationLedger(_db).AvailableAsync(lease, DateTime.UtcNow, false);
        var reference = ActivationLedger.Reference(credits);
        var plan = ServicePricing.Tiered(lease) ? ServicePricing.Preview(lease) : null;
        var fee = lease.RequiresServiceActivation ? ServicePricing.Activation(lease) : 0;
        var version = lease.ServiceTermsVersion ?? ServicePricing.VersionFor(lease);
        var credit = Math.Min(fee, credits.Sum(c => c.Cents) / 100m);
        var due = fee - credit;
        var adjustment = credit > 0 ? FormattableString.Invariant(
            $"\n\nCrédito aplicado {credit:F2} EUR. A pagar agora {due:F2} EUR. Reembolso do excedente {credits.Sum(c => c.Cents) / 100m - credit:F2} EUR. Referência {reference}.") : "";
        var terms = (ServicePricing.TermsFor(lease) + ActivationLedger.Conditions(lease) + adjustment + "\n\n" + ServicePricing.WithdrawalTerms).ReplaceLineEndings("\n");
        const string consent = "Li e aceito as condições e os preços do serviço de gestão da WeKaza.";
        var start = "Peço expressamente que a gestão comece " +
            (due == 0 ? "após a confirmação" : "após o pagamento") +
            ", antes de terminar o prazo de livre resolução. Compreendo que posso ter de pagar a parte do serviço já prestada.";
        var text = string.Join("\n\n", version, terms, consent, start);
        return new(version, fee, _platformFeePerMonth / 100m, lease.RequiresServiceActivation ? ServicePricing.Discount : 0,
            0, 0, 0, null, null, lease.RequiresServiceActivation ? terms : "", consent, null, plan?.TotalFees,
            plan?.TotalDiscount, lease.IsOpenEnded ? null : plan?.RegularMonths, start, text, ManagementDocument.Digest(text),
            CreditApplied: credit, AmountDue: due, CreditReference: reference);
    }

    public Task DecideCreditAsync(Guid creditId, Guid actor, bool refund) =>
        new ActivationLedger(_db).ChooseAsync(creditId, actor, refund, DateTime.UtcNow);

    public async Task<ServicePricingDto> GetServicePricingAsync(Guid leaseId, Guid actor)
    {
        var lease = await LandlordLeaseAsync(leaseId, actor);
        var docs = await _db.ManagementDocuments.AsNoTracking().Where(d => d.LeaseId == leaseId && d.LandlordId == actor).ToListAsync();
        var accepted = docs.SingleOrDefault(d => d.Kind == ManagementDocument.Acceptance);
        var withdrawn = docs.SingleOrDefault(d => d.Kind == ManagementDocument.Withdrawal);
        var quote = accepted?.QuoteJson == null ? await OfferAsync(lease) : JsonSerializer.Deserialize<ServicePricingDto>(accepted.QuoteJson)!;
        var balance = await ServicePricing.BalanceAsync(_db, lease);
        var closed = lease.ManagementEndedAt.HasValue || lease.Status is LeaseStatus.TerminatedEarly or LeaseStatus.Expired or LeaseStatus.Cancelled;
        var owner = _userService == null ? null : await _userService.GetProfileAsync(actor);
        var credits = await _db.ActivationCredits.AsNoTracking().Where(c => c.LandlordId == actor &&
            c.PropertyId == lease.PropertyId && (c.LeaseId == leaseId || c.SourceLeaseId == leaseId ||
                (lease.Status == LeaseStatus.AwaitingServiceActivation &&
                    (c.State == CreditState.Choice || c.State == CreditState.Available || c.ReservedFor == leaseId))))
            .OrderBy(c => c.ExpiresAt).ToListAsync();
        var setupPending = lease.Status == LeaseStatus.AwaitingServiceActivation && !lease.ServicePaidAt.HasValue;
        var app = setupPending && _catalogAccess != null ? await _catalogAccess.GetApplicationContextAsync(lease.ApplicationId) : null;
        return quote with
        {
            PayoutReady = setupPending ? await PropertySetup.ReadyAsync(_stripeAccountService, actor, lease.PropertyId) : null,
            OwnershipIssue = app == null ? null : PropertySetup.Issue(await PropertySetup.PolicyAsync(_db), app),
            Credits = credits.Select(c => new ActivationCreditDto(c.Id, c.Cents / 100m, c.State.ToString(), c.ExpiresAt)).ToList(),
            Used = balance.Used, Reserved = balance.Reserved, Available = closed ? 0 : balance.Available,
            UnusedAtClosure = closed && credits.Count == 0 ? balance.Available : 0,
            PaidAt = lease.ServicePaidAt, EndedAt = lease.ManagementEndedAt, AcceptedAt = lease.ServiceAcceptedAt,
            Acceptance = accepted?.Receipt(), Withdrawal = withdrawn?.Receipt(),
            AccountName = owner?.Name, AccountEmail = owner?.Email,
            PaymentStarted = lease.ServiceIntentId != null, GuaranteeLimit = lease.GuaranteeLimit, GuaranteeThrough = lease.GuaranteeThrough
        };
    }

    public async Task<PaymentClientSecretDto> BeginActivationAsync(Guid leaseId, Guid actor, string termsVersion, string offerHash,
        decimal? guaranteeLimit = null, DateOnly? guaranteeThrough = null)
    {
        var lease = await LandlordLeaseAsync(leaseId, actor);
        var document = await _db.ManagementDocuments.FindAsync(leaseId, ManagementDocument.Acceptance);
        var quote = document?.QuoteJson == null ? await OfferAsync(lease) : JsonSerializer.Deserialize<ServicePricingDto>(document.QuoteJson)!;
        if (quote.SetupFee != ServicePricing.Activation(lease) || quote.Version != termsVersion ||
            !lease.RequiresServiceActivation || lease.Status != LeaseStatus.AwaitingServiceActivation ||
            lease.ServicePaidAt != null || termsVersion != ServicePricing.VersionFor(lease) ||
            quote.OfferHash != offerHash || _platformFeePerMonth != ServicePricing.StandardFee * 100)
            throw new InvalidOperationException("Atualiza a candidatura e confirma as condições em vigor.");
        ContractParticipants.CheckLimit(lease, guaranteeLimit, guaranteeThrough);
        var catalog = _catalogAccess ?? throw new InvalidOperationException("Serviço indisponível.");
        var application = await catalog.GetApplicationContextAsync(lease.ApplicationId)
            ?? throw new KeyNotFoundException("Candidatura não encontrada.");
        if (application.Status != (int)ApplicationStatus.LeaseStartDateConfirmed ||
            application.Id != lease.ApplicationId || application.PropertyId != lease.PropertyId ||
            application.LandlordId != actor || application.TenantId != lease.TenantId ||
            application.ReservedTenantId != lease.TenantId ||
            (application.SelectedLeaseId.HasValue && application.SelectedLeaseId != lease.Id) ||
            await _db.Leases.AnyAsync(other => other.PropertyId == lease.PropertyId && other.Id != lease.Id &&
                other.Status != LeaseStatus.Cancelled && other.Status != LeaseStatus.Expired &&
                other.Status != LeaseStatus.TerminatedEarly && other.Status != LeaseStatus.ManagementEnded))
            throw new InvalidOperationException("Confirma a candidatura selecionada e a data de início antes de ativar a gestão.");
        LeaseValidator.ValidateDeclaration(lease, application);
        LeaseValidator.ValidateEnergyCertificate(application.EnergyCertificateNumber, application.EnergyClass,
            application.EnergyCertificateExpiryDate);
        if (lease.ContractType == "Official")
        {
            var users = _userService ?? throw new InvalidOperationException("Serviço indisponível.");
            var landlord = await users.GetProfileAsync(lease.LandlordId);
            var tenant = await users.GetProfileAsync(lease.TenantId);
            LeaseValidator.ValidateContractDetails(lease, application, landlord, tenant);
            await ContractParticipants.ResolveAsync(lease, application, users);
        }

        if (PropertySetup.Issue(await PropertySetup.PolicyAsync(_db), application) is { } issue)
            throw new InvalidOperationException(issue);
        if (!await PropertySetup.ReadyAsync(_stripeAccountService, actor, lease.PropertyId))
            throw new InvalidOperationException("Configura uma conta de recebimento ativa antes de pagar a ativação.");

        // No service acceptance, payment secret (including a retry) or free activation before delivery.
        if (_delivery != null) await _delivery.RequireBeforeActivationAsync(lease.ApplicationId, lease.Id);

        if (document == null)
        {
            var now = DateTime.UtcNow;
            if (quote.SetupFee > 0 && await _db.ActivationCredits.AnyAsync(c => c.LandlordId == actor &&
                c.PropertyId == lease.PropertyId && c.State == CreditState.Choice && c.ExpiresAt > now))
                throw new InvalidOperationException("Escolhe o destino da taxa anterior antes de continuar.");
            await new ActivationLedger(_db).ReserveAsync(lease, quote, now);
            lease.GuaranteeLimit = guaranteeLimit;
            lease.GuaranteeThrough = guaranteeThrough;
            document = ManagementDocument.Record(lease, now, quote);
            _db.ManagementDocuments.Add(document);
            lease.ServiceTermsVersion = termsVersion;
            lease.ServiceAcceptedAt = now;
            lease.BillingVersion = Guid.NewGuid();
            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException)
            {
                if (!await _db.ManagementDocuments.AsNoTracking().AnyAsync(d => d.LeaseId == leaseId && d.Kind == ManagementDocument.Acceptance)) throw;
                throw new InvalidOperationException("Aceitação já registada. Atualiza a candidatura para continuar.");
            }
        }
        else if (document.LandlordId != actor || document.QuoteJson == null)
            throw new InvalidOperationException("As condições não correspondem à aceitação registada.");

        // Do not release a payment secret or start free management before sending the durable copy.
        if (_userService == null || _emailService == null ||
            !await ManagementEmailJob.DispatchAsync(_db, document, _userService, _emailService, _logger))
            throw new InvalidOperationException("Condições guardadas. O envio por email está pendente. Volta a tentar dentro de alguns minutos.");

        await _db.Entry(lease).ReloadAsync();
        if (lease.Status != LeaseStatus.AwaitingServiceActivation)
            throw new InvalidOperationException("A ativação já não está pendente.");
        // An upload or expiry during email delivery invalidates the earlier check.
        if (_delivery != null) await _delivery.RequireBeforeActivationAsync(lease.ApplicationId, lease.Id);
        var reserved = await new ActivationLedger(_db).ReservedAsync(lease, DateTime.UtcNow);
        foreach (var sourceId in reserved.Select(c => c.SourceLeaseId).Distinct())
        {
            var source = await _db.Leases.AsNoTracking().SingleAsync(l => l.Id == sourceId);
            var refunded = await _db.ActivationCredits.Where(c => c.SourceLeaseId == sourceId &&
                c.State == CreditState.Refunded).SumAsync(c => c.Cents);
            if (source.LandlordId != actor || source.PropertyId != lease.PropertyId || _activationRefunds == null ||
                await _db.ManagementDocuments.AnyAsync(d => d.LeaseId == sourceId && d.Kind == ManagementDocument.Withdrawal) ||
                !await _activationRefunds.IsFundedAsync(source, refunded))
                throw new InvalidOperationException("O crédito precisa de verificação pelo apoio antes da ativação.");
        }
        var due = ActivationLedger.Due(lease);
        if (due < 0 || due != (quote.AmountDue ?? quote.SetupFee) * 100)
            throw new InvalidOperationException("O valor da ativação mudou. Atualiza a candidatura.");
        if (due == 0)
        {
            var service = _leaseService ?? throw new InvalidOperationException("Serviço indisponível.");
            await service.CompleteServiceActivationAsync(lease.Id, null);
            return new("", lease.Id, 0, "eur", "activated");
        }

        var intent = lease.ServiceIntentId == null
            ? await StripeCreatePaymentIntentAsync(new PaymentIntentCreateOptions
            {
                Amount = due, Currency = "eur",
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
            lease.BillingVersion = Guid.NewGuid();
            await _db.SaveChangesAsync();
        }

        return new(intent.ClientSecret, lease.Id, due / 100m, "eur", intent.Status, document.Receipt());
    }

    public async Task CancelWithdrawnActivationAsync(Guid leaseId)
    {
        var lease = await _db.Leases.SingleAsync(l => l.Id == leaseId);
        if (lease.ServiceIntentId == null || lease.ServicePaidAt.HasValue ||
            !await _db.ManagementDocuments.AnyAsync(d => d.LeaseId == leaseId && d.Kind == ManagementDocument.Withdrawal)) return;
        var intent = await StripeGetPaymentIntentAsync(lease.ServiceIntentId);
        if (intent.Status == "succeeded") await ConfirmActivationAsync(leaseId, lease.LandlordId);
        else if (intent.Status != "canceled") await new PaymentIntentService().CancelAsync(intent.Id);
    }

    public async Task<bool> ConfirmActivationAsync(Guid leaseId, Guid actor)
    {
        var lease = await LandlordLeaseAsync(leaseId, actor);
        if (ServicePricing.Activated(lease)) return lease.Status is not (LeaseStatus.ManagementEnded or LeaseStatus.Cancelled);
        if (lease.ServiceIntentId == null) throw new InvalidOperationException("Falta iniciar o pagamento.");
        var intent = await StripeGetPaymentIntentAsync(lease.ServiceIntentId);
        if (intent.Status != "succeeded") return false;
        if (intent.Id != lease.ServiceIntentId || intent.AmountReceived != ActivationLedger.Due(lease) ||
            intent.Currency != "eur" || intent.Metadata?.GetValueOrDefault("type") != "management_activation" ||
            intent.Metadata.GetValueOrDefault("lease_id") != lease.Id.ToString() ||
            intent.Metadata.GetValueOrDefault("landlord_id") != actor.ToString() ||
            intent.Metadata.GetValueOrDefault("terms") != ServicePricing.VersionFor(lease))
            throw new InvalidOperationException("Os dados da ativação não correspondem à candidatura.");

        var withdrawal = await _db.ManagementDocuments.FindAsync(leaseId, ManagementDocument.Withdrawal);
        if (withdrawal != null)
        {
            // A payment racing with withdrawal needs reconciliation, never reactivation.
            lease.ServicePaidAt = DateTime.UtcNow;
            lease.BillingVersion = Guid.NewGuid();
            withdrawal.ReviewedAt = null;
            withdrawal.ReviewedBy = null;
            withdrawal.ReviewReference = null;
            await _db.SaveChangesAsync();
            return false;
        }
        var service = _leaseService ?? throw new InvalidOperationException("Serviço indisponível.");
        try { await service.CompleteServiceActivationAsync(lease.Id, intent.Id); }
        catch (DbUpdateConcurrencyException)
        {
            if (!await _db.Leases.AsNoTracking().AnyAsync(l => l.Id == leaseId && l.ServicePaidAt != null)) throw;
        }
        return true;
    }
}
