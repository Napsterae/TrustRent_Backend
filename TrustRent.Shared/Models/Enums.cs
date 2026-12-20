namespace TrustRent.Shared.Models;

public enum LeaseStatus
{
    Pending,            // 0
    AwaitingSignatures, // 1
    PendingLandlordSignature, // 2
    PendingTenantSignature,   // 3
    SignaturesVerified, // 4
    AwaitingPayment,    // 5
    Active,             // 6
    Expired,            // 7
    TerminatedEarly,    // 8
    Cancelled,          // 9
    GeneratingContract = 10,
    PendingCoTenantSignature = 11,
    PendingGuarantorSignature = 12,
    AwaitingServiceActivation = 13,
    ManagementEnded = 14
}

public enum ApplicationStatus
{
    Pending,                  // 0
    VisitCounterProposed,     // 1
    VisitAccepted,            // 2
    InterestConfirmed,        // 3
    Accepted,                 // 4
    Rejected,                 // 5
    LeaseStartDateProposed,   // 6
    LeaseStartDateConfirmed,  // 7
    ContractPendingSignature, // 8
    AwaitingPayment,          // 9
    LeaseActive,              // 10
    GeneratingContract = 11,
    IncomeValidationRequested = 12, // entre InterestConfirmed e Accepted, opcional
    GuarantorRequested = 14,
    GuarantorReview = 15,
    GuarantorRejected = 16
}

// ===== Candidatura Conjunta & Fiador =====

public enum CoTenantInviteStatus
{
    Pending = 0,
    Accepted = 1,
    Declined = 2,
    Cancelled = 3,
    Expired = 4
}

public enum GuarantorInviteStatus
{
    Pending = 0,
    Accepted = 1,
    Declined = 2,
    Cancelled = 3,
    Expired = 4,
    /// <summary>
    /// Terminal state set when the landlord rejects a guarantor after review.
    /// A rejected guarantor is never an "active" guarantor: the tenant can
    /// re-invite a replacement and a rejected invite no longer participates in
    /// the application/lease flow. Stored as int (no schema change).
    /// </summary>
    Rejected = 5
}

public enum GuarantorRequirementStatus
{
    NotRequested = 0,
    Requested = 1,
    Submitted = 2,
    LandlordReviewing = 3,
    Approved = 4,
    Rejected = 5,
    Waived = 6
}

/// <summary>
/// Resposta do inquilino ao requisito OBRIGATÓRIO de fiador imposto pelo senhorio.
/// Pending até o inquilino responder; Refused entrega a decisão ao senhorio
/// (dispensar o fiador ou rejeitar a candidatura).
/// </summary>
public enum GuarantorRequirementResponse
{
    Pending = 0,
    Accepted = 1,
    Refused = 2
}

public enum LeaseSignatoryRole
{
    Landlord = 0,
    Tenant = 1,
    CoTenant = 2,
    Guarantor = 3,
    CoLandlord = 4,
    ConsentingOwner = 5
}

/// <summary>
/// Tipo de relação laboral declarado pelo inquilino na validação de rendimentos.
/// </summary>
public enum EmploymentType
{
    Employee = 0,      // Trabalhador por conta de outrem (CLT)
    SelfEmployed = 1   // Trabalhador independente / recibos verdes
}

/// <summary>
/// Combinação de provas usada para validar rendimentos numa candidatura.
/// </summary>
public enum IncomeValidationMethod
{
    Payslips = 0,                          // 3 recibos de vencimento (caso ideal)
    PayslipsWithEmployerDeclaration = 1,   // 1-2 recibos + declaração da entidade empregadora
    ActivityWithGreenReceipts = 2          // Declaração de início de atividade (Finanças) + recibos verdes
}

/// <summary>
/// Estado de verificação da titularidade do imóvel (cruzamento da Caderneta Predial com a identidade do senhorio ou validação manual).
/// </summary>
public enum OwnershipVerificationStatus
{
    Unverified = 0,
    Verified = 1,
    Mismatch = 2,
    IdentityMatched = 3
}
