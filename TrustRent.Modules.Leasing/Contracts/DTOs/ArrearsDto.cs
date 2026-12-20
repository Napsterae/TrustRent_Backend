namespace TrustRent.Modules.Leasing.Contracts.DTOs;

/// <summary>
/// Um período mensal em falta no mapa de mora (formato resumido para API/UI).
/// </summary>
public class UnpaidMonthDto
{
    /// <summary>Período de faturação no formato "yyyy-MM".</summary>
    public string Period { get; set; } = string.Empty;

    public int Year { get; set; }
    public int Month { get; set; }
    public DateTime DueDate { get; set; }

    /// <summary>Valor da renda mensal em dívida para este período.</summary>
    public decimal Amount { get; set; }

    /// <summary>Dias de atraso sobre a data de vencimento (0 enquanto dentro da tolerância de 8 dias).</summary>
    public int DaysOverdue { get; set; }

    /// <summary>True após expiração do período de tolerância (Art. 1041.º n.º 2 CC).</summary>
    public bool IsLate { get; set; }
}

/// <summary>
/// Um período mensal de renda no mapa de mora de um contrato.
/// </summary>
public class ArrearsPeriodDto
{
    public int Year { get; set; }
    public int Month { get; set; }

    /// <summary>Data de vencimento da renda (dia do mês do início do contrato, ajustado a meses curtos).</summary>
    public DateTime DueDate { get; set; }

    public decimal AmountDue { get; set; }

    public bool Paid { get; set; }
    public DateTime? PaidAt { get; set; }

    /// <summary>Dias de atraso sobre a data de vencimento (0 se pago ou dentro do período de tolerância).</summary>
    public int DaysOverdue { get; set; }

    /// <summary>
    /// True quando o período de tolerância (Art. 1041.º n.º 2 CC — 8 dias por defeito)
    /// expirou sem pagamento: a renda está em mora.
    /// </summary>
    public bool IsLate { get; set; }
}

/// <summary>
/// Informação sobre uma resolução por incumprimento pendente (Art. 1083.º CC).
/// </summary>
public class BreachResolutionInfoDto
{
    public Guid Id { get; set; }
    public DateTime RequestedAt { get; set; }

    /// <summary>Prazo de sanação (Art. 1084.º CC): 1 mês a contar da comunicação (null se sanação já usada).</summary>
    public DateTime? CureDeadline { get; set; }
    public string Status { get; set; } = "Pending";
}

/// <summary>
/// Um atraso (além da tolerância, Art. 1041.º n.º 2 CC) contabilizado para o fundamento de
/// repetição de atrasos (Art. 1083.º n.º 4 CC).
/// </summary>
public class ArrearsLateEventDto
{
    /// <summary> Período de faturação no formato "yyyy-MM". </summary>
    public string Period { get; set; } = string.Empty;

    public int Year { get; set; }
    public int Month { get; set; }

    /// <summary> Data de vencimento da renda. </summary>
    public DateTime DueDate { get; set; }

    /// <summary> Fim do período de tolerância (vencimento + 8 dias por defeito). </summary>
    public DateTime GraceDeadline { get; set; }

    /// <summary> Data do pagamento que liquidou o período (null se continua por pagar). </summary>
    public DateTime? PaidAt { get; set; }

    /// <summary> True se o período continua por pagar (mora atual). </summary>
    public bool StillUnpaid { get; set; }
}

/// <summary>
/// Fundamento da resolução por incumprimento por falta de pagamento (Art. 1083.º CC).
/// </summary>
public enum BreachResolutionGround
{
    /// <summary> Art. 1083.º n.º 3 CC: 3 ou mais meses de rendas em mora. </summary>
    ArrearsMonths = 0,

    /// <summary>
    /// Art. 1083.º n.º 4 CC: repetição de atrasos — mais de 4 atrasos além da tolerância
    /// em 12 meses, com aviso escrito por registo enviado após o 3.º atraso (n.º 6).
    /// </summary>
    LateFrequency = 1
}

