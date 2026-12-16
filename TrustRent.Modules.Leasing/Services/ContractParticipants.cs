using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Modules.Leasing.Services;

public static class ContractParticipants
{
    public static bool NeedsGuarantee(Lease lease) => lease.ContractType == "Official" &&
        (lease.GuarantorUserId.HasValue || lease.GuarantorRecordId.HasValue);

    public static void CheckLimit(Lease lease, decimal? limit, DateOnly? through)
    {
        if (!NeedsGuarantee(lease))
        {
            if (limit != null || through != null) throw new ArgumentException("Não há fiança nesta modalidade.");
            return;
        }
        if (limit is null or <= 0 or > 9999999999.99m || decimal.Round(limit.Value, 2) != limit ||
            through == null || through < DateOnly.FromDateTime(lease.StartDate) ||
            (!lease.IsOpenEnded && through >= DateOnly.FromDateTime(lease.EndDate)))
            throw new ArgumentException("Indica o limite total em euros e o último dia de cobertura dentro do prazo inicial.");
        if (lease.GuaranteeLimit.HasValue && (lease.GuaranteeLimit != limit || lease.GuaranteeThrough != through))
            throw new InvalidOperationException("A proposta de fiança já foi registada. Atualiza a candidatura.");
    }

    public static async Task<(AdditionalParty? CoTenant, AdditionalParty? Guarantor)> ResolveAsync(
        Lease lease, ApplicationContext app, IUserService users)
    {
        if (lease.CoTenantId != app.CoTenantUserId || lease.GuarantorUserId != app.GuarantorUserId ||
            lease.GuarantorRecordId != app.GuarantorRecordId)
            throw new InvalidOperationException("Os intervenientes da candidatura mudaram. Revê o processo.");

        async Task<AdditionalParty> Profile(Guid id)
        {
            var profile = await users.GetProfileAsync(id);
            if (string.IsNullOrWhiteSpace(profile?.Name) || string.IsNullOrWhiteSpace(profile.Nif) ||
                string.IsNullOrWhiteSpace(profile.Address) || string.IsNullOrWhiteSpace(profile.Email))
                throw new InvalidOperationException("Faltam dados de identificação, email ou morada de um interveniente.");
            return new(profile.Name.Trim(), profile.Nif, $"{profile.Address} {profile.PostalCode}".Trim());
        }

        AdditionalParty? coTenant = lease.CoTenantId is Guid co ? await Profile(co) : null;
        AdditionalParty? guarantor = null;
        if (lease.GuarantorUserId is Guid id) guarantor = await Profile(id);
        else if (lease.GuarantorRecordId.HasValue)
        {
            if (string.IsNullOrWhiteSpace(app.GuarantorGuestName) || string.IsNullOrWhiteSpace(app.GuarantorGuestEmail)
                || string.IsNullOrWhiteSpace(app.GuarantorGuestAddress))
                throw new InvalidOperationException("O fiador convidado tem de preencher o nome, o email e a morada.");
            guarantor = new(app.GuarantorGuestName.Trim(), null, app.GuarantorGuestAddress.Trim());
        }
        return (coTenant, guarantor);
    }
}
