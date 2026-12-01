using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class LeaseValidator
{
    public static void ValidateInitiate(int applicationStatus, DateTime proposedStartDate, int durationMonths = 0, string? leaseRegime = null)
    {
        if (applicationStatus != (int)ApplicationStatus.Accepted)
            throw new InvalidOperationException("Só é possível iniciar um arrendamento em candidaturas com status 'Accepted'.");

        if (proposedStartDate.Date <= DateTime.UtcNow.Date)
            throw new ArgumentException("A data de início deve ser no futuro.");

        // Lei do Arrendamento (Art. 1095.º/2 CC): Habitação Permanente requer duração mínima de 1 ano (12 meses)
        if (leaseRegime == "PermanentHousing" && durationMonths > 0 && durationMonths < 12)
            throw new ArgumentException("Nos termos da Lei do Arrendamento (Art. 1095.º do Código Civil), contratos de Habitação Permanente têm uma duração mínima obrigatória de 1 ano (12 meses).");
    }

    /// <summary>
    /// Limite legal da caução: 2 rendas mensais (Art. 1076.º n.º 2 do Código Civil,
    /// redação introduzida pela Lei 56/2023). Aplica-se em qualquer momento do contrato:
    /// criação, renovação e após qualquer atualização de renda.
    /// </summary>
    public const decimal MaxDepositRentMultiplier = 2m;

    public static bool DepositExceedsCap(decimal monthlyRent, decimal? deposit)
        => deposit.HasValue && deposit.Value > MaxDepositRentMultiplier * monthlyRent;

    public static string DepositCapExceededMessage(decimal monthlyRent, decimal? deposit)
        => "Nos termos do Art. 1076.º n.º 2 do Código Civil (redação da Lei 56/2023), a caução não pode " +
           $"exceder o valor de 2 rendas mensais. Caução: {deposit:F2}€, limite máximo: {MaxDepositRentMultiplier * monthlyRent:F2}€.";

    /// <summary>
    /// Rejeita valores de caução acima do limite legal de 2 rendas mensais
    /// (Art. 1076.º n.º 2 do CC, Lei 56/2023).
    /// </summary>
    public static void ValidateDepositCap(decimal monthlyRent, decimal? deposit)
    {
        if (DepositExceedsCap(monthlyRent, deposit))
            throw new ArgumentException(DepositCapExceededMessage(monthlyRent, deposit));
    }

    public static void ValidateConfirmStartDate(Lease lease, Guid userId, DateTime startDate)
    {
        if (lease.Status != LeaseStatus.Pending)
            throw new InvalidOperationException("Só é possível confirmar a data de início num arrendamento em estado 'Pending'.");

        if (userId != lease.TenantId && userId != lease.LandlordId)
            throw new UnauthorizedAccessException("Apenas o proprietário ou o inquilino podem confirmar a data de início.");

        // Business rule: a lease start date must not be in the past. The UI sends a date-only
        // value that is parsed as local midnight; on a UTC+1 host "tomorrow" therefore lands on
        // today (UTC) after conversion (e.g. 2026-08-04T23:00Z). Rejecting `startDate.Date <=
        // UtcNow.Date` would wrongly block a lease starting tomorrow in local time, so we reject
        // only dates strictly before today (UTC) — a lease starting later today (UTC) is valid.
        if (startDate.Date < DateTime.UtcNow.Date)
            throw new ArgumentException("A data de início deve ser no futuro.");
    }

    public static void ValidateCounterProposeStartDate(Lease lease, Guid userId, DateTime startDate)
    {
        if (lease.Status != LeaseStatus.Pending)
            throw new InvalidOperationException("Só é possível sugerir uma nova data num arrendamento em estado 'Pending'.");

        if (userId != lease.TenantId && userId != lease.LandlordId)
            throw new UnauthorizedAccessException("Apenas o proprietário ou o inquilino podem sugerir datas.");

        if (startDate.Date <= DateTime.UtcNow.Date)
            throw new ArgumentException("A data de início deve ser no futuro.");
    }

    public static void ValidateRequestSignature(Lease lease, Guid userId, string phoneNumber)
    {
        EnsureParticipant(lease, userId);

        if (lease.Status != LeaseStatus.AwaitingSignatures)
            throw new InvalidOperationException("O contrato não está em fase de assinatura.");

        if (lease.ContractType != "Official")
            throw new InvalidOperationException("Assinatura CMD apenas disponível para contratos oficiais.");

        if (string.IsNullOrWhiteSpace(phoneNumber) || !IsValidPortuguesePhone(phoneNumber))
            throw new ArgumentException("Número de telefone português inválido. Formato esperado: +351XXXXXXXXX.");

        EnsureNextSigner(lease, userId);

        if (userId == lease.LandlordId && lease.LandlordSigned)
            throw new InvalidOperationException("O proprietário já assinou este contrato.");

        if (userId == lease.TenantId && lease.TenantSigned)
            throw new InvalidOperationException("O inquilino já assinou este contrato.");
    }

    public static void ValidateConfirmSignature(Lease lease, Guid userId)
    {
        EnsureParticipant(lease, userId);

        if (lease.Status != LeaseStatus.AwaitingSignatures)
            throw new InvalidOperationException("O contrato não está em fase de assinatura.");

        // Multi-parte: se já existe assinatura registada para este utilizador
        var sig = lease.Signatures.FirstOrDefault(s => s.UserId == userId);
        if (sig != null && sig.Signed)
            throw new InvalidOperationException("Já assinaste este contrato.");

        EnsureNextSigner(lease, userId);
    }

    public static void ValidateAcceptTerms(Lease lease, Guid userId)
    {
        EnsureParticipant(lease, userId);

        if (lease.Status != LeaseStatus.AwaitingSignatures)
            throw new InvalidOperationException("O contrato não está em fase de aceitação.");

        if (lease.ContractType != "Informal")
            throw new InvalidOperationException("Aceitação de termos apenas disponível para contratos informais.");

        if (lease.TermAcceptances.Any(t => t.UserId == userId))
            throw new InvalidOperationException("Já aceitaste os termos deste contrato.");

        EnsureNextSigner(lease, userId);
    }

    public static void ValidateCancel(Lease lease, Guid userId)
    {
        EnsureParticipant(lease, userId);

        if (lease.Status == LeaseStatus.Active)
            throw new InvalidOperationException("Não é possível cancelar um arrendamento já ativo. Utilize o processo de rescisão.");

        if (lease.Status == LeaseStatus.Cancelled)
            throw new InvalidOperationException("Este arrendamento já foi cancelado.");
    }

    /// <summary>
    /// Valida denúncia antecipada pelo inquilino (Art. 1098.º do Código Civil).
    /// O inquilino pode denunciar após 1/3 da duração do contrato.
    /// </summary>
    public static void ValidateEarlyTermination(Lease lease, Guid userId)
    {
        EnsureParticipant(lease, userId);

        if (lease.Status != LeaseStatus.Active)
            throw new InvalidOperationException("Apenas contratos ativos podem ser denunciados.");

        if (userId != lease.TenantId)
            throw new InvalidOperationException("Apenas o inquilino pode efetuar denúncia antecipada. O senhorio deve utilizar os mecanismos de resolução por justa causa ou necessidade de habitação.");

        var oneThirdDays = lease.DurationMonths * 30.44 / 3;
        var oneThirdDate = lease.StartDate.AddDays(oneThirdDays);
        if (DateTime.UtcNow < oneThirdDate)
            throw new InvalidOperationException(
                $"Nos termos do Art. 1098.º do CC, a denúncia só é possível após {oneThirdDate:dd/MM/yyyy} (1/3 da duração do contrato).");
    }

    /// <summary>
    /// Valida a renovação de um contrato: a caução tem de continuar a respeitar o
    /// limite legal de 2 rendas mensais (Art. 1076.º n.º 2 do CC, Lei 56/2023).
    /// A verificação bloqueia apenas o senhorio (quem define e pode corrigir a caução),
    /// para não penalizar o inquilino ao responder à notificação de renovação.
    /// </summary>
    public static void ValidateRenewal(Lease lease, Guid actorUserId)
    {
        if (actorUserId == lease.LandlordId)
            ValidateDepositCap(lease.MonthlyRent, lease.Deposit);
    }

    private static void EnsureParticipant(Lease lease, Guid userId)
    {
        var isParty = userId == lease.TenantId
            || userId == lease.LandlordId
            || (lease.CoTenantId.HasValue && lease.CoTenantId.Value == userId)
            || (lease.GuarantorUserId.HasValue && lease.GuarantorUserId.Value == userId)
            || (lease.GuarantorRecordId.HasValue && lease.GuarantorRecordId.Value == userId);
        if (!isParty)
            throw new UnauthorizedAccessException("Apenas as partes deste arrendamento podem realizar esta ação.");
    }

    private static bool IsValidPortuguesePhone(string phone)
    {
        var normalized = phone.Replace(" ", "").Replace("-", "");
        if (normalized.StartsWith("+351"))
            normalized = normalized[4..];
        return normalized.Length == 9 && normalized.All(char.IsDigit);
    }

    private static void EnsureNextSigner(Lease lease, Guid userId)
    {
        if (lease.Signatures.Count == 0) return;

        var nextSignature = lease.Signatures
            .Where(s => !s.Signed)
            .OrderBy(s => s.SequenceOrder)
            .FirstOrDefault();

        if (nextSignature != null && nextSignature.UserId != userId)
            throw new InvalidOperationException("As assinaturas têm de seguir a ordem definida para o contrato.");
    }
}
