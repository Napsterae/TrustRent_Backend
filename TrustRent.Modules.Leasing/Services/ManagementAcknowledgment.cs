using System.Globalization;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.DTOs;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class ManagementAcknowledgment
{
    public static async Task<string> BuildAsync(Lease lease, ApplicationContext property, IUserService users)
    {
        var people = new List<string>();
        foreach (var signer in lease.Signatures.OrderBy(s => s.SequenceOrder))
        {
            var role = signer.Role switch
            {
                LeaseSignatoryRole.Landlord => "Senhorio",
                LeaseSignatoryRole.Tenant => "Arrendatário",
                LeaseSignatoryRole.CoTenant => "Coarrendatário",
                LeaseSignatoryRole.Guarantor => "Interveniente indicado como fiador",
                _ => throw new InvalidOperationException("Interveniente desconhecido.")
            };
            var name = signer.Role == LeaseSignatoryRole.Guarantor && lease.GuarantorUserId == null
                ? property.GuarantorGuestName : (await users.GetProfileAsync(signer.UserId))?.Name;
            people.Add(string.IsNullOrWhiteSpace(name) ? role : $"{role} · {name.Trim().ReplaceLineEndings(" ")}");
        }
        return Build(lease, property, people);
    }

    public static string Build(Lease lease, ApplicationContext property, IEnumerable<string> people)
    {
        var pt = CultureInfo.GetCultureInfo("pt-PT");
        string Money(decimal amount) => amount.ToString("C2", pt);
        var address = string.Join(", ", new[] { property.Street, property.DoorNumber, property.PostalCode, property.Parish,
            property.Municipality, property.District }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
        var purpose = (lease.HousingPurpose ?? lease.LeaseRegime) == LeaseRegime.NonPermanentHousing
            ? $"Habitação não permanente · {lease.TemporaryPurpose}" : "Habitação permanente";
        var term = lease.IsOpenEnded ? "Duração indeterminada, sem data de termo." :
            $"{lease.DurationMonths} meses, até {lease.EndDate.AddDays(-1):dd/MM/yyyy}, inclusive. " +
            (lease.AllowsRenewal ? $"Renovação prevista por períodos de {LeaseValidator.RenewalMonths(lease)} meses, salvo oposição válida."
                                 : "Sem renovação automática.");
        var firstRegular = lease.StartDate.AddMonths(RentSchedule.FirstRegularIndex(lease));
        var next = RentSchedule.IsBillable(lease, firstRegular)
            ? $"Próxima renda prevista em {RentSchedule.DueDate(lease, firstRegular):dd/MM/yyyy}."
            : "O pagamento inicial cobre todas as rendas do prazo inicial.";
        var advances = lease.AdvanceRentMonths * lease.MonthlyRent;
        var deposit = lease.Deposit ?? 0;
        var allocation = RentSchedule.Allocation(lease);
        var sections = new List<string>
        {
            $"WeKaza · Confirmação de gestão sem minuta · {lease.Id}",
            "Confirmo os dados para gerir pagamentos, manutenção, comunicações e avaliações na WeKaza. Esta confirmação não substitui o contrato de arrendamento por escrito, não é uma assinatura digital e não constitui uma fiança. A formalização do arrendamento e de eventuais garantias cabe às partes.",
            "1. Intervenientes e imóvel\n" + string.Join("\n", people) + $"\n{address}" +
                (string.IsNullOrWhiteSpace(property.PropertyFraction) ? "" : $" · Fração {property.PropertyFraction}") +
                (string.IsNullOrWhiteSpace(property.EnergyCertificateNumber) ? "" : $"\nCertificado energético {property.EnergyCertificateNumber} · Classe {property.EnergyClass}"),
            $"2. Finalidade e prazo\n{purpose}. Início previsto em {lease.StartDate:dd/MM/yyyy}. {term}",
            $"3. Pagamentos\nRenda mensal de {Money(lease.MonthlyRent)}. A primeira renda integra o pagamento inicial. As seguintes estão previstas para o dia {lease.StartDate.Day} de cada mês ou o último dia de um mês mais curto. {next}\n" +
            $"Caução de {Money(deposit)}. Rendas antecipadas · {lease.AdvanceRentMonths} ({Money(advances)}). " +
            (allocation == null ? "" : $"{allocation}. Estes valores não voltam a ser cobrados. ") +
            $"Total inicial de {Money(lease.MonthlyRent + advances + deposit)}." +
            (lease.CoTenantId == null ? "" : " Os valores referem-se ao arrendamento no seu conjunto e não a cada arrendatário."),
            $"4. Despesas previstas\nCondomínio · {lease.CondominiumFeesPaidBy}\nÁgua · {lease.WaterPaidBy}\nEletricidade · {lease.ElectricityPaidBy}\nGás e internet · {lease.GasPaidBy}",
            "5. Conservação e entrega\nAs partes registam o estado do imóvel à entrega das chaves, comunicam anomalias e documentam obras e encargos. Conferem os valores em dívida e já pagos e fundamentam eventuais deduções à caução. A WeKaza não decide a quem pertencem valores em litígio." +
            (lease.HandoverDays is int days ? "\n" + HandoverPolicy.Terms(days) : ""),
            "6. Comunicações e alterações\n" + RentalDeclaration.Communications + " A denúncia, a oposição à renovação e a resolução seguem as formas e os prazos aplicáveis. Quando a lei permite a cessação por iniciativa de uma das partes, esta não depende da aceitação da outra. Um registo na aplicação não altera o contrato nem substitui uma comunicação legal.",
            "7. Responsabilidade pelos dados\nO senhorio responde pela legitimidade para arrendar e pelas informações que presta sobre o imóvel e a renda. A confirmação dos outros intervenientes não certifica estes elementos." +
            (lease.RentDeclarationId is Guid id ? $" Referência da declaração do senhorio — {id}." : ""),
            "8. Gestão e responsabilidade\nO senhorio escolhe o inquilino. Cada interveniente deve verificar a exatidão dos seus dados. A WeKaza não garante o pagamento da renda. Durante a gestão, os pagamentos de renda são processados pelos meios disponibilizados na WeKaza. Encerrar a gestão não termina o arrendamento. Se a gestão terminar ou a plataforma ficar indisponível, as partes devem acordar por escrito como continuar a pagar e verificar os movimentos em curso. Mantêm-se as obrigações legais e fiscais."
        };
        return string.Join("\n\n", sections);
    }
}
