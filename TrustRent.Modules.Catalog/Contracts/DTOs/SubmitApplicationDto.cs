namespace TrustRent.Modules.Catalog.Contracts.DTOs;

public class SubmitApplicationDto
{
    /// <summary>
    /// NIF do inquilino (obrigatorio). Identificacao das partes do contrato de arrendamento
    /// (DL 160/2006, arts. 2.o-3.o) e dos recibos de renda.
    /// </summary>
    public string TenantNif { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;
    public bool ShareProfile { get; set; }
    public bool WantsVisit { get; set; }
    public int DurationMonths { get; set; }
    public List<string> SelectedDates { get; set; } = new();

    /// <summary>
    /// Email do co-candidato a convidar (opcional). Quando preenchido, a candidatura
    /// arranca em estado conjunto e fica suspensa até o convidado aceitar.
    /// </summary>
    public string? CoTenantEmail { get; set; }
}
