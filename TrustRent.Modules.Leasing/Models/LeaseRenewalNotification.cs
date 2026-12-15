namespace TrustRent.Modules.Leasing.Models;

public class LeaseRenewalNotification
{
    public Guid Id { get; set; }
    public Guid LeaseId { get; set; }
    public Guid DecisionVersion { get; set; }
    public Guid? DisputedById { get; set; }
    public DateTime? DisputedAt { get; set; }
    public DateTime? TermEnd { get; set; }
    public string? Outcome { get; set; }
    
    public DateTime NotifiedAt { get; set; } = DateTime.UtcNow;
    public DateTime DeadlineDate { get; set; }
    
    public string? LandlordResponse { get; set; } // "Renew" or "Cancel"
    public DateTime? LandlordRespondedAt { get; set; }
    public string? LandlordResponseIpAddress { get; set; }
    
    public string? TenantResponse { get; set; } // "Renew" or "Cancel"
    public DateTime? TenantRespondedAt { get; set; }
    public string? TenantResponseIpAddress { get; set; }
    
    public bool Processed { get; set; } = false;

    /// <summary>
    /// Prazo legal de oposição do senhorio em dias (Art. 1097.º n.º 1 CC), calculado e
    /// guardado aquando da geração da notificação pelo DailyMaintenanceJob.
    /// Decisão E1: os registos históricos/abertos mantêm o snapshot comunicado para não alterar
    /// retroativamente a DeadlineDate nem os prazos já notificados às partes.
    /// </summary>
    public int LandlordNoticeDays { get; set; }

    /// <summary>
    /// Prazo legal de oposição do inquilino em dias (Art. 1098.º n.º 1 CC), calculado e
    /// guardado aquando da geração da notificação pelo DailyMaintenanceJob.
    /// Decisão E1: apenas novas notificações usam a matriz corrigida (recompute-at-generation);
    /// registos existentes permanecem inalterados para preservar o histórico legal comunicado.
    /// </summary>
    public int TenantNoticeDays { get; set; }
}
