using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class LeaseValidator
{
    public const int DefaultFixedTermMonths = 60;       // CC art. 1094.º n.º 3 (5 anos)
    public const int MaxFixedTermMonths = 360;          // CC art. 1095.º n.º 2 (30 anos)
    public const int OpenEndedMinimumMonths = 6;        // CC art. 1100.º n.º 1 (6 meses)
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

    public static void ValidateNewContractRentCap(decimal proposedRent, decimal priorRent, decimal omittedIneCoefficient = 1.0m)
    {
        var effectiveMultiplier = NewContractMaxRentMultiplier * omittedIneCoefficient;
        var maxAllowedRent = RentIncreaseRequest.CalculateNewRent(priorRent, effectiveMultiplier);

        if (proposedRent > maxAllowedRent)
        {
            throw new ArgumentException(
                $"Nos termos do Art. 34.º da Lei n.º 56/2023, para este imóvel, " +
                $"a renda inicial ({proposedRent:F2}€) não pode exceder a renda anterior acrescida de 2% e atualizações legais omitidas " +
                $"(limite máximo: {maxAllowedRent:F2}€; renda anterior: {priorRent:F2}€).");
        }
    }

    /// <summary>
    /// Limite legal da caução: 2 rendas mensais (Art. 1076.º n.º 2 do Código Civil,
    /// redação introduzida pela Lei 24-D/2022). Aplica-se em qualquer momento do contrato:
    /// criação, renovação e após qualquer atualização de renda.
    /// </summary>
    public const decimal MaxDepositRentMultiplier = 2m;

    public static bool DepositExceedsCap(decimal monthlyRent, decimal? deposit)
        => deposit.HasValue && deposit.Value > MaxDepositRentMultiplier * monthlyRent;

    public static string DepositCapExceededMessage(decimal monthlyRent, decimal? deposit)
        => "Nos termos do Art. 1076.º n.º 2 do Código Civil (redação da Lei 24-D/2022), a caução não pode " +
           $"exceder o valor de 2 rendas mensais. Caução: {deposit:F2}€, limite máximo: {MaxDepositRentMultiplier * monthlyRent:F2}€.";

    /// <summary>
    /// Rejeita valores de caução acima do limite legal de 2 rendas mensais
    /// (Art. 1076.º n.º 2 do CC, Lei 24-D/2022).
    /// </summary>
    public static void ValidateDepositCap(decimal monthlyRent, decimal? deposit)
    {
        if (DepositExceedsCap(monthlyRent, deposit))
            throw new ArgumentException(DepositCapExceededMessage(monthlyRent, deposit));
    }

    public static void ValidateEnergyCertificate(string? number, string? energyClass, DateTime? expires)
    {
        if (string.IsNullOrWhiteSpace(number) || string.IsNullOrWhiteSpace(energyClass)
            || !expires.HasValue || expires.Value.Date < DateTime.UtcNow.Date)
            throw new InvalidOperationException("Indique um certificado energético válido e a respetiva classe antes de avançar com o contrato.");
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

        if (lease.ContractType != "Official")
            throw new InvalidOperationException("Usa a aceitação dos termos para este acordo.");

        // Multi-parte: se já existe assinatura registada para este utilizador
        var sig = lease.Signatures.FirstOrDefault(s => s.UserId == userId);
        if (sig != null && sig.Signed)
            throw new InvalidOperationException("Já assinaste este contrato.");

        EnsureNextSigner(lease, userId);
    }

    public static string ValidateContractDetails(Lease lease, TrustRent.Shared.Contracts.Interfaces.ApplicationContext application,
        TrustRent.Modules.Identity.Models.User? landlord, TrustRent.Modules.Identity.Models.User? tenant)
    {
        if (string.IsNullOrWhiteSpace(landlord?.Nif) || string.IsNullOrWhiteSpace(landlord.Address))
            throw new InvalidOperationException("Preenche o NIF e a morada do senhorio antes de gerar o contrato.");
        var tenantNif = string.IsNullOrWhiteSpace(lease.TenantNif) ? tenant?.Nif : lease.TenantNif;
        if (string.IsNullOrWhiteSpace(tenantNif) || string.IsNullOrWhiteSpace(tenant?.Address))
            throw new InvalidOperationException("Falta o NIF ou a morada do inquilino para gerar o contrato.");
        if (string.IsNullOrWhiteSpace(application.Street) || string.IsNullOrWhiteSpace(application.PostalCode) ||
            string.IsNullOrWhiteSpace(application.Municipality))
            throw new InvalidOperationException("Completa a morada do imóvel antes de gerar o contrato.");
        return tenantNif;
    }

    public static void ValidateDeclaration(Lease lease, TrustRent.Shared.Contracts.Interfaces.ApplicationContext application)
    {
        if (application.AuthorityPending || application.AuthorityRevision != lease.AuthorityRevision ||
            lease.AuthorityRevision != null && (lease.DurationMonths != application.DurationMonths ||
                lease.IsOpenEnded || lease.DurationMonths is < 1 or > 72 ||
                lease.AdvanceRentMonths != application.AdvanceRentMonths || lease.Deposit != application.Deposit))
            throw new InvalidOperationException("As autorizações dos titulares mudaram. Revê o acordo antes de avançar.");
        if (lease.RentDeclarationId == null || lease.RentDeclarationId != application.RentDeclarationId
            || lease.MonthlyRent != application.Price || application.HasOfficialContract != (lease.ContractType == "Official"))
            throw new ArgumentException("A declaração do senhorio mudou ou está em falta. Revê o anúncio e inicia um novo acordo.");
    }

    public static void ValidateAcceptTerms(Lease lease, Guid userId)
    {
        EnsureParticipant(lease, userId);

        if (lease.Status != LeaseStatus.AwaitingSignatures)
            throw new InvalidOperationException("O contrato não está em fase de aceitação.");

        if (lease.ContractType != "Informal")
            throw new InvalidOperationException("Esta confirmação só se aplica à gestão sem minuta da WeKaza.");

        if (lease.TermAcceptances.Any(t => t.UserId == userId))
            throw new InvalidOperationException("Já confirmaste os dados da gestão.");

        if (NextConfirmation(lease) != userId)
            throw new InvalidOperationException("As confirmações têm de seguir a ordem dos intervenientes.");
    }

    public static Guid? NextConfirmation(Lease lease) =>
        new Guid?[] { lease.LandlordId, lease.TenantId, lease.CoTenantId, lease.GuarantorUserId ?? lease.GuarantorRecordId }
            .FirstOrDefault(id => id.HasValue && !lease.TermAcceptances.Any(a => a.UserId == id));

    public static void ValidateCancel(Lease lease, Guid userId)
    {
        EnsureParticipant(lease, userId);

        if (lease.Status is LeaseStatus.Active or LeaseStatus.ManagementEnded or LeaseStatus.Expired or LeaseStatus.TerminatedEarly)
            throw new InvalidOperationException("Não é possível cancelar um arrendamento já ativo. Utilize o processo de rescisão.");

        if (lease.Status == LeaseStatus.Cancelled)
            throw new InvalidOperationException("Este arrendamento já foi cancelado.");
    }

    public static int RenewalMonths(Lease lease) => lease.LeaseRegime == LeaseRegime.NonPermanentHousing
        ? lease.DurationMonths : Math.Max(36, lease.DurationMonths);

    public static bool IsFirstRenewalProtected(Lease lease) =>
        !lease.RenewalDate.HasValue
        && lease.EndDate.Date < (lease.ContractSignedAt ?? lease.StartDate).Date.AddYears(3);

    public static DateTime ResponseDeadline(LeaseRenewalNotification notice, bool landlord)
    {
        var days = landlord ? notice.LandlordNoticeDays : notice.TenantNoticeDays;
        return days <= 0 ? notice.DeadlineDate.Date : notice.DeadlineDate.Date.AddDays(
            Math.Max(notice.LandlordNoticeDays, notice.TenantNoticeDays) - days);
    }

    public static void Renew(Lease lease)
    {
        // A deposit issue cannot extinguish silent renewal. Validate it on the landlord response.
        // Keep the original commencement date for billing, tax and arrears history.
        lease.RenewalDate = lease.EndDate;
        lease.EndDate = lease.EndDate.AddMonths(RenewalMonths(lease));
        lease.UpdatedAt = DateTime.UtcNow;
    }

    private static (DateTime Start, int Months) CurrentTerm(Lease lease, DateTime now)
    {
        if (lease.RenewalDate == null || now.Date < lease.StartDate.Date.AddMonths(lease.DurationMonths))
            return (lease.StartDate.Date, lease.DurationMonths);
        var months = RenewalMonths(lease);
        var start = lease.RenewalDate.Value.Date;
        return (start > now.Date ? start.AddMonths(-months) : start, months);
    }

    public static int GetTenantDenunciaNoticeDays(Lease lease, DateTime? asOfUtc = null, bool landlordOpposed = false)
    {
        var now = asOfUtc ?? DateTime.UtcNow;
        if (landlordOpposed) return 30;
        if (lease.IsOpenEnded) return now.Date < lease.StartDate.Date.AddYears(1) ? 60 : 120;
        return CurrentTerm(lease, now).Months >= 12 ? 120 : 60;
    }

    public static DateTime GetTenantDenunciaEarliestEligibilityDate(Lease lease, bool landlordOpposed = false, DateTime? asOf = null)
    {
        if (landlordOpposed) return lease.StartDate.Date;
        if (lease.IsOpenEnded) return lease.StartDate.Date.AddMonths(OpenEndedMinimumMonths);
        var (start, months) = CurrentTerm(lease, asOf ?? DateTime.UtcNow);
        return months % 3 == 0 ? start.AddMonths(months / 3)
            : start.AddDays(Math.Ceiling((start.AddMonths(months) - start).TotalDays / 3));
    }

    public static DateTime MonthEnd(DateTime day) =>
        new(day.Year, day.Month, DateTime.DaysInMonth(day.Year, day.Month), 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Valida denúncia antecipada pelo inquilino:
    /// - Prazo certo (Art. 1098.º CC): após 1/3 da duração do contrato.
    /// - Duração indeterminada / sem prazo (Art. 1100.º n.º 1 CC): após 6 meses de duração efetiva, com 60 ou 120 dias de pré-aviso.
    /// </summary>
    public static void ValidateEarlyTermination(Lease lease, Guid userId, bool landlordOpposed = false, DateTime? asOf = null)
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

        var today = asOf ?? LeaseDecisionPolicy.Today;
        var earliestDate = GetTenantDenunciaEarliestEligibilityDate(lease, landlordOpposed, today);
        if (today < earliestDate)
        {
            if (lease.IsOpenEnded)
                throw new InvalidOperationException(
                    $"Nos termos do Art. 1100.º n.º 1 do Código Civil, num contrato de duração indeterminada a denúncia pelo inquilino só é possível após 6 meses de duração (a partir de {earliestDate:dd/MM/yyyy}), com pré-aviso de {GetTenantDenunciaNoticeDays(lease)} dias.");

            throw new InvalidOperationException(
                $"Nos termos do Art. 1098.º do CC, a denúncia só é possível após {earliestDate:dd/MM/yyyy} (1/3 da duração do contrato).");
        }
    }

    /// <summary>
    /// Valida denúncia de contrato de duração indeterminada pelo inquilino com verificação do pré-aviso mínimo de 60 ou 120 dias (CC art. 1100.º n.º 1).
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

        var minNoticeDate = now.Date.AddDays(GetTenantDenunciaNoticeDays(lease, now));
        if (proposedTerminationDate.ToUniversalTime().Date < minNoticeDate)
            throw new ArgumentException(
                $"Nos termos do Art. 1100.º n.º 1 do Código Civil, a denúncia pelo inquilino exige um pré-aviso mínimo de {GetTenantDenunciaNoticeDays(lease, now)} dias (data mínima: {minNoticeDate:dd/MM/yyyy}).");
    }

    /// <summary>
    /// Valida a renovação de um contrato: a caução tem de continuar a respeitar o
    /// limite legal de 2 rendas mensais (Art. 1076.º n.º 2 do CC, Lei 24-D/2022).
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
            || (!lease.GuarantorUserId.HasValue && lease.GuarantorRecordId == userId);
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
