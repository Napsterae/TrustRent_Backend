using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class ServicePricing
{
    public const string Version = "management-60-5-v1";
    public const decimal SetupFee = 60m;
    public const decimal StandardFee = 30m;
    public const decimal Discount = 5m;

    // Keep published versions immutable so a landlord can keep a copy of the accepted terms.
    public const string Conditions = """
        A ativação da gestão custa 60 € por arrendamento, com ou sem minuta. Inclui a preparação dos registos de gestão, pagamentos, documentos e avisos. Escolhes o inquilino e confirmas as condições. A WeKaza não garante o pagamento da renda.

        A taxa normal é de 30 € por mês de renda recebido na WeKaza. O pagamento inicial e as rendas antecipadas têm a taxa normal, sem desconto. A caução não tem taxa nem dá desconto. Em cada renda mensal regular recebida descontamos 5 €, até perfazer 60 €. Numa renda partilhada distribuímos a taxa e o desconto pelas partes pagas.

        Sem recebimento não há taxa mensal nem consumo do desconto. A falta de pagamento do inquilino não dá origem a reembolso da ativação. Podes encerrar a gestão sem penalização. O desconto não é convertível em dinheiro. Mantêm-se os direitos legais aplicáveis.
        """;
    public const string WithdrawalTerms = """
        Livre resolução do serviço de gestão
        Se contratares como consumidor, em regra podes resolver o serviço sem indicar motivo nos 14 dias a contar da celebração. Podes usar «Rescindir o contrato de gestão aqui» na candidatura ou em Pagamentos, ou comunicar à WeKaza uma declaração inequívoca. Guarda prova do envio. O pedido de início imediato não elimina por si só este direito.

        Se pedires o início durante esse prazo, pode ser devido o valor proporcional ao serviço já prestado, nos termos legais. Quando aplicável, o reembolso é efetuado no prazo de 14 dias a contar da comunicação, pelo mesmo meio de pagamento, salvo acordo expresso em contrário sem custos. A resolução da gestão não põe fim ao arrendamento nem decide o destino da caução.

        Modelo facultativo para enviar à WeKaza — Comunico que exerço o direito de livre resolução do serviço de gestão contratado em [data], referência [identificador]. Nome e morada do consumidor, data e assinatura (apenas em papel).
        """;


    public static bool Tiered(Lease lease) => lease.AdvanceAtStart.HasValue && lease.ServiceTermsVersion != Version;

    public static decimal Activation(Lease lease) =>
        Activation(lease.DurationMonths, Tiered(lease) && !lease.IsOpenEnded, lease.AdvanceRentMonths);

    public static decimal Activation(int months, bool tiered, int advances)
    {
        if (!tiered || months <= 0) return SetupFee;
        var tier = months <= 6 ? 30m : months <= 9 ? 45m : SetupFee;
        var regular = months - 1 - advances;
        return regular <= 0 ? 0 : Math.Min(tier, (regular - 1) * Discount + StandardFee);
    }

    public static bool Activated(Lease lease) => lease.ServicePaidAt.HasValue ||
        (Activation(lease) == 0 && lease.ServiceAcceptedAt.HasValue && lease.ServiceIntentId == null &&
         lease.ServiceTermsVersion == VersionFor(lease) &&
         lease.Status != TrustRent.Shared.Models.LeaseStatus.AwaitingServiceActivation);

    public static string VersionFor(Lease lease) => !Tiered(lease) ? Version :
        lease.ActivationMode != null
            ? $"management-v3-{lease.DurationMonths}-{lease.AdvanceRentMonths}-{lease.AdvanceAtStart}-{lease.ActivationMode}-{lease.CreditDays}-{lease.LandlordActivationMode}-{lease.LandlordCreditDays}" :
        $"management-v2-{lease.DurationMonths}-{lease.AdvanceRentMonths}-{(lease.AdvanceAtStart == true ? "start" : "end")}";

    public record DiscountMonth(int Month, decimal Discount);
    public record Estimate(int RegularMonths, decimal InitialFees, decimal TotalDiscount, decimal? TotalFees,
        IReadOnlyList<DiscountMonth> Discounts);

    private static int RegularMonths(Lease lease) => Math.Max(0, lease.DurationMonths - 1 - lease.AdvanceRentMonths);

    private static decimal ForMonth(Lease lease, int index, decimal available)
    {
        var last = RentSchedule.FirstRegularIndex(lease) + RegularMonths(lease) - 1;
        var settle = Tiered(lease) && !lease.IsOpenEnded && index == last;
        return Math.Min(settle ? StandardFee : Discount, available);
    }

    public static Estimate Preview(Lease lease)
    {
        var months = RegularMonths(lease);
        var available = Activation(lease);
        var initial = StandardFee * (1 + lease.AdvanceRentMonths);
        var rows = new List<DiscountMonth>();
        for (var i = 0; available > 0 && (lease.IsOpenEnded || i < months); i++)
        {
            var index = RentSchedule.FirstRegularIndex(lease) + i;
            var discount = ForMonth(lease, index, available);
            rows.Add(new(index + 1, discount));
            available -= discount;
        }
        return new(months, initial, Activation(lease) - available,
            lease.IsOpenEnded ? null : initial + months * StandardFee + available, rows);
    }

    public static string TermsFor(Lease lease)
    {
        if (!Tiered(lease)) return Conditions;
        var plan = Preview(lease);
        var pt = System.Globalization.CultureInfo.GetCultureInfo("pt-PT");
        string Money(decimal amount) => amount.ToString("C2", pt);
        var schedule = string.Join(", ", plan.Discounts.Select(m => $"{m.Month}.º mês (−{Money(m.Discount)})"));
        var timing = lease.IsOpenEnded
            ? "Sem prazo definido, o desconto mantém-se em 5 € por renda mensal regular até esgotar o saldo."
            : "Na última renda mensal regular do prazo inicial aplicamos o saldo restante, até 30 €. O preço de ativação já está limitado ao desconto recuperável se todas as rendas forem pagas.";
        var estimate = plan.TotalFees.HasValue
            ? $"Para o prazo inicial de {lease.DurationMonths} meses, prevemos {Money(plan.TotalDiscount)} de descontos e {Money(plan.TotalFees.Value)} de encargos totais, incluindo a ativação, se todas as rendas forem pagas."
            : "O custo total depende da duração da gestão.";
        var allocation = RentSchedule.Allocation(lease);
        var prepaid = allocation == null ? "" : $" O adiantamento cobre o período indicado — {allocation.ToLowerInvariant()}.";
        return $"""
            A ativação única da gestão custa {Money(Activation(lease))}, com ou sem minuta. Inclui pagamentos, documentos, avisos e histórico. Escolhes o inquilino. A WeKaza não garante o pagamento da renda.

            A taxa normal é de 30 € por mês de renda recebido. O pagamento inicial inclui a primeira renda e {lease.AdvanceRentMonths} rendas antecipadas, sem desconto. Taxa inicial prevista de {Money(plan.InitialFees)}.{prepaid} A caução não tem taxa nem dá desconto.

            Descontamos 5 € por renda mensal regular recebida na WeKaza enquanto houver saldo. {timing} Numa renda partilhada, a taxa e o desconto são proporcionais às quotas pagas.

            {estimate} {(schedule.Length == 0 ? "Não há rendas mensais regulares elegíveis para desconto." : "Descontos previstos por mês do arrendamento — " + schedule + ".")}

            Sem recebimento não há taxa mensal nem consumo definitivo de desconto. Se faltarem pagamentos, pode ficar saldo por utilizar. Os valores podem mudar por falha, atraso ou devolução. Podes encerrar a gestão sem penalização. O saldo não se converte em dinheiro. A falta de pagamento do inquilino não dá origem a reembolso da ativação. Mantêm-se os direitos legais aplicáveis.
            """;
    }

    public record Balance(decimal Used, decimal Reserved, decimal Available);

    public static async Task<Balance> BalanceAsync(LeasingDbContext db, Lease lease)
    {
        if (lease.ServicePaidAt == null) return new(0, 0, 0);
        var payments = await db.Payments.AsNoTracking().Where(p => p.LeaseId == lease.Id &&
            p.ActivationDiscount > 0 && p.Type == PaymentType.MonthlyRent)
            .Select(p => new { p.Status, p.ActivationDiscount }).ToListAsync();
        var used = payments.Where(p => p.Status is PaymentStatus.Succeeded or PaymentStatus.PartiallyRefunded)
            .Sum(p => p.ActivationDiscount);
        var reserved = payments.Where(p => p.Status is PaymentStatus.Processing or PaymentStatus.Pending)
            .Sum(p => p.ActivationDiscount);
        return new(used, reserved, Math.Max(0, Activation(lease) - used - reserved));
    }

    public static async Task<decimal> ReserveMonthlyAsync(LeasingDbContext db, Lease lease, Guid payer, DateTime period)
    {
        if (lease.ServicePaidAt == null || (Tiered(lease) && !RentSchedule.IsBillable(lease, period))) return 0;
        var balance = await BalanceAsync(db, lease);
        if (balance.Available <= 0) return 0;
        var prior = await db.Payments.AsNoTracking().Where(p => p.LeaseId == lease.Id &&
            p.Type == PaymentType.MonthlyRent && p.ActivationDiscount > 0 &&
            p.Status != PaymentStatus.Failed && p.Status != PaymentStatus.Refunded).ToListAsync();
        var applied = prior.Where(p => RentSchedule.BillingPeriod(p) == period).ToList();
        if (applied.Any(p => p.TenantId == payer)) return 0;
        var allocated = applied.Sum(p => p.ActivationDiscount);
        var target = ForMonth(lease, RentSchedule.MonthIndex(lease, period), balance.Available + allocated);
        var share = RentSchedule.GetExpectedPayers(lease, target).SingleOrDefault(p => p.TenantId == payer);
        var remaining = Math.Max(0, target - allocated);
        return Math.Min(share.Amount, Math.Min(balance.Available, remaining));
    }
}
