using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class ExitSettlement
{
    public static string Digest(string text) => ContractEvidence.Hash(Encoding.UTF8.GetBytes(text));

    public static string Fingerprint(Lease lease, ExitRentQuote quote, IEnumerable<Payment> payments) =>
        Digest(JsonSerializer.Serialize(new
        {
            lease.Id, lease.TenantId, lease.CoTenantId, lease.LandlordId, lease.GuarantorUserId,
            lease.GuarantorRecordId, lease.PropertyId, lease.ContractType, lease.ContractFileHash, lease.TenantSharePercentage,
            lease.StartDate, lease.EndDate, lease.MonthlyRent, lease.AdvanceRentMonths, quote,
            Charges = payments.Where(p => p.Status != PaymentStatus.Failed).OrderBy(p => p.Id)
                .Select(p => new { p.Id, p.TenantId, p.Amount, p.BillingMonth, p.FirstAdvanceMonth, p.Status })
        }));

    public static Task<List<Payment>> ChargesAsync(LeasingDbContext db, Guid id) =>
        db.Payments.AsNoTracking().Where(p => p.LeaseId == id &&
            (p.Type == PaymentType.InitialPayment || p.Type == PaymentType.MonthlyRent))
            .OrderBy(p => p.BillingMonth).ThenBy(p => p.CreatedAt).ToListAsync();

    public static ExitReturn[] Returns(Lease lease, ExitRentQuote quote, List<Payment> payments)
    {
        var period = quote.Period.Start;
        var month = new DateTime(period.Year, period.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var charges = payments.Where(x => x.Status == PaymentStatus.Succeeded).ToArray();
        var result = new List<ExitReturn>();
        var initial = charges.Single(x => x.Type == PaymentType.InitialPayment);
        var prepaid = RentSchedule.BillingPeriod(initial) == month || initial.FirstAdvanceMonth is DateOnly start &&
            Enumerable.Range(0, initial.AdvanceMonths ?? 0).Any(i => start.AddMonths(i) == DateOnly.FromDateTime(month));
        var originalReturn = quote.UnusedAdvances + (prepaid ? quote.ExcessForPeriod : 0);
        if (originalReturn > 0) result.Add(new(initial.Id, initial.TenantId, originalReturn, true));
        foreach (var row in charges.Where(x => x.Type == PaymentType.MonthlyRent && RentSchedule.BillingPeriod(x) >= month))
        {
            var due = RentSchedule.BillingPeriod(row) == month
                ? RentSchedule.GetExpectedPayers(lease, quote.FinalRent).SingleOrDefault(x => x.TenantId == row.TenantId).Amount
                : 0m;
            due -= row.RepairOffset;
            if (row.RentAmount > due) result.Add(new(row.Id, row.TenantId, row.RentAmount - due, false));
        }
        return result.ToArray();
    }

    public static bool Refundable(Payment payment, ExitReturn item, Guid leaseId, Guid actor, decimal depositReturned)
    {
        if (!item.Initial) depositReturned = 0;
        return !(payment.Id != item.PaymentId || item.Amount <= 0 || decimal.Round(item.Amount, 2) != item.Amount ||
            payment.LeaseId != leaseId || payment.TenantId != item.PayerId || payment.LandlordId != actor ||
            payment.Type != (item.Initial ? PaymentType.InitialPayment : PaymentType.MonthlyRent) ||
            payment.Status != (depositReturned > 0 ? PaymentStatus.PartiallyRefunded : PaymentStatus.Succeeded) ||
            payment.Currency != "eur" || !payment.StripePaymentIntentId.StartsWith("pi_", StringComparison.Ordinal) ||
            payment.AmountReceived is decimal captured && captured != payment.Amount ||
            payment.DisputeStatus is not (null or "won" or "warning_closed") ||
            payment.RequiresReconciliation || payment.DisputedAmount != 0 || payment.DisputeDebits != 0 ||
            payment.RefundedAmount != depositReturned || payment.TransferReversed != depositReturned ||
            payment.Amount - payment.DepositAmount < item.Amount);
    }

    public static string Terms(Lease lease, ExitRentQuote q)
    {
        var pt = System.Globalization.CultureInfo.GetCultureInfo("pt-PT");
        string Money(decimal n) => n.ToString("C2", pt);
        var rule = q.Mode switch { "Prorate" => "proporção diária", "AgreedAmount" => "valor acordado", _ => "fim de período pago" };
        return $"""
            As partes acordam que o último dia do arrendamento iniciado em {lease.StartDate:dd/MM/yyyy} será {q.Through:dd/MM/yyyy}, inclusive. A entrega das chaves e a vistoria são registadas em separado.
            Para o período de {q.Period.Start:dd/MM/yyyy} a {q.Period.LastDay:dd/MM/yyyy}, com {q.Period.OccupiedDays} de {q.Period.Days} dias, aplica-se a regra de {rule} (versão {q.Revision}). A renda do período é de {Money(q.PeriodRent)} e o valor final é de {Money(q.FinalRent)}.
            Valor já pago pelo período de {Money(q.PaidForPeriod)}. Saldo a pagar de {Money(q.Outstanding)}. Excesso a devolver de {Money(q.ExcessForPeriod)}. Adiantamentos não usados de {Money(q.UnusedAdvances)} e rendas posteriores já pagas de {Money(q.LaterMonthlyPayments)}.
            As devoluções exigem autorização expressa do senhorio e destinam-se ao meio de pagamento original de cada pagador. Não há compensação com dívidas anteriores. A caução é objeto de acerto autónomo.
            Este acordo não altera obrigações anteriores nem amplia a fiança. O fiador é informado sem ter de assinar ou autorizar débitos. A cessação não comprova a desocupação do imóvel.
            """;
    }

    public static async Task ValidateAsync(LeasingDbContext db, Lease lease, MutualExit exit)
    {
        var q = exit.Quote;
        if (exit.Through < DateOnly.FromDateTime(LeaseDecisionPolicy.Today) ||
            await HandoverPolicy.UnderReviewAsync(db, lease.Id) || lease.ExtensionRequestedBy != null)
            throw new InvalidOperationException("Revê o prazo ou a questão pendente antes de prosseguir.");
        var charges = await ChargesAsync(db, lease.Id);
        var live = MutualExitBilling.Quote(lease, new AdvanceRentPolicy { MutualExitMode = q.Mode, Revision = q.Revision },
            q.Through, q.Mode == "AgreedAmount" ? q.FinalRent : null, charges);
        if (Fingerprint(lease, live, charges) != exit.FactsHash || exit.Terms != Terms(lease, live))
            throw new InvalidOperationException("Os dados mudaram. É necessária uma nova proposta.");
    }

    public static void Schedule(Lease lease, MutualExit exit)
    {
        if (exit.Parties.Any(p => !p.AcceptedAt.HasValue || (exit.Official && !p.SignedAt.HasValue)) ||
            (exit.Official && exit.SignedHash == null)) throw new InvalidOperationException("Faltam confirmações.");
        exit.State = "Agreed";
        exit.AgreedAt = DateTime.UtcNow;
        lease.MutualThrough = exit.Through;
        lease.FinalRentStart = exit.Quote.Period.Start;
        lease.FinalRent = exit.Quote.FinalRent;
        lease.BillingVersion = Guid.NewGuid();
        lease.LifecycleVersion = Guid.NewGuid();
    }
}
