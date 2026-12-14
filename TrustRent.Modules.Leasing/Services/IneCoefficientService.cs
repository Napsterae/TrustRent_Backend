using System.Globalization;
using Microsoft.Extensions.Configuration;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

/// <summary>
/// Coeficientes de atualização anual de rendas publicados pelo INE (Art. 24.º do NRAU).
/// Fonte configurável: secção "Leasing:IneCoefficients" da configuração da aplicação
/// (chave = ano, valor = coeficiente, ex.: "Leasing:IneCoefficients:2028": "1.0300"),
/// com fallback para a tabela histórica hardcoded (RentIncreaseRequest.YearlyCoefficients).
/// Um ano sem coeficiente configurado lança erro em vez de aplicar silenciosamente 1.0.
/// </summary>
public class IneCoefficientService : IIneCoefficientService
{
    public const string ConfigurationSection = "Leasing:IneCoefficients";

    private readonly IConfiguration? _configuration;
    private Dictionary<int, decimal>? _overrides;

    public IneCoefficientService(IConfiguration? configuration = null)
    {
        _configuration = configuration;
    }

    public bool TryGetCoefficient(int year, out decimal coefficient)
    {
        coefficient = 0m;
        var overrides = GetOverrides();
        if (overrides.TryGetValue(year, out coefficient))
            return true;
        return RentIncreaseRequest.YearlyCoefficients.TryGetValue(year, out coefficient);
    }

    public decimal GetCoefficient(int year)
    {
        if (TryGetCoefficient(year, out var coefficient))
            return coefficient;

        throw new InvalidOperationException(
            $"O coeficiente de atualização de rendas do INE para {year} não está configurado (Art. 24.º do NRAU). " +
            "O aumento de renda foi rejeitado: configure o coeficiente publicado pelo INE antes de repetir o pedido.");
    }

    public decimal GetCurrentCoefficient() => GetCoefficient(DateTime.UtcNow.Year);

    public (decimal coefficient, string details) GetAccumulatedCoefficient(int lastIncreaseYear, int? effectiveYear = null)
    {
        var currentYear = effectiveYear ?? DateTime.UtcNow.Year;
        var yearsWithoutIncrease = currentYear - lastIncreaseYear;

        if (yearsWithoutIncrease <= 1)
        {
            var coeff = GetCoefficient(currentYear);
            return (coeff, $"Coeficiente {currentYear}: {coeff}");
        }

        // Acumular até 3 anos
        var maxYears = Math.Min(yearsWithoutIncrease, 3);
        var accumulated = 1.0m;
        var details = new List<string>();

        for (var i = maxYears - 1; i >= 0; i--)
        {
            var year = currentYear - i;
            var coeff = GetCoefficient(year);
            accumulated *= coeff;
            details.Add($"{year}: {coeff}");
        }

        return (accumulated, $"Coeficientes acumulados ({string.Join(" × ", details)}) = {accumulated:F6}");
    }

    private Dictionary<int, decimal> GetOverrides()
    {
        if (_overrides != null)
            return _overrides;

        _overrides = new Dictionary<int, decimal>();
        var section = _configuration?.GetSection(ConfigurationSection);
        if (section != null)
        {
            foreach (var child in section.GetChildren())
            {
                if (int.TryParse(child.Key, out var year)
                    && decimal.TryParse(child.Value?.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var coeff)
                    && coeff > 0)
                {
                    _overrides[year] = coeff;
                }
            }
        }

        return _overrides;
    }
}
