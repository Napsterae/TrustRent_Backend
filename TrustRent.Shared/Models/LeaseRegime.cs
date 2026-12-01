namespace TrustRent.Shared.Models;

public enum LeaseRegime
{
    PermanentHousing = 0,    // Regime A: Habitação Permanente (>= 12 meses)
    NonPermanentHousing = 1, // Regime B: Habitação Não Permanente (< 12 meses)
    OpenEnded = 2            // Duração indeterminada / sem prazo (CC art. 1094.º n.º 1)
}
