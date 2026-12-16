using System.Globalization;
using TrustRent.Shared.Contracts.DTOs;
using TrustRent.Modules.Leasing.Jobs;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Mappers;

public static class LeaseMappers
{
    public static LeaseDto ToDto(this Lease lease)
    {
        return new LeaseDto
        {
            Id = lease.Id,
            ManagementConfirmations = lease.TermAcceptances.OrderBy(a => a.AcceptedAt)
                .Select(a => new ManagementConfirmationDto(a.Role.ToString(), a.AcceptedAt, a.AcceptedDocumentHash)).ToList(),
            AgreementText = lease.AgreementText,
            AgreementHash = lease.AgreementText == null ? null : RentalDeclaration.Hash(lease.AgreementText),
            PropertyId = lease.PropertyId,
            TenantId = lease.TenantId,
            LandlordId = lease.LandlordId,
            ApplicationId = lease.ApplicationId,
            CoTenantId = lease.CoTenantId,
            GuarantorUserId = lease.GuarantorUserId,
            GuaranteeLimit = lease.GuaranteeLimit,
            GuaranteeThrough = lease.GuaranteeThrough,
            GuarantorRecordId = lease.GuarantorRecordId,
            RequiredSignaturesCount = lease.RequiredSignaturesCount,
            StartDate = lease.StartDate,
            EndDate = lease.IsOpenEnded ? null : lease.EndDate,
            DurationMonths = lease.DurationMonths,
            IsOpenEnded = lease.IsOpenEnded,
            DurationType = lease.IsOpenEnded ? "OpenEnded" : "FixedTerm",
            TemporaryPurpose = lease.TemporaryPurpose,
            AllowsRenewal = !lease.IsOpenEnded && lease.AllowsRenewal,
            RenewalDate = lease.RenewalDate,
            MonthlyRent = lease.MonthlyRent,
            Deposit = lease.Deposit,
            AdvanceRentMonths = lease.AdvanceRentMonths,
            AdvanceAllocation = RentSchedule.Allocation(lease),
            LeaseRegime = lease.LeaseRegime,
            ContractType = lease.ContractType,
            CondominiumFeesPaidBy = lease.CondominiumFeesPaidBy,
            WaterPaidBy = lease.WaterPaidBy,
            ElectricityPaidBy = lease.ElectricityPaidBy,
            GasPaidBy = lease.GasPaidBy,
            ContractFilePath = lease.ContractFilePath,
            ContractGeneratedAt = lease.ContractGeneratedAt,
            ContractSignedAt = lease.ContractSignedAt,
            LandlordSigned = lease.ContractType == "Official" && lease.LandlordSigned,
            LandlordSignedAt = lease.ContractType == "Official" ? lease.LandlordSignedAt : null,
            TenantSigned = lease.ContractType == "Official" && lease.TenantSigned,
            TenantSignedAt = lease.ContractType == "Official" ? lease.TenantSignedAt : null,
            LandlordSignatureCertSubject = lease.LandlordSignatureCertSubject,
            LandlordSignatureVerified = lease.LandlordSignatureVerified,
            TenantSignatureCertSubject = lease.TenantSignatureCertSubject,
            TenantSignatureVerified = lease.TenantSignatureVerified,
            EmbeddedStarted = lease.ExternalSigningRequestId != null,
            SignatureProvider = lease.SignatureProvider,
            IsRegisteredWithTaxAuthority = lease.IsRegisteredWithTaxAuthority,
            TaxRegistrationDate = lease.TaxRegistrationDate,
            TaxRegistrationReference = lease.TaxRegistrationReference,
            TaxRegistrationDeadline = DailyMaintenanceJob.GetTaxRegistrationDeadline(lease.StartDate),
            ImpostoDoSeloAmount = DailyMaintenanceJob.CalculateImpostoDoSelo(lease.MonthlyRent),
            FiscalWarning = !lease.IsRegisteredWithTaxAuthority && lease.ContractType == "Informal"
                ? $"Registo na AT ainda não confirmado na WeKaza: Declaração Modelo 2 e Imposto do Selo ({DailyMaintenanceJob.CalculateImpostoDoSelo(lease.MonthlyRent).ToString("F2", CultureInfo.GetCultureInfo("pt-PT"))}€) devidos até {DailyMaintenanceJob.GetTaxRegistrationDeadline(lease.StartDate).ToString("dd/MM/yyyy", CultureInfo.GetCultureInfo("pt-PT"))} (Portaria n.º 98-A/2015)."
                : null,
            Status = lease.Status.ToString(),
            CreatedAt = lease.CreatedAt,
            UpdatedAt = lease.UpdatedAt,
            History = lease.History?
                .Select(h => new LeaseHistoryDto
                {
                    Id = h.Id,
                    ActorId = h.ActorId,
                    Action = h.Action,
                    Message = h.Message,
                    EventData = h.EventData,
                    CreatedAt = h.CreatedAt
                })
                .OrderBy(h => h.CreatedAt)
                .ToList() ?? new()
        };
    }
}
