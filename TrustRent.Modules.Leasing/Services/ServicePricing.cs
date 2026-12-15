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
    public const string Consent = "Aceito estas condições de preço e peço que a prestação do serviço comece logo após o pagamento.";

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
        return new(used, reserved, Math.Max(0, SetupFee - used - reserved));
    }

    public static async Task<decimal> ReserveMonthlyAsync(LeasingDbContext db, Lease lease, Guid payer, DateTime period)
    {
        if (lease.ServicePaidAt == null) return 0;
        var balance = await BalanceAsync(db, lease);
        if (balance.Available <= 0) return 0;
        var prior = await db.Payments.AsNoTracking().Where(p => p.LeaseId == lease.Id &&
            p.Type == PaymentType.MonthlyRent && p.ActivationDiscount > 0 &&
            p.Status != PaymentStatus.Failed && p.Status != PaymentStatus.Refunded).ToListAsync();
        var applied = prior.Where(p => RentSchedule.BillingPeriod(p) == period).ToList();
        if (applied.Any(p => p.TenantId == payer)) return 0;
        var share = RentSchedule.GetExpectedPayers(lease, Discount).SingleOrDefault(p => p.TenantId == payer);
        var remaining = Math.Max(0, Discount - applied.Sum(p => p.ActivationDiscount));
        return Math.Min(share.Amount, Math.Min(balance.Available, remaining));
    }
}
