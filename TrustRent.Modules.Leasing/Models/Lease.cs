using System.ComponentModel.DataAnnotations.Schema;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Models;

public class Lease
{
    public Guid Id { get; set; }
    public DateTime? LastSetupReminderAt { get; set; }
    public bool RequiresServiceActivation { get; set; }
    public string? LandlordActivationMode { get; set; }
    public int? LandlordCreditDays { get; set; }
    public string? ActivationMode { get; set; }
    public int? CreditDays { get; set; }
    public int ActivationCreditCents { get; set; }
    public string? ServiceIntentId { get; set; }
    public DateTime? ServiceAcceptedAt { get; set; }
    public DateTime? ServicePaidAt { get; set; }
    public string? ServiceTermsVersion { get; set; }
    public DateTime? ManagementEndedAt { get; set; }
    public DateOnly? MutualThrough { get; set; }
    public DateOnly? FinalRentStart { get; set; }
    public decimal? FinalRent { get; set; }
    public Guid BillingVersion { get; set; }
    public Guid PropertyId { get; set; }
    public Guid TenantId { get; set; }
    public Guid LandlordId { get; set; }

    // NIF do inquilino (congelado aquando da criacao do lease, recolhido na candidatura)
    public string? TenantNif { get; set; }
    public Guid ApplicationId { get; set; }

    // Co-candidato e fiador (congelados aquando da geração do contrato)
    public Guid? CoTenantId { get; set; }
    public Guid? GuarantorUserId { get; set; }
    public decimal? GuaranteeLimit { get; set; }
    public DateOnly? GuaranteeThrough { get; set; }
    public Guid? GuarantorRecordId { get; set; } // FK lógica para catalog.Guarantors
    public int RequiredSignaturesCount { get; set; } = 2; // Expected roster size

