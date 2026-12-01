namespace TrustRent.Shared.Models;

public enum LeaseRegime
{
    PermanentHousing = 0,    // Regime A: Habitação Permanente (>= 12 meses)
    NonPermanentHousing = 1, // Regime B: Habitação Não Permanente (< 12 meses)
    OpenEnded = 2            // Duração indeterminada / sem prazo (CC art. 1094.º n.º 1)
}

/// <summary>
/// Helpers de parsing e validação na fronteira DTO/API → domínio para <see cref="LeaseRegime"/>.
/// Rejeita valores vazios, strings numéricas (ex.: "999") e valores fora do enum com erro pt-PT claro.
/// </summary>
public static class LeaseRegimeExtensions
{
    public static bool TryParse(string? value, out LeaseRegime result)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            result = default;
            return false;
        }

        var trimmed = value.Trim();
        if (int.TryParse(trimmed, out _))
        {
            result = default;
            return false;
        }

        return Enum.TryParse(trimmed, ignoreCase: true, out result) && Enum.IsDefined(result);
    }

    public static LeaseRegime Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("O regime de arrendamento é obrigatório.", nameof(value));

        if (!TryParse(value, out var result))
            throw new ArgumentException(
                $"Regime de arrendamento inválido ('{value}'). Valores válidos: PermanentHousing, NonPermanentHousing, OpenEnded.",
                nameof(value));

        return result;
    }

    public static LeaseRegime? ParseNullable(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : Parse(value);
}
