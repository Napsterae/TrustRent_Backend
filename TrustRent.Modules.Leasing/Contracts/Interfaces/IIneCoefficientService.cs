namespace TrustRent.Modules.Leasing.Contracts.Interfaces;

/// <summary>
/// Coeficientes de atualização anual de rendas publicados pelo INE
/// (Art. 1077.º do Código Civil e Art. 24.º do NRAU).
/// Um ano sem coeficiente configurado rejeita o aumento — nunca aplica
/// silenciosamente 1.0.
/// </summary>
public interface IIneCoefficientService
{
    /// <summary>Tenta obter o coeficiente para o ano pedido. Retorna false se não estiver configurado.</summary>
    bool TryGetCoefficient(int year, out decimal coefficient);

    /// <summary>Obtém o coeficiente para o ano pedido. Lança InvalidOperationException se não estiver configurado.</summary>
    decimal GetCoefficient(int year);

    /// <summary>Obtém o coeficiente para o ano atual. Lança InvalidOperationException se não estiver configurado.</summary>
    decimal GetCurrentCoefficient();

    /// <summary>Calcula o coeficiente acumulado para os últimos N anos sem aumento (máx. 3).</summary>
    (decimal coefficient, string details) GetAccumulatedCoefficient(int lastIncreaseYear, int? effectiveYear = null);
}
