using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class LeaseValidator
{
    public const int DefaultFixedTermMonths = 60;       // CC art. 1094.º n.º 3 (5 anos)
    public const int MaxFixedTermMonths = 360;          // CC art. 1095.º n.º 2 (30 anos)
    public const int OpenEndedMinimumMonths = 6;        // CC art. 1100.º n.º 1 (6 meses)
    public const int OpenEndedTenantNoticeDays = 120;   // CC art. 1100.º n.º 1 (120 dias)
    public const decimal NewContractMaxRentMultiplier = 1.02m; // Art. 34.º n.º 1 Lei 56/2023 (+2%)

    /// <summary>
    /// Normaliza a duração de um contrato com prazo certo segundo o Código Civil:
    /// - Sem duração estipulada (0): presume-se 5 anos / 60 meses (CC art. 1094.º n.º 3).
    /// - Duração superior a 30 anos (&gt; 360 meses): reduz-se automaticamente a 30 anos / 360 meses (CC art. 1095.º n.º 2).
    /// </summary>
    public static int NormalizeFixedTermDurationMonths(int durationMonths)
    {
        if (durationMonths < 0)
            throw new ArgumentException("A duração do contrato não pode ser negativa.");

        if (durationMonths == 0)
            return DefaultFixedTermMonths;

        return durationMonths > MaxFixedTermMonths ? MaxFixedTermMonths : durationMonths;
    }

    public static void ValidateInitiate(int applicationStatus, DateTime proposedStartDate, int durationMonths = 0, LeaseRegime? leaseRegime = null, bool isOpenEnded = false)
    {
        if (applicationStatus != (int)ApplicationStatus.Accepted)
            throw new InvalidOperationException("Só é possível iniciar um arrendamento em candidaturas com status 'Accepted'.");

        if (proposedStartDate.Date <= DateTime.UtcNow.Date)
            throw new ArgumentException("A data de início deve ser no futuro.");

        if (durationMonths < 0)
            throw new ArgumentException("A duração do contrato não pode ser negativa.");

        if (leaseRegime.HasValue && !Enum.IsDefined(leaseRegime.Value))
            throw new ArgumentException("O regime de arrendamento indicado é inválido.");

        var openEnded = isOpenEnded || leaseRegime == LeaseRegime.OpenEnded;

        // Lei do Arrendamento (Art. 1095.º/2 CC): Habitação Permanente (prazo certo) requer duração mínima de 1 ano (12 meses)
        if (!openEnded && leaseRegime == LeaseRegime.PermanentHousing && durationMonths > 0 && durationMonths < 12)
            throw new ArgumentException("Nos termos da Lei do Arrendamento (Art. 1095.º do Código Civil), contratos de Habitação Permanente têm uma duração mínima obrigatória de 1 ano (12 meses).");
    }

    /// <summary>
    /// B5: Contratos oficiais exigem Licença de Utilização válida (número, data de emissão e entidade emitente)
    /// ou declaração de isenção para edifícios anteriores a 07/08/1951 (CC art. 1070.º; DL 160/2006, art. 5.º).
    /// </summary>
    public static void ValidateUsageLicense(
        bool hasOfficialContract,
        string? usageLicenseNumber,
        string? usageLicenseDate,
        string? usageLicenseIssuer,
        bool usageLicensePre1951Exempt)
    {
        if (!hasOfficialContract || usageLicensePre1951Exempt)
            return;

        if (string.IsNullOrWhiteSpace(usageLicenseNumber)
            || string.IsNullOrWhiteSpace(usageLicenseDate)
            || string.IsNullOrWhiteSpace(usageLicenseIssuer))
        {
            throw new InvalidOperationException(
                "Não é possível iniciar um contrato oficial sem Licença de Utilização válida " +
                "(número, data de emissão e entidade emitente) ou declaração de isenção pré-1951 " +
                "(Art. 1070.º do Código Civil; DL 160/2006, art. 5.º).");
        }
    }

    /// <summary>
    /// A3: Valida o teto de 2% à renda inicial em novos contratos para imóveis com contrato anterior
    /// terminado nos últimos 5 anos (Art. 34.º da Lei n.º 56/2023, em vigor em nov. 2026),
    /// acrescido dos coeficientes do INE não aplicados nos últimos 3 anos.
    /// Decisão block-vs-warn: validação bloqueante (lança ArgumentException, tal como ValidateDepositCap),
    /// impedindo a celebração do contrato acima do teto legal na iniciação.
    /// Nota: a exceção para obras profundas certificadas (até 15%/ano, art. 34.º n.º 3) está fora
    /// de âmbito em P1 por ausência de metadados certificados de obras na propriedade.
    /// </summary>
    public static void ValidateNewContractRentCap(decimal proposedRent, decimal priorRent, decimal omittedIneCoefficient = 1.0m)
    {
        var effectiveMultiplier = NewContractMaxRentMultiplier * omittedIneCoefficient;
        var maxAllowedRent = RentIncreaseRequest.CalculateNewRent(priorRent, effectiveMultiplier);

        if (proposedRent > maxAllowedRent)
        {
            throw new ArgumentException(
                $"Nos termos do Art. 34.º da Lei n.º 56/2023, existindo contrato anterior terminado nos últimos 5 anos, " +
                $"a renda inicial ({proposedRent:F2}€) não pode exceder a renda anterior acrescida de 2% e atualizações legais omitidas " +
                $"(limite máximo: {maxAllowedRent:F2}€; renda anterior: {priorRent:F2}€).");
        }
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
    /// Prazo legal de pré-aviso (em dias) para denúncia pelo inquilino:
    /// - Duração indeterminada / sem prazo: 120 dias (Art. 1100.º n.º 1 CC).
    /// - Prazo certo ≥ 12 meses: 120 dias; &lt; 12 meses: 60 dias (Art. 1098.º n.ºs 3–5 CC).
    /// </summary>
    public static int GetTenantDenunciaNoticeDays(Lease lease)
        => lease.IsOpenEnded ? OpenEndedTenantNoticeDays : (lease.DurationMonths >= 12 ? 120 : 60);

    /// <summary>
    /// Data mínima a partir da qual o inquilino pode exercer a denúncia:
    /// - Duração indeterminada / sem prazo: após 6 meses de duração efetiva (Art. 1100.º n.º 1 CC).
    /// - Prazo certo: após 1/3 da duração do contrato (Art. 1098.º n.º 3 CC).
    /// </summary>
    public static DateTime GetTenantDenunciaEarliestEligibilityDate(Lease lease)
    {
        if (lease.IsOpenEnded)
            return lease.StartDate.AddMonths(OpenEndedMinimumMonths);

        var oneThirdDays = lease.DurationMonths * 30.44 / 3;
        return lease.StartDate.AddDays(oneThirdDays);
    }

    /// <summary>
    /// Valida denúncia antecipada pelo inquilino:
    /// - Prazo certo (Art. 1098.º CC): após 1/3 da duração do contrato.
    /// - Duração indeterminada / sem prazo (Art. 1100.º n.º 1 CC): após 6 meses de duração efetiva, com 120 dias de pré-aviso.
    /// </summary>
    public static void ValidateEarlyTermination(Lease lease, Guid userId)
    {
        EnsureParticipant(lease, userId);

        if (lease.Status != LeaseStatus.Active)
            throw new InvalidOperationException("Apenas contratos ativos podem ser denunciados.");

        if (userId != lease.TenantId)
        {
            // TODO (P2): Landlord-side open-ended denúncia grounds (CC arts. 1101.º–1103.º:
            // own habitation with 1-year rent indemnity, demolition/deep works >= 25% VPT,
            // or ad nutum with 5-year notice) are explicitly out of scope for P1.
            throw new InvalidOperationException("Apenas o inquilino pode efetuar denúncia antecipada. O senhorio deve utilizar os mecanismos de resolução por justa causa ou necessidade de habitação.");
        }

        var earliestDate = GetTenantDenunciaEarliestEligibilityDate(lease);
        if (DateTime.UtcNow < earliestDate)
        {
            if (lease.IsOpenEnded)
                throw new InvalidOperationException(
                    $"Nos termos do Art. 1100.º n.º 1 do Código Civil, num contrato de duração indeterminada a denúncia pelo inquilino só é possível após 6 meses de duração (a partir de {earliestDate:dd/MM/yyyy}), com pré-aviso de {OpenEndedTenantNoticeDays} dias.");

            throw new InvalidOperationException(
                $"Nos termos do Art. 1098.º do CC, a denúncia só é possível após {earliestDate:dd/MM/yyyy} (1/3 da duração do contrato).");
        }
    }

    /// <summary>
    /// Valida denúncia de contrato de duração indeterminada pelo inquilino com verificação do pré-aviso mínimo de 120 dias (CC art. 1100.º n.º 1).
    /// </summary>
    public static void ValidateTenantOpenEndedDenuncia(Lease lease, Guid userId, DateTime proposedTerminationDate, DateTime? asOfUtc = null)
    {
        EnsureParticipant(lease, userId);

        if (!lease.IsOpenEnded)
            throw new InvalidOperationException("Esta validação aplica-se apenas a contratos de duração indeterminada (sem prazo).");

        if (lease.Status != LeaseStatus.Active)
            throw new InvalidOperationException("Apenas contratos ativos podem ser denunciados.");

        if (userId != lease.TenantId)
        {
            // TODO (P2): Landlord-side open-ended denúncia grounds (CC arts. 1101.º–1103.º) are out of scope for P1.
            throw new InvalidOperationException("Apenas o inquilino pode denunciar o contrato ao abrigo do Art. 1100.º do Código Civil.");
        }

        var now = (asOfUtc ?? DateTime.UtcNow).ToUniversalTime();
        var minEligibilityDate = GetTenantDenunciaEarliestEligibilityDate(lease).ToUniversalTime();
        if (now < minEligibilityDate)
            throw new InvalidOperationException(
                $"Nos termos do Art. 1100.º n.º 1 do Código Civil, a denúncia pelo inquilino só é possível após 6 meses de duração (a partir de {minEligibilityDate:dd/MM/yyyy}).");

        var minNoticeDate = now.Date.AddDays(OpenEndedTenantNoticeDays);
        if (proposedTerminationDate.ToUniversalTime().Date < minNoticeDate)
            throw new ArgumentException(
                $"Nos termos do Art. 1100.º n.º 1 do Código Civil, a denúncia pelo inquilino exige um pré-aviso mínimo de {OpenEndedTenantNoticeDays} dias (data mínima: {minNoticeDate:dd/MM/yyyy}).");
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
