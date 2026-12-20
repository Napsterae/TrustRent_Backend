using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

// Changes are committed with the lease and its billing concurrency token.
public sealed class ActivationLedger(LeasingDbContext db)
{
    public static int Gross(Lease lease) => checked((int)(ServicePricing.Activation(lease) * 100));
    public static int Due(Lease lease) => Gross(lease) - lease.ActivationCreditCents;
    private static readonly TimeZoneInfo Lisbon = TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon");
    private static DateTime Deadline(DateTime utc, int days)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, Lisbon).AddDays(days);
        if (Lisbon.IsInvalidTime(local)) local = local.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, Lisbon);
    }

    public static string Conditions(Lease lease)
    {
        if (lease.ActivationMode == null) return "";
        static string Describe(string mode, int days)
        {
            if (mode == "Refund") return "pedimos automaticamente o reembolso pelo meio de pagamento original.";
            var action = mode == "Ask" ? "escolhes entre reembolso e crédito." :
                "guardamos o valor como crédito. Podes pedir o reembolso enquanto estiver disponível.";
            return $"{action} Sem nova ativação pelo mesmo senhorio e para o mesmo imóvel até {days} dias após o cancelamento, pedimos o reembolso automático, mesmo sem resposta.";
        }
        var other = Describe(lease.ActivationMode, lease.CreditDays!.Value);
        var owner = Describe(lease.LandlordActivationMode ?? lease.ActivationMode, lease.LandlordCreditDays ?? lease.CreditDays.Value);
        return "\n\nCancelamento antes de concluída a assinatura ou a confirmação de todos os intervenientes. " +
            (owner == other ? "Se qualquer das partes desistir, " + owner :
                "Se o senhorio desistir, " + owner + "\nSe outro interveniente desistir, " + other) +
            " O crédito é usado na ativação da nova gestão. Mantém o prazo original se o novo processo também falhar. " +
            "Reembolsamos o excedente e só cobramos a diferença em falta. Assinaturas por esclarecer, litígios e pagamentos em análise exigem verificação. Mantêm-se os direitos legais aplicáveis.";
    }

    private IQueryable<ActivationCredit> For(Lease lease) => db.ActivationCredits.Where(c =>
        c.PropertyId == lease.PropertyId && c.LandlordId == lease.LandlordId);

    public async Task<List<ActivationCredit>> AvailableAsync(Lease lease, DateTime now, bool tracking)
    {
        if (lease.ActivationMode == null || lease.Status != LeaseStatus.AwaitingServiceActivation || Gross(lease) == 0) return [];
        var query = For(lease).Where(c => c.State == CreditState.Available && c.ExpiresAt > now)
            .OrderBy(c => c.ExpiresAt).ThenBy(c => c.Id);
        return await (tracking ? query : query.AsNoTracking()).ToListAsync();
    }

    public static string? Reference(List<ActivationCredit> rows) => rows.Count == 0 ? null :
        ManagementDocument.Digest(string.Join("/", rows.Select(c => $"{c.Id:N}-{c.Version:N}-{c.Cents}")));

    public async Task ReserveAsync(Lease lease, ServicePricingDto quote, DateTime now)
    {
        var credits = await AvailableAsync(lease, now, true);
        var use = Math.Min(Gross(lease), credits.Sum(c => c.Cents));
        if (Reference(credits) != quote.CreditReference || use != quote.CreditApplied * 100)
            throw new InvalidOperationException("O crédito mudou. Atualiza as condições antes de continuar.");
        foreach (var row in credits)
        {
            row.ReservedFor = lease.Id;
            row.Move(CreditState.Reserved, now);
        }
        lease.ActivationCreditCents = use;
    }

    public async Task<List<ActivationCredit>> ReservedAsync(Lease lease, DateTime now)
    {
        if (lease.ActivationCreditCents == 0) return [];
        var rows = await For(lease).Where(c => c.ReservedFor == lease.Id && c.State == CreditState.Reserved)
            .OrderBy(c => c.ExpiresAt).ThenBy(c => c.Id).ToListAsync();
        if (rows.Any(c => c.ExpiresAt <= now) || lease.ActivationCreditCents != Math.Min(Gross(lease), rows.Sum(c => c.Cents)))
            throw new InvalidOperationException("O crédito expirou ou mudou. Atualiza a candidatura antes de continuar.");
        return rows;
    }

    public async Task ApplyAsync(Lease lease, DateTime now)
    {
        var use = lease.ActivationCreditCents;
        foreach (var row in await ReservedAsync(lease, now))
        {
            row.ReservedFor = null;
            if (use == 0)
            {
                row.Move(CreditState.RefundPending, now);
                continue;
            }
            if (row.Cents > use)
            {
                db.ActivationCredits.Add(new ActivationCredit {
                    SourceLeaseId = row.SourceLeaseId, LeaseId = row.LeaseId,
                    LandlordId = row.LandlordId, PropertyId = row.PropertyId, Cents = row.Cents - use,
                    CreatedAt = row.CreatedAt, ExpiresAt = row.ExpiresAt, UpdatedAt = now, State = CreditState.RefundPending
                });
                row.Cents = use;
            }
            use -= row.Cents;
            row.LeaseId = lease.Id;
            row.Move(CreditState.Applied, now);
        }
    }

    public async Task ReleaseAsync(Lease lease, DateTime now, Guid? actor = null)
    {
        if (lease.ActivationMode == null) return;
        var rows = await For(lease).Where(c => (c.State == CreditState.Applied && c.LeaseId == lease.Id) ||
            (c.State == CreditState.Reserved && c.ReservedFor == lease.Id)).ToListAsync();
        if (lease.ServicePaidAt == null)
        {
            foreach (var row in rows.Where(c => c.State == CreditState.Reserved))
            {
                row.ReservedFor = null;
                row.Move(row.ExpiresAt <= now ? CreditState.RefundPending : CreditState.Available, now);
            }
            return;
        }
        var landlord = actor == lease.LandlordId;
        var mode = landlord ? lease.LandlordActivationMode ?? lease.ActivationMode : lease.ActivationMode;
        var days = landlord ? lease.LandlordCreditDays ?? lease.CreditDays : lease.CreditDays;
        if (days is not (>= 1 and <= 90) || mode is not ("Credit" or "Ask" or "Refund") ||
            rows.Sum(c => c.Cents) != lease.ActivationCreditCents || Due(lease) < 0 ||
            (Due(lease) > 0 && string.IsNullOrWhiteSpace(lease.ServiceIntentId)) ||
            await db.ActivationCredits.AnyAsync(c => c.SourceLeaseId == lease.Id))
            throw new InvalidOperationException("É necessária a revisão da ativação pelo apoio.");

        var review = await db.Payments.AnyAsync(p => p.LeaseId == lease.Id) ||
            await db.LeaseDisputes.AnyAsync(d => d.LeaseId == lease.Id && d.ResolvedAt == null) ||
            await db.ManagementDocuments.AnyAsync(d => d.LeaseId == lease.Id && d.Kind == ManagementDocument.Withdrawal);
        if (Due(lease) > 0)
        {
            var paid = new ActivationCredit
            {
                SourceLeaseId = lease.Id, LeaseId = lease.Id, PropertyId = lease.PropertyId,
                LandlordId = lease.LandlordId, Cents = Due(lease), CreatedAt = now,
                ExpiresAt = Deadline(now, days.Value)
            };
            rows.Add(paid);
            db.ActivationCredits.Add(paid);
        }
        foreach (var row in rows)
        {
            row.ReservedFor = null;
            if (review) row.Move(CreditState.Review, now, "Settlement");
            else if (row.ExpiresAt <= now || mode == "Refund") row.Move(CreditState.RefundPending, now);
            else row.Move(mode == "Ask" ? CreditState.Choice : CreditState.Available, now);
        }
    }

    public async Task ChooseAsync(Guid id, Guid owner, bool refund, DateTime now)
    {
        var row = await db.ActivationCredits.SingleOrDefaultAsync(c => c.Id == id && c.LandlordId == owner)
            ?? throw new KeyNotFoundException();
        if (row.State != CreditState.Choice && !(refund && row.State == CreditState.Available))
            throw new InvalidOperationException("O estado do crédito mudou. Atualiza a página.");
        row.Move(refund || now >= row.ExpiresAt ? CreditState.RefundPending : CreditState.Available, now);
        db.LeaseHistories.Add(new LeaseHistory
        {
            LeaseId = row.LeaseId, ActorId = owner, Action = "ActivationCreditDecision",
            Message = row.State == CreditState.RefundPending ? "Reembolso da ativação pedido." : "Crédito da ativação guardado."
        });
        await db.SaveChangesAsync();
    }
}