    // Datas e duração
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public int DurationMonths { get; set; }
    public Guid? LifecycleVersion { get; set; }
    public Guid? ExtensionRequestedBy { get; set; }
    public int? HandoverDays { get; set; }
    public DateOnly? HandoverDueOn { get; set; }
    public DateOnly? HandoverPausedOn { get; set; }
    public DateTime? HandoverAssumedAt { get; set; }
    public DateTime? LandlordHandoverAt { get; set; }
    public DateTime? TenantHandoverAt { get; set; }
    public DateTime? CoTenantHandoverAt { get; set; }
    public DateTime? PropertyReleasedAt { get; set; }
    public string? TemporaryPurpose { get; set; }
    public bool AllowsRenewal { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public List<LeaseDispute> Disputes { get; set; } = new();
    public DateTime? RenewalDate { get; set; }

    /// <summary>
    /// Valor sentinela de EndDate para contratos sem prazo (duração indeterminada, CC art. 1094.º n.º 1).
    /// Mantém compatibilidade com consultas de cobrança e mora (EndDate &gt; hoje) sem expiração automática.
    /// </summary>
    public static readonly DateTime OpenEndedSentinelEndDate = new(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc);

    /// <summary>
    /// Indica se o contrato é de duração indeterminada / sem prazo (CC art. 1094.º n.º 1).
    /// </summary>
    [NotMapped]
    public bool IsOpenEnded => LeaseRegime == Shared.Models.LeaseRegime.OpenEnded;

    // Condições financeiras (copiadas da Property no momento da criação)
    public decimal MonthlyRent { get; set; }
    public decimal? Deposit { get; set; }
    // Null preserves pre-policy contracts, which applied advances at the end.
    public bool? AdvanceAtStart { get; set; }
    public int AdvanceRentMonths { get; set; }
    public decimal? TenantSharePercentage { get; set; } // e.g., 50 = 50%, null = 100% (no split)

    // Regime e tipo de contrato (armazenado como string na BD via HasConversion<string>, sem alteração de schema)
    public Shared.Models.LeaseRegime? LeaseRegime { get; set; }

    /// <summary>
    /// Snapshot do regime/finalidade habitacional do imóvel no momento da iniciação do contrato
    /// (ex.: PermanentHousing, NonPermanentHousing, OpenEnded), preservado quando
    /// LeaseRegime é definido como OpenEnded (duração indeterminada).
    /// </summary>
    public Shared.Models.LeaseRegime? HousingPurpose { get; set; }

    public Guid? AuthorityRevision { get; set; }
    public Guid? RentDeclarationId { get; set; }
    public string? AgreementText { get; set; }
    public string ContractType { get; set; } = "Informal"; // "Official" ou "Informal"

    // Registo nas Finanças (Autoridade Tributária)
    public DateTime? TaxDeclaredAt { get; set; }
    public decimal? InitialMonthlyRent { get; set; }
    public bool TaxDocumentSubmitted { get; set; } = false;
    public DateTime? TaxRegistrationDate { get; set; }
    public string? TaxRegistrationReference { get; set; }

    // Responsabilidades de pagamento (copiadas da Property)
    public string CondominiumFeesPaidBy { get; set; } = "Inquilino";
    public string WaterPaidBy { get; set; } = "Inquilino";
    public string ElectricityPaidBy { get; set; } = "Inquilino";
    public string GasPaidBy { get; set; } = "Inquilino";

    // Documento do contrato (RGPD: reter 10 anos)
    public string? ContractFilePath { get; set; }
    public DateTime? ContractGeneratedAt { get; set; }
    public DateTime? ContractSignedAt { get; set; }

    // Assinaturas – Upload Sequencial
    public bool LandlordSigned { get; set; } = false;
    public DateTime? LandlordSignedAt { get; set; }
    public string? LandlordSignatureRef { get; set; }
    public string? LandlordSignedFilePath { get; set; }
    public string? LandlordSignatureCertSubject { get; set; }

    public bool TenantSigned { get; set; } = false;
    public DateTime? TenantSignedAt { get; set; }
    public string? TenantSignatureRef { get; set; }
    public string? TenantSignedFilePath { get; set; }
    public string? TenantSignatureCertSubject { get; set; }

    public bool LandlordSignatureVerified { get; set; } = false;
    public bool TenantSignatureVerified { get; set; } = false;

    // Integridade do documento
    public string? OriginalContractPath { get; set; }
    public string? ProviderSealSha256 { get; set; }
    public DateTime? ProviderSealCheckedAt { get; set; }
    public string? ContractFileHash { get; set; }
    public string? LandlordSignedFileHash { get; set; }

    // Embedded signing (Documenso)
    public string? SignatureProvider { get; set; }        // "Documenso" or a historical provider
    public string? ExternalSigningRequestId { get; set; }  // provider's document/submission ID

    // Estado
    public LeaseStatus Status { get; set; } = LeaseStatus.Pending;

    // ── Mora e resolução por incumprimento (Arts. 1041.º, 1083.º e 1084.º CC) ──

    /// <summary>
    /// Data em que o contrato entrou em mora: uma renda vencida passou o período de
    /// tolerância (Art. 1041.º n.º 2 CC, 8 dias por defeito) sem pagamento.
    /// Null = sem mora. Mantido pelo DailyMaintenanceJob.
    /// </summary>
    public DateTime? LateSince { get; set; }

    /// <summary>
    /// Art. 1084.º CC: o direito de sanar a resolução extrajudicial pagando as rendas
    /// em atraso + indemnização de 20% só pode ser usado UMA vez por contrato.
    /// </summary>
    public bool BreachCureUsed { get; set; } = false;
    public DateTime? BreachCureUsedAt { get; set; }

    /// <summary>
    /// Art. 1083.º n.º 6 CC: aviso escrito ao inquilino, por registo, após o 3.º atraso
    /// no pagamento da renda (atraso superior ao período de tolerância). Pré-requisito para a
    /// resolução por repetição de atrasos (Art. 1083.º n.º 4 CC). Null = aviso ainda não enviado.
    /// Mantido pelo ArrearsService (DailyMaintenanceJob).
    /// </summary>
    public DateTime? RegisteredLatePaymentNoticeSentAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }

    // Navegação
    public List<LeaseHistory> History { get; set; } = new();
    public List<LeaseSignature> Signatures { get; set; } = new();
    public List<LeaseTermAcceptance> TermAcceptances { get; set; } = new();
}
