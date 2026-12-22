using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TrustRent.Api.Services;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Modules.Leasing.Storage;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Endpoints;

public static partial class LeaseEndpoints
{
    private record DashboardStep(string Actor, string Code, string Task, bool Mine = false);
    private record DashboardFees(decimal? Activation, bool Activated, decimal Collection,
        decimal? AvailableDiscount, decimal? ActivationDue);

    private static async Task<IResult> DashboardAsync(string role, LeasingDbContext db, ClaimsPrincipal user,
        HttpResponse response, [FromServices] ICatalogAccessService catalog, [FromServices] IArrearsService arrears,
        IConfiguration configuration, CancellationToken ct, [FromServices] IDeliveryGate? gate = null, [FromQuery] Guid? applicationId = null)
    {
        response.Headers.CacheControl = "private, no-store";
        if (!TryGetUserId(user, out var actor)) return Results.Unauthorized();
        if (role is not ("landlord" or "tenant")) return Results.BadRequest();
        var owner = role == "landlord";
        var today = LeaseDecisionPolicy.Today;
        var leases = await db.Leases.AsNoTracking().Where(l =>
                (!applicationId.HasValue || l.ApplicationId == applicationId) &&
                (owner ? l.LandlordId == actor : l.TenantId == actor || l.CoTenantId == actor) &&
                l.Status != LeaseStatus.TerminatedEarly && l.Status != LeaseStatus.Expired &&
                l.Status != LeaseStatus.Cancelled && l.Status != LeaseStatus.ManagementEnded && l.ManagementEndedAt == null)
            .Include(l => l.Disputes).Include(l => l.Signatures).Include(l => l.TermAcceptances)
            .Include(l => l.History.Where(h => h.Action == "LeaseInitiated" || h.Action == "StartDateCounterProposed"))
            .AsSplitQuery().OrderByDescending(l => l.CreatedAt).ToListAsync(ct);
        if (leases.Count == 0) return Results.Ok(Array.Empty<object>());
        var ids = leases.Select(l => l.Id).ToArray();
        var charges = (await db.Payments.AsNoTracking().Where(p => ids.Contains(p.LeaseId) &&
            (p.Type == PaymentType.MonthlyRent || p.Type == PaymentType.InitialPayment)).ToListAsync(ct)).ToLookup(p => p.LeaseId);
        var changes = (await db.RentIncreaseRequests.AsNoTracking().Where(x => ids.Contains(x.LeaseId))
            .ToListAsync(ct)).ToLookup(x => x.LeaseId);
        var renewals = (await db.LeaseRenewalNotifications.AsNoTracking().Where(x => ids.Contains(x.LeaseId) && !x.Processed)
            .OrderByDescending(x => x.NotifiedAt).ToListAsync(ct)).ToLookup(x => x.LeaseId);
        var terminations = (await db.LeaseTerminationRequests.AsNoTracking().Where(x => ids.Contains(x.LeaseId) &&
            (x.Status == "Pending" || x.Status == "NeedsReview")).ToListAsync(ct)).ToLookup(x => x.LeaseId);
        var agreements = await db.MutualExits.AsNoTracking().Where(x => ids.Contains(x.LeaseId) && x.ClosedAt == null)
            .ToDictionaryAsync(x => x.LeaseId, ct);
        var cards = new List<object>();
        foreach (var lease in leases)
        {
            var id = lease.Id;
            var active = lease.Status == LeaseStatus.Active;
            var payments = charges[id].ToArray();
            var increases = changes[id].ToArray();
            var initial = payments.Where(p => p.Type == PaymentType.InitialPayment && p.Status != PaymentStatus.Failed).ToArray();
            var received = initial.Length == 1 && initial[0].Status == PaymentStatus.Succeeded &&
                !initial[0].RequiresReconciliation && initial[0].DisputedAmount == 0 && initial[0].DisputeDebits == 0 &&
                initial[0].RefundedAmount == 0 && initial[0].Currency == "eur" && initial[0].TenantId == lease.TenantId &&
                (!initial[0].AmountReceived.HasValue || initial[0].AmountReceived == initial[0].Amount);
            var pending = lease.Status == LeaseStatus.AwaitingPayment;
            var ledger = active ? arrears.ComputeLedger(lease, payments, today, increases) : null;
            Guid? payer = owner ? null : actor;
            var checking = ledger?.ReviewingFor(payer) == true || (pending && initial.Length != 0) || active && !received;
            decimal? due = ledger?.OutstandingFor(payer);
            if (pending && initial.Length == 0 && (owner || actor == lease.TenantId))
                due = lease.MonthlyRent * (1 + lease.AdvanceRentMonths) + (lease.Deposit ?? 0);
            var held = lease.Disputes.Any(d => d.ResolvedAt == null && d.HoldFrom != null);
            var nextDate = active && !held ? NextRent(lease, today) : null;
            var notices = new List<string>();
            var documents = new List<string>();
            var renewal = renewals[id].FirstOrDefault();
            var open = increases.Where(r => RentIncreasePolicy.Open.Contains(r.Status)).ToArray();
            var disputed = lease.Disputes.Any(d => d.ResolvedAt == null) || renewal?.DisputedAt != null ||
                terminations[id].Any(t => t.DisputedAt != null) || open.Any(i => i.Contested);
            var exit = agreements.GetValueOrDefault(id);
            if (renewal != null)
            {
                var choice = owner ? renewal.LandlordResponse : renewal.TenantResponse;
                var state = renewal.DisputedAt != null ? "contestada" : choice switch
                    { "Renew" => "renovação indicada", "Cancel" => "oposição indicada", _ => "sem resposta" };
                notices.Add($"Renovação · {state} · prazo {LeaseValidator.ResponseDeadline(renewal, owner):dd/MM/yyyy}");
            }
            foreach (var request in terminations[id])
            {
                var label = request.DisputedAt.HasValue ? "contestada" : request.Status == "Pending" ? "pendente" : "em análise";
                notices.Add($"Cessação {label} · data proposta {request.ProposedTerminationDate:dd/MM/yyyy}");
            }
            foreach (var change in open)
            {
                var state = change.Status switch { "AwaitingDelivery" => "por entregar", "Scheduled" => "agendada",
                    "Contested" => "contestada", "NeedsReview" => "em análise", _ => "pendente" };
                notices.Add($"Atualização de renda {state} · efeito previsto {change.EffectiveDate:dd/MM/yyyy}");
            }
            if (exit != null)
            {
                var state = exit.State switch { "Agreed" => "confirmada", "Signing" => "em assinatura",
                    "NeedsReview" => "em análise", _ => "proposta" };
                notices.Add($"Cessação por acordo {state} · último dia {exit.Through:dd/MM/yyyy}");
            }
            DashboardStep By(Guid? person, string code, string task) => person == null ? new("WeKaza", "status", "Conferir o estado do processo")
                : new(person == lease.LandlordId ? "Senhorio" : person == lease.TenantId ? "Inquilino" :
                    person == lease.CoTenantId ? "Coinquilino" : "Fiador", code, task, person == actor);
            var step = new DashboardStep("WeKaza", "status", "A atualizar o processo");
            if (lease.Status == LeaseStatus.Pending)
            {
                var proposed = lease.History.OrderByDescending(h => h.CreatedAt).FirstOrDefault()?.ActorId;
                step = By(proposed == lease.TenantId ? lease.LandlordId : lease.TenantId, "startDate", "Rever a data de início proposta");
            }
            else if (lease.Status == LeaseStatus.GeneratingContract) step = new("WeKaza", "generating", "Preparar a minuta");
            else if (pending)
                step = checking ? new("WeKaza", "initialReview", "Conferir o pagamento inicial") : By(lease.TenantId, "initialPayment", "Efetuar o pagamento inicial");
            else if (active)
            {
                step = new("WeKaza", nextDate != null ? "nextRent" : "idle", nextDate != null ? "Acompanhar a próxima cobrança" : "Sem ações pendentes");
                if (owner && lease.TaxDeclaredAt == null && !lease.TaxDocumentSubmitted)
                {
                    documents.Add("Comunicação inicial à AT por assinalar na WeKaza");
                    step = By(lease.LandlordId, "tax", "Rever o registo nas Finanças");
                }
                if (lease.ExtensionRequestedBy is Guid proposer)
                    step = By(proposer == lease.TenantId ? lease.LandlordId : lease.TenantId, "extension", "Rever a extensão proposta");
                if (renewal != null && (owner || actor == lease.TenantId) &&
                    (owner ? renewal.LandlordResponse : renewal.TenantResponse) == null)
                    step = new(owner ? "Senhorio" : "Inquilino", "renewal", "Rever o aviso de renovação", true);
                if (open.Any(x => x.Status == "AwaitingDelivery")) step = By(lease.LandlordId, "rentNotice", "Registar a entrega do aviso");
                if (checking) step = new("WeKaza", "reconciliation", "Conferir pagamentos");
                if (due > 0) step = owner ? new("Inquilinos", "rentBalance", "Rever rendas em aberto") : By(actor, "rentBalance", "Rever o saldo de rendas");
                if (exit?.State == "Pending")
                {
                    var waiting = exit.Parties.Where(x => !x.AcceptedAt.HasValue).OrderByDescending(x => x.UserId == actor);
                    step = By(waiting.FirstOrDefault()?.UserId, "exitProposal", "Rever a proposta de cessação");
                }
                if (exit?.State == "Signing")
                {
                    documents.Add("Acordo de cessação por assinar");
                    step = By(exit.Parties.FirstOrDefault(x => !x.SignedAt.HasValue)?.UserId, "exitSigning", "Assinar o acordo de cessação");
                }
                if (exit?.State == "NeedsReview" || terminations[id].Any(t => t.Status == "NeedsReview"))
                    step = new("Apoio", "exitReview", "Conferir a cessação");
                if (disputed) step = new("Partes", "dispute", "Rever a contestação");
            }
            else if (lease.Status != LeaseStatus.SignaturesVerified)
            {
                var requirement = gate is ApplicationDeliveryGate delivery
                    ? await delivery.DashboardRequirementAsync(lease.ApplicationId, id, actor, ct) : null;
                if (requirement != null)
                {
                    documents.Add("Certificado energético · entrega por confirmar");
                    step = requirement switch
                    {
                        "Share" => By(lease.LandlordId, "shareDocument", "Disponibilizar o certificado energético"),
                        "Confirm" => By(actor, "confirmDocument", "Confirmar a receção do certificado"),
                        "Wait" => new("Inquilinos", "confirmDocument", "Confirmar a receção do certificado"),
                        _ => new("Apoio", "documentReview", "Verificar a entrega de documentos")
                    };
                }
                else if (lease.Status == LeaseStatus.AwaitingServiceActivation)
                    step = By(lease.LandlordId, "serviceActivation", "Rever as condições e ativar a gestão");
                else if (lease.ContractType == "Informal")
                {
                    documents.Add("Condições de gestão por confirmar");
                    step = By(LeaseValidator.NextConfirmation(lease), "management", "Confirmar os dados da gestão");
                }
                else
                {
                    documents.Add("Contrato por assinar");
                    step = By(lease.Signatures.OrderBy(x => x.SequenceOrder).FirstOrDefault(x => !x.Signed)?.UserId,
                        "signing", "Assinar o contrato");
                }
            }

            DashboardFees? fees = null;
            if (owner)
            {
                var activated = ServicePricing.Activated(lease);
                var price = lease.RequiresServiceActivation && lease.Status != LeaseStatus.Pending;
                decimal? activationDue = null;
                if (lease.Status == LeaseStatus.AwaitingServiceActivation)
                {
                    var credits = await new ActivationLedger(db).AvailableAsync(lease, DateTime.UtcNow, false);
                    activationDue = Math.Max(0, ActivationLedger.Due(lease) -
                        (lease.ActivationCreditCents == 0 ? credits.Sum(c => c.Cents) : 0)) / 100m;
                }
                fees = new(price ? ServicePricing.Activation(lease) : null, activated,
                    configuration.GetValue("Stripe:PlatformFeePerMonth", 3000) / 100m,
                    activated ? (await ServicePricing.BalanceAsync(db, lease)).Available : null, activationDue);
            }
            cards.Add(new
            {
                id, lease.ApplicationId, lease.PropertyId, Title = (await catalog.GetPropertyContextAsync(lease.PropertyId))?.Title,
                Active = active, Official = lease.ContractType == "Official", Next = step,
                Target = !active ? "application" : step.Code is "rentBalance" or "reconciliation" or "nextRent"
                    ? "payments" : owner ? "lease" : "contract",
                Start = DateOnly.FromDateTime(lease.StartDate),
                End = lease.MutualThrough ?? (lease.IsOpenEnded ? (DateOnly?)null : DateOnly.FromDateTime(lease.EndDate)),
                LastDay = lease.MutualThrough.HasValue, lease.MonthlyRent, NextRent = nextDate, Initial = pending, PrimaryPayer = actor == lease.TenantId,
                Due = due, Checking = checking, Held = held, Deposit = received ? initial[0].DepositAmount : active ? null : lease.Deposit,
                DepositReceived = received, Fees = fees, Documents = documents, Notices = notices, Disputed = disputed
            });
        }
        return Results.Ok(cards);
    }

    private static DateOnly? NextRent(Lease lease, DateTime today)
    {
        var month = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        if (lease.StartDate.Date > today) month = lease.StartDate.Date.AddDays(1 - lease.StartDate.Day);
        for (var i = 0; i <= lease.AdvanceRentMonths + 2 && month < lease.EndDate; i++, month = month.AddMonths(1))
        {
            var date = RentSchedule.DueDate(lease, month);
            if (date > today && RentSchedule.IsBillable(lease, month) && !RentDisputePolicy.Held(lease, date))
                return DateOnly.FromDateTime(date);
        }
        return null;
    }
}
