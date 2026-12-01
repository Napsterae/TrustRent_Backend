using TrustRent.Modules.Catalog.Services;

namespace TrustRent.Tests.Catalog;

public class ListingTextModerationFilterTests
{
    private static bool IsFlagged(string? title, string? description, string? furnishedDescription = null)
        => ListingTextModerationFilter.TryFlag(title, description, furnishedDescription, out _);

    // --- Positive cases: discriminatory restrictions/preferences on protected grounds ---

    [Theory]
    [InlineData("T1 central", "Sem estudantes, por favor.")]                       // PT: age/student proxy
    [InlineData("T1 central", "No students please.")]                             // EN: age/student proxy
    [InlineData("T1 central", "Não arrendo a estrangeiros.")]                      // PT: nationality
    [InlineData("T1 central", "No foreigners allowed.")]                           // EN: nationality
    [InlineData("Só para portugueses", "Descrição neutra.")]                        // PT: nationality preference
    [InlineData("Apartamento T2", "Apenas mulheres.")]                              // PT: gender
    [InlineData("Apartamento T2", "Women only.")]                                  // EN: gender
    [InlineData("Apartamento T2", "Não aceito muçulmanos.")]                       // PT: religion
    [InlineData("Apartamento T2", "No muslims.")]                                  // EN: religion
    [InlineData("Apartamento T2", "Não aceitamos gays.")]                          // PT: sexual orientation
    [InlineData("Apartamento T2", "No gays.")]                                     // EN: sexual orientation
    [InlineData("Apartamento T2", "Não arrendo a idosos.")]                        // PT: age
    [InlineData("Apartamento T2", "No elderly.")]                                  // EN: age
    [InlineData("Apartamento T2", "Não aceito deficientes.")]                      // PT: disability
    [InlineData("Apartamento T2", "No disabled tenants.")]                         // EN: disability
    [InlineData("Apartamento T2", "Sem ciganos.")]                                 // PT: ethnicity
    [InlineData("Apartamento T2", "No blacks.")]                                   // EN: ethnicity
    [InlineData("Apartamento T2", "Idade máxima: 30 anos.")]                       // PT: explicit age limit
    [InlineData("Apartamento T2", "Maximum age 30.")]                              // EN: explicit age limit
    [InlineData("Apartamento T2", "Prefere-se casal português.")]                  // PT: preference + nationality
    [InlineData("Apartamento T2", "Only students.")]                               // EN: preference + age proxy
    [InlineData("T1 central", "No students allowed")]                              // EN: restriction
    [InlineData("Apartamento T2", "Excluído a estrangeiros.")]                     // PT: explicit exclusion
    [InlineData("Apartamento T2", "Reservado para portugueses.")]                 // PT: nationality
    public void TryFlag_DiscriminatoryText_IsFlagged(string title, string description)
    {
        Assert.True(IsFlagged(title, description));
    }

    [Fact]
    public void TryFlag_DiscriminatoryFurnishedDescription_IsFlagged()
    {
        Assert.True(ListingTextModerationFilter.TryFlag("T1", "Descrição neutra.", "Quarto apenas para homens.", out var reason));
        Assert.Contains("1067.º-A", reason);
    }

    [Fact]
    public void TryFlag_ReasonCitesTheLaw()
    {
        Assert.True(ListingTextModerationFilter.TryFlag("T1", "Sem estudantes.", null, out var reason));
        Assert.Contains("discriminatória", reason);
        Assert.Contains("Lei 13/2019", reason);
    }

    // --- Negative cases: allowed restrictions (non-protected grounds) and neutral text ---

    [Theory]
    [InlineData("T1 central", "No pets.")]                                        // pets are not a protected ground
    [InlineData("T1 central", "Sem animais.")]                                     // PT equivalent
    [InlineData("T1 central", "Não é permitido fumar.")]                          // smokers are not a protected ground
    [InlineData("T1 central", "Não aceita fumadores.")]
    [InlineData("T1 central", "Apartamento mobilado, pronto a habitar.")]
    [InlineData("T1 central", "Ideal para estudantes que procuram localização central.")] // welcoming, not a restriction
    [InlineData("T1 central", "Localizado no bairro dos idosos")]                  // PT preposition "no" ("in the") is not a restriction
    [InlineData("T1 central", "Apartamento no centro de estudantes.")]             // PT preposition "no" ("in the") is not a restriction
    [InlineData("T1 central", "Proibido fazer festas.")]                          // behaviour, not a protected ground
    [InlineData("T1 central", "Sem estacionamento.")]                             // amenity, not a protected ground
    [InlineData("T1 central", "Não inclui despesas de água.")]
    [InlineData("T1 central", "Apenas visitas agendadas.")]                       // "apenas" + non-protected noun
    [InlineData("T1 central", "")]
    public void TryFlag_AllowedOrNeutralText_IsNotFlagged(string title, string description)
    {
        Assert.False(IsFlagged(title, description));
    }

    [Fact]
    public void TryFlag_NullAndEmptyFields_IsNotFlagged()
    {
        Assert.False(ListingTextModerationFilter.TryFlag(null, null, null, out var reason));
        Assert.Equal(string.Empty, reason);
    }
}