/// <summary>
/// Mapa de rendas em atraso (mora) de um contrato — CC arts. 1041.º, 1083.º e 1084.º.
/// </summary>
public class ArrearsLedgerDto
{
    // Private to the maintenance job. The public ledger only reports contract totals.
    internal Dictionary<Guid, decimal> OverdueByPayer { get; } = new();
    // Keep payer identifiers and other tenants' balances out of serialized ledgers.
    internal Dictionary<Guid, decimal> OpenByPayer { get; } = new();
    internal HashSet<Guid> Reviewing { get; } = new();
    internal bool Unassigned { get; set; }
    public decimal OutstandingFor(Guid? payer) => payer.HasValue ? OpenByPayer.GetValueOrDefault(payer.Value) : OpenByPayer.Values.Sum();
    public bool ReviewingFor(Guid? payer) => Unassigned || (payer.HasValue ? Reviewing.Contains(payer.Value) : RequiresPaymentReview);
    public bool RequiresPaymentReview { get; set; }
    public Guid LeaseId { get; set; }

    /// <summary>Lista de meses vencidos sem pagamento (período, valor, dias de atraso).</summary>
    public List<UnpaidMonthDto> UnpaidMonths { get; set; } = new();

    /// <summary>Contrato em mora (pelo menos uma renda vencida passou o período de tolerância sem pagamento).</summary>
    public bool IsLate { get; set; }
    public DateTime? LateSince { get; set; }

    /// <summary>Meses vencidos sem pagamento (inclui meses ainda dentro do período de tolerância).</summary>
    public int CumulativeUnpaidMonths { get; set; }

    /// <summary>Meses em mora: vencidos, não pagos e com o período de tolerância expirado.</summary>
    public int LateUnpaidMonths { get; set; }

    /// <summary>Sequência atual de meses consecutivos sem pagamento (contada a partir do mês mais recente).</summary>
    public int ConsecutiveMissedMonths { get; set; }

    /// <summary>Total das rendas em mora (meses com tolerância expirada).</summary>
    public decimal TotalArrearsAmount { get; set; }

    /// <summary>Indemnização legal de 20% sobre as rendas em mora (Art. 1041.º n.º 1 CC). 0 se desativada.</summary>
    public decimal IndemnityAmount { get; set; }
    public decimal IndemnityPercent { get; set; }
    public bool IndemnityEnabled { get; set; }

    /// <summary>Período de tolerância em dias (Art. 1041.º n.º 2 CC — 8 por defeito).</summary>
    public int GraceDays { get; set; }

    /// <summary>Art. 1041.º n.º 3 CC: com rendas + indemnização em atraso, o senhorio pode recusar rendas subsequentes.</summary>
    public bool LandlordMayRefuseSubsequentRent { get; set; }

    /// <summary>Art. 1083.º n.º 3 CC: ≥3 meses de rendas em mora = justa causa para resolução.</summary>
    public bool IsResolutionEligible { get; set; }

    /// <summary>Art. 1084.º CC: a sanação só pode ser usada uma vez por contrato.</summary>
    public bool CanCure { get; set; }
    public bool CureUsed { get; set; }
    public DateTime? CureUsedAt { get; set; }

    /// <summary>Prazo limite de sanação da resolução pendente (null se não houver resolução pendente ou se sanação já foi usada).</summary>
    public DateTime? CureDeadline { get; set; }

    public BreachResolutionInfoDto? PendingBreachResolution { get; set; }

    /// <summary>
    /// Art. 1083.º n.º 4 e n.º 6 CC: atrasos além do período de tolerância contabilizados na janela
    /// rolante de 12 meses (inclui períodos pagos depois de a tolerância expirar).
    /// </summary>
    public int LateEvents12Months { get; set; }

    /// <summary> Detalhe dos atrasos contabilizados na janela rolante de 12 meses. </summary>
    public List<ArrearsLateEventDto> LateEvents { get; set; } = new();

    /// <summary> Data do aviso escrito por registo (Art. 1083.º n.º 6 CC). Null se ainda não enviado. </summary>
    public DateTime? RegisteredNoticeSentAt { get; set; }

    /// <summary>
    /// Art. 1083.º n.º 4 CC: mais de 4 atrasos em 12 meses E aviso escrito por registo
    /// enviado após o 3.º atraso — fundamento de resolução por repetição de atrasos.
    /// </summary>
    public bool FrequencyResolutionEligible { get; set; }

    public List<ArrearsPeriodDto> Periods { get; set; } = new();
}

// Reference to formal service outside the platform. Keep documents out of the free-text field.
public record BreachNotice(string Reference, DateOnly ServedOn);
public record RequestBreachResolutionDto(string? Reason, string? Ground, BreachNotice? Notice);
