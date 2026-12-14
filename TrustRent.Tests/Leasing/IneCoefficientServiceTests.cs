using Microsoft.Extensions.Configuration;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;

namespace TrustRent.Tests.Leasing;

public class IneCoefficientServiceTests
{
    private static IneCoefficientService CreateService(Dictionary<string, string?>? config = null)
    {
        var builder = new ConfigurationBuilder();
        if (config != null)
            builder.AddInMemoryCollection(config);
        return new IneCoefficientService(builder.Build());
    }

    // --- Tabela hardcoded (fallback) ---

    [Fact]
    public void HardcodedTable_Includes2027Coefficient()
        => Assert.Equal(1.0256m, RentIncreaseRequest.YearlyCoefficients[2027]);

    [Fact]
    public void GetCoefficient_2027_ReturnsAviso24199Value()
        => Assert.Equal(1.0256m, CreateService().GetCoefficient(2027));

    [Fact]
    public void GetCoefficient_2026_ReturnsPublishedValue()
        => Assert.Equal(1.0224m, CreateService().GetCoefficient(2026));

    [Fact]
    public void CalculateNewRent_With2027Coefficient_RoundsUpToCent()
        => Assert.Equal(512.80m, RentIncreaseRequest.CalculateNewRent(500m, 1.0256m));

    // --- Ano sem coeficiente: falha explícita, nunca 1.0 ---

    [Fact]
    public void GetCoefficient_MissingYear_ThrowsWithPtPtError()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            CreateService().GetCoefficient(2028));
        Assert.Contains("2028", ex.Message);
        Assert.Contains("não está configurado", ex.Message);
    }

    [Fact]
    public void TryGetCoefficient_MissingYear_ReturnsFalse()
    {
        Assert.False(CreateService().TryGetCoefficient(2028, out _));
    }

    // --- Configuração como fonte sobreposta ---

    [Fact]
    public void ConfigurationOverride_ProvidesCoefficientForMissingYear()
    {
        var service = CreateService(new Dictionary<string, string?>
        {
            ["Leasing:IneCoefficients:2028"] = "1.0300"
        });

        Assert.True(service.TryGetCoefficient(2028, out var coeff));
        Assert.Equal(1.03m, coeff);
    }

    [Fact]
    public void ConfigurationOverride_TakesPrecedenceOverHardcodedTable()
    {
        var service = CreateService(new Dictionary<string, string?>
        {
            ["Leasing:IneCoefficients:2027"] = "1.0999"
        });

        Assert.Equal(1.0999m, service.GetCoefficient(2027));
    }

    [Fact]
    public void ConfigurationOverride_InvalidValue_IsIgnored()
    {
        var service = CreateService(new Dictionary<string, string?>
        {
            ["Leasing:IneCoefficients:2027"] = "not-a-number"
        });

        // Fallback para a tabela hardcoded em vez de rebentar com valores inválidos.
        Assert.Equal(1.0256m, service.GetCoefficient(2027));
    }

    [Fact]
    public void AccumulatedCoefficient_UsesEffectiveYearAndPortugueseDecimalSeparator()
    {
        var service = CreateService(new Dictionary<string, string?> { ["Leasing:IneCoefficients:2027"] = "1,0256" });
        Assert.Equal(1.0224m * 1.0256m, service.GetAccumulatedCoefficient(2025, 2027).coefficient);
    }
}
