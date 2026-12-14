using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

public record RentEstimateInput(decimal LastRent, string Municipality, string District, string Typology,
    DateOnly? LastUpdateOrStart = null, DateOnly? LastEnd = null);

public record RentEstimate(decimal GeneralLimit, decimal AdjustedRent, decimal EstimatedLimit);

// Stateless, optional illustration of article 34. No property, applicant or lease lookup.
public static class RentEstimator
{
    public static RentEstimate Calculate(RentEstimateInput input, IIneCoefficientService coefficients, DateOnly today)
    {
        if (today.Year > 2029)
            throw new ArgumentException("Esta simulação já não está disponível para a data atual.");
        if (input.LastRent is <= 0 or > 99999999 || decimal.Round(input.LastRent, 2) != input.LastRent)
            throw new ArgumentException("Indica a última renda mensal, com até duas casas decimais.");
        var threshold = InitialRentLimit.GeneralLimit(input.Municipality, input.District, input.Typology)
            ?? throw new ArgumentException("Seleciona o concelho e a tipologia do imóvel para simular a renda.");
        decimal omitted = 1m;
        if (input.LastUpdateOrStart != null || input.LastEnd != null)
        {
            if (input.LastUpdateOrStart is not { } start || input.LastEnd is not { } end || start > end
                || end < new DateOnly(2018, 10, 7) || end > today)
                throw new ArgumentException("Confirma as datas do último contrato ou deixa as duas datas em branco.");
            omitted = OmittedMultiplier(start, end, today, start.Year, coefficients);
        }

        var adjusted = RentIncreaseRequest.CalculateNewRent(input.LastRent,
            LeaseValidator.NewContractMaxRentMultiplier * omitted);
        return new(threshold, adjusted, Math.Max(threshold, adjusted));
    }

    public static decimal OmittedMultiplier(DateOnly start, DateOnly end, DateOnly today, int lastYear,
        IIneCoefficientService coefficients)
    {
        var result = 1m;
        for (var year = Math.Max(start.Year + 1, today.Year - 3); year <= Math.Min(end.Year, today.Year); year++)
        {
            var date = start.AddYears(year - start.Year);
            if (year <= lastYear || date >= end || date > today || date < today.AddYears(-3)) continue;
            result *= year == 2023 ? 1.0543m : coefficients.GetCoefficient(year);
        }
        return result;
    }
}
