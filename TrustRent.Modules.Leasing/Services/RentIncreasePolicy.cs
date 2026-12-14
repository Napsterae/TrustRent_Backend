using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class RentIncreasePolicy
{
    public const string Agreement = "Confirmo que se aplica o regime anual por coeficientes do INE, sem condições diferentes acordadas entre as partes, e que enviarei a comunicação assinada por carta registada com aviso de receção.";
    public const string Legacy = "Pedido anterior ao registo de entrega. Requer análise antes de qualquer alteração.";
    public static IReadOnlyList<string> Open { get; } = ["Pending", "AwaitingDelivery", "Scheduled", "Contested", "NeedsReview"];

    public static Task<RentIncreaseRequest?> LastAsync(LeasingDbContext db, Guid leaseId) =>
        db.RentIncreaseRequests.AsNoTracking().Where(r => r.LeaseId == leaseId && r.Applied)
            .OrderByDescending(r => r.EffectiveDate).FirstOrDefaultAsync();

    public static DateTime Day(DateTime utc) =>
        NoticeDeliveryRules.LocalDate(utc).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    public static DateTime Deadline(NoticeDelivery delivery)
    {
        var served = delivery.ServedOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var recorded = Day(delivery.RecordedAt);
        return (served > recorded ? served : recorded).AddDays(30);
    }

    // Keep a full 30-day platform contest window even for a declaration recorded late.
    public static DateTime DueAfter(Lease lease, DateTime recordedAt) =>
        FirstDueOnOrAfter(lease, Day(recordedAt).AddDays(31));

    public static DateTime DueAfter(Lease lease, NoticeDelivery delivery) =>
        FirstDueOnOrAfter(lease, Deadline(delivery).AddDays(1));

    private static DateTime FirstDueOnOrAfter(Lease lease, DateTime earliest)
    {
        var due = RentSchedule.DueDate(lease, earliest);
        return due < earliest ? RentSchedule.DueDate(lease, earliest.AddMonths(1)) : due;
    }

    public static string? BlockReason(Lease lease, DateTime anchor, DateTime requestedAt, DateTime due)
    {
        if (lease.Status != LeaseStatus.Active) return "O arrendamento não está ativo.";
        if (lease.CoTenantId.HasValue) return "A atualização com vários inquilinos requer análise dos destinatários.";
        if (Day(requestedAt) < anchor.Date.AddYears(1))
            return $"A atualização só pode ser pedida a partir de {anchor.AddYears(1):dd/MM/yyyy}.";
        if (due >= lease.EndDate || !RentSchedule.IsBillable(lease, due))
            return "Não existe um vencimento elegível antes do fim do arrendamento ou das rendas antecipadas.";
        return null;
    }

    public static (decimal Value, string Details) Quote(IIneCoefficientService rates, DateTime anchor,
        DateTime due, bool accumulated)
    {
        var value = rates.GetCoefficient(due.Year);
        if (!accumulated)
        {
            if (value <= 1m) throw new InvalidOperationException("O coeficiente não permite um aumento.");
            return (value, $"Coeficiente {due.Year} — {value}");
        }

        // Include only completed anniversaries, up to three distinct coefficients.
        var elapsed = due.Year - anchor.Year;
        if (anchor.AddYears(elapsed) > due) elapsed--;
        if (elapsed < 2) throw new InvalidOperationException("Ainda não há coeficientes a acumular.");
        var years = new List<string>();
        value = 1m;
        for (var year = due.Year - Math.Min(3, elapsed) + 1; year <= due.Year; year++)
        {
            var firstPossible = anchor.AddYears(year - anchor.Year);
            if (firstPossible.AddYears(3) < due)
                throw new InvalidOperationException("O prazo de um coeficiente anterior terminou.");
            var rate = rates.GetCoefficient(year);
            value *= rate;
            years.Add(string.Create(CultureInfo.GetCultureInfo("pt-PT"), $"{year} — {rate}"));
        }
        if (value <= 1m) throw new InvalidOperationException("Os coeficientes não permitem um aumento.");
        return (value, string.Join(" × ", years));
    }

    public static string Notice(RentIncreaseRequest request) =>
        string.Create(CultureInfo.GetCultureInfo("pt-PT"), $"Atualização anual da renda de {request.CurrentRent:F2} € para {request.ProposedRent:F2} €. Coeficiente de {request.CoefficientYear} — {request.CoefficientApplied}. ") +
        (request.AccumulatedCoefficients ? $"Coeficientes acumulados — {request.AccumulatedDetails}. " : "") +
        "A atualização está prevista para o primeiro vencimento do ano indicado após 30 dias completos desde a entrega e o seu registo na WeKaza.";

    public static string? Check(Lease lease, RentIncreaseRequest request, NoticeDelivery delivery,
        LegalCommunicationLog log, DateTime anchor, IIneCoefficientService rates)
    {
        if (request.AgreementDeclaration != Agreement || request.RequestedById != lease.LandlordId ||
            request.LeaseId != lease.Id || request.Contested || request.Applied || request.CurrentRent != lease.MonthlyRent)
            return "As condições do arrendamento mudaram ou não foram confirmadas.";
        if (log.RentIncreaseRequestId != request.Id || log.CommunicationType != "RentIncreaseNotice" ||
            !NoticeDeliveryRules.IsEligible(lease, log) || delivery.CommunicationId != log.Id ||
            delivery.ActorId != lease.LandlordId || delivery.RecipientId != lease.TenantId ||
            delivery.Method != "RegisteredPost" || delivery.Declaration != NoticeDeliveryRules.Statement ||
            string.IsNullOrWhiteSpace(delivery.Reference) || delivery.ServedOn < NoticeDeliveryRules.LocalDate(log.SentAt) ||
            delivery.ServedOn > NoticeDeliveryRules.LocalDate(delivery.RecordedAt) ||
            delivery.RecordedAt < log.SentAt || log.SentAt < request.RequestedAt ||
            delivery.ContentHash != NoticeDeliveryRules.Hash(delivery.DeliveredContent) ||
            !delivery.DeliveredContent.Contains(log.Content, StringComparison.Ordinal))
            return "Confirma o meio, a data e o texto da comunicação entregue.";
        var due = DueAfter(lease, delivery);
        var blocked = BlockReason(lease, anchor, request.RequestedAt, due);
        if (blocked != null) return blocked;
        if (due.Year != request.CoefficientYear) return "O novo vencimento requer o coeficiente de outro ano.";
        try
        {
            var quote = Quote(rates, anchor, due, request.AccumulatedCoefficients);
            if (quote.Value != request.CoefficientApplied ||
                (request.AccumulatedCoefficients && quote.Details != request.AccumulatedDetails) ||
                RentIncreaseRequest.CalculateNewRent(lease.MonthlyRent, quote.Value) != request.ProposedRent ||
                request.ProposedRent <= lease.MonthlyRent || log.Content != Notice(request))
                return "O coeficiente ou o valor comunicado requer nova análise.";
        }
        catch (InvalidOperationException ex) { return ex.Message; }
        return null;
    }
}
