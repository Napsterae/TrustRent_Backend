using TrustRent.Shared.Contracts.DTOs;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Mappers;

public static class LeaseMappers
{
    public static LeaseDto ToDto(this Lease lease)
    {
        return new LeaseDto
        {
            Id = lease.Id,
            PropertyId = lease.PropertyId,
            TenantId = lease.TenantId,
            LandlordId = lease.LandlordId,
            ApplicationId = lease.ApplicationId,
            CoTenantId = lease.CoTenantId,
            GuarantorUserId = lease.GuarantorUserId,
            GuarantorRecordId = lease.GuarantorRecordId,
            RequiredSignaturesCount = lease.RequiredSignaturesCount,
            StartDate = lease.StartDate,
            EndDate = lease.IsOpenEnded ? null : lease.EndDate,
            DurationMonths = lease.DurationMonths,
            IsOpenEnded = lease.IsOpenEnded,
            DurationType = lease.IsOpenEnded ? "OpenEnded" : "FixedTerm",
            AllowsRenewal = !lease.IsOpenEnded && lease.AllowsRenewal,
            RenewalDate = lease.RenewalDate,
            MonthlyRent = lease.MonthlyRent,
            Deposit = lease.Deposit,
            AdvanceRentMonths = lease.AdvanceRentMonths,
            LeaseRegime = lease.LeaseRegime,
            ContractType = lease.ContractType,
            CondominiumFeesPaidBy = lease.CondominiumFeesPaidBy,
            WaterPaidBy = lease.WaterPaidBy,
            ElectricityPaidBy = lease.ElectricityPaidBy,
            GasPaidBy = lease.GasPaidBy,
            ContractFilePath = lease.ContractFilePath,
            ContractGeneratedAt = lease.ContractGeneratedAt,
            ContractSignedAt = lease.ContractSignedAt,
            LandlordSigned = lease.LandlordSigned,
            LandlordSignedAt = lease.LandlordSignedAt,
            TenantSigned = lease.TenantSigned,
            TenantSignedAt = lease.TenantSignedAt,
            LandlordSignatureCertSubject = lease.LandlordSignatureCertSubject,
            LandlordSignatureVerified = lease.LandlordSignatureVerified,
            TenantSignatureCertSubject = lease.TenantSignatureCertSubject,
            TenantSignatureVerified = lease.TenantSignatureVerified,
            SignatureProvider = lease.SignatureProvider,
            IsRegisteredWithTaxAuthority = lease.IsRegisteredWithTaxAuthority,
            TaxRegistrationDate = lease.TaxRegistrationDate,
            TaxRegistrationReference = lease.TaxRegistrationReference,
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
