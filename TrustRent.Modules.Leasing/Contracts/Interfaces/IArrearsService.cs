using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Contracts.Interfaces;

/// <summary>
/// Motor legal de rendas em atraso (mora) — CC arts. 1041.º, 1083.º e 1084.º:
/// período de tolerância de 8 dias, indemnização de 20%, mapa de mora por contrato,
/// resolução por incumprimento com prazo de sanação de 1 mês (usável uma vez por contrato),
/// e resolução por repetição de atrasos (Art. 1083.º n.º 4 e n.º 6 CC) com aviso escrito por registo.
/// </summary>
public interface IArrearsService
{
    /// <summary>Mapa de mora completo de um contrato. Null se o contrato não existir.</summary>
    Task<ArrearsLedgerDto?> GetArrearsLedgerAsync(Guid leaseId);

    /// <summary>
    /// Cálculo puro do mapa de mora a partir dos pagamentos mensais conhecidos.
    /// Usado pelo DailyMaintenanceJob e pelos endpoints admin (lista de atrasados).
    /// </summary>
    ArrearsLedgerDto ComputeLedger(Lease lease, IReadOnlyList<Payment> monthlyPayments, DateTime asOfUtc,
        IReadOnlyList<RentIncreaseRequest>? increases = null);

    /// <summary>
    /// Mantém os estados de mora atualizados: marca contratos/pagamentos em mora quando o
    /// período de tolerância expira, limpa a mora quando as rendas são pagas, e sana
    /// automaticamente resoluções pendentes quando as rendas em atraso são liquidadas dentro do prazo.
    /// </summary>
    Task UpdateLateStatesAsync(DateTime? asOfUtc = null);

    /// <summary>
    /// Cria um pedido de resolução por incumprimento (Art. 1083.º CC) a partir do mapa de mora,
    /// com prova documental anexa. Senhorio (endpoint público) ou administrador (backoffice).
    /// Fundamento "ArrearsMonths" (n.º 3): ≥3 meses de rendas em mora, com prazo de sanação
    /// de 1 mês (Art. 1084.º CC). Fundamento "LateFrequency" (n.º 4): mais de 4 atrasos além da
    /// tolerância em 12 meses com aviso escrito por registo (n.º 6) — sem prazo de sanação.
    /// </summary>
    Task<LeaseTerminationRequest> RequestBreachResolutionAsync(Guid leaseId, Guid requestedBy, string? reason,
        string? requesterIpAddress, string? requesterUserAgent, bool isAdmin = false,
        BreachResolutionGround ground = BreachResolutionGround.ArrearsMonths, BreachNotice? notice = null);

    /// <summary>
    /// Sana a resolução por incumprimento (Art. 1084.º CC): o inquilino paga as rendas em atraso
    /// dentro do prazo de 1 mês, ou o senhorio/admin confirma a receção do pagamento.
    /// Só pode ser usado uma vez por contrato; segunda tentativa é rejeitada.
    /// </summary>
    Task CureBreachResolutionAsync(Guid leaseId, Guid requestedBy,
        string? requesterIpAddress, string? requesterUserAgent,
        bool isAdmin = false, string? confirmationNote = null);
}
