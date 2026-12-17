using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

public class LeaseValidatorTests
{
    // --- ValidateInitiate ---

    [Fact]
    public void ValidateInitiate_AcceptedStatus_FutureDate_DoesNotThrow()
    {
        LeaseValidator.ValidateInitiate(
            (int)ApplicationStatus.Accepted,
            DateTime.UtcNow.AddDays(7));
    }

    [Fact]
    public void ValidateInitiate_NotAcceptedStatus_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateInitiate(
                (int)ApplicationStatus.Pending,
                DateTime.UtcNow.AddDays(7)));
    }

    [Fact]
    public void ValidateInitiate_PastDate_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            LeaseValidator.ValidateInitiate(
                (int)ApplicationStatus.Accepted,
                DateTime.UtcNow.AddDays(-1)));
    }

    [Fact]
    public void ValidateInitiate_TodayDate_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            LeaseValidator.ValidateInitiate(
                (int)ApplicationStatus.Accepted,
                DateTime.UtcNow.Date));
    }

    // --- ValidateConfirmStartDate ---

    private Lease CreateTestLease(LeaseStatus status = LeaseStatus.Pending)
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        return new Lease
        {
            Id = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            TenantId = tenantId,
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid(),
            Status = status,
            MonthlyRent = 500m,
            DurationMonths = 12,
            StartDate = DateTime.UtcNow.AddDays(30),
            EndDate = DateTime.UtcNow.AddDays(30).AddMonths(12),
            ContractType = "Official"
        };
    }

    [Fact]
    public void ValidateConfirmStartDate_PendingLease_Tenant_FutureDate_DoesNotThrow()
    {
        var lease = CreateTestLease(LeaseStatus.Pending);
        LeaseValidator.ValidateConfirmStartDate(lease, lease.TenantId, DateTime.UtcNow.AddDays(30));
    }

    [Fact]
    public void ValidateConfirmStartDate_NotPending_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.Active);
        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateConfirmStartDate(lease, lease.TenantId, DateTime.UtcNow.AddDays(30)));
    }

    [Fact]
    public void ValidateConfirmStartDate_UnauthorizedUser_ThrowsUnauthorizedAccessException()
    {
        var lease = CreateTestLease(LeaseStatus.Pending);
        Assert.Throws<UnauthorizedAccessException>(() =>
            LeaseValidator.ValidateConfirmStartDate(lease, Guid.NewGuid(), DateTime.UtcNow.AddDays(30)));
    }

    [Fact]
    public void ValidateConfirmStartDate_PastDate_ThrowsArgumentException()
    {
        var lease = CreateTestLease(LeaseStatus.Pending);
        Assert.Throws<ArgumentException>(() =>
            LeaseValidator.ValidateConfirmStartDate(lease, lease.TenantId, DateTime.UtcNow.AddDays(-1)));
    }

    [Fact]
    public void ValidateConfirmStartDate_TodayUtcDate_DoesNotThrow()
    {
        var lease = CreateTestLease(LeaseStatus.Pending);
        // Date-only start values are parsed as local midnight; on a UTC+1 host "tomorrow" lands
        // on today (UTC). A lease starting later today (UTC) is valid and must not be rejected.
        LeaseValidator.ValidateConfirmStartDate(lease, lease.TenantId, DateTime.UtcNow.Date);
    }

    [Fact]
    public void ValidateConfirmStartDate_Yesterday_ThrowsArgumentException()
    {
        var lease = CreateTestLease(LeaseStatus.Pending);
        Assert.Throws<ArgumentException>(() =>
            LeaseValidator.ValidateConfirmStartDate(lease, lease.TenantId, DateTime.UtcNow.Date.AddDays(-1)));
    }

    // --- ValidateCounterProposeStartDate ---

    [Fact]
    public void ValidateCounterProposeStartDate_PendingLease_Landlord_FutureDate_DoesNotThrow()
    {
        var lease = CreateTestLease(LeaseStatus.Pending);
        LeaseValidator.ValidateCounterProposeStartDate(lease, lease.LandlordId, DateTime.UtcNow.AddDays(45));
    }

    [Fact]
    public void ValidateCounterProposeStartDate_NotPending_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateCounterProposeStartDate(lease, lease.LandlordId, DateTime.UtcNow.AddDays(45)));
    }

    // --- ValidateRequestSignature ---

    [Fact]
    public void ValidateRequestSignature_ValidOfficialLease_DoesNotThrow()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Official";
        LeaseValidator.ValidateRequestSignature(lease, lease.LandlordId, "+351912345678");
    }

    [Fact]
    public void ValidateRequestSignature_NotAwaitingSignatures_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.Pending);
        lease.ContractType = "Official";
        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateRequestSignature(lease, lease.LandlordId, "+351912345678"));
    }

    [Fact]
    public void ValidateRequestSignature_InformalContract_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Informal";
        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateRequestSignature(lease, lease.LandlordId, "+351912345678"));
    }

    [Fact]
    public void ValidateRequestSignature_InvalidPhoneNumber_ThrowsArgumentException()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Official";
        Assert.Throws<ArgumentException>(() =>
            LeaseValidator.ValidateRequestSignature(lease, lease.LandlordId, "invalid"));
    }

    [Fact]
    public void ValidateRequestSignature_LandlordAlreadySigned_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Official";
        lease.LandlordSigned = true;
        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateRequestSignature(lease, lease.LandlordId, "+351912345678"));
    }

    [Fact]
    public void ValidateRequestSignature_TenantAlreadySigned_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Official";
        lease.TenantSigned = true;
        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateRequestSignature(lease, lease.TenantId, "+351912345678"));
    }

    [Fact]
    public void ValidateRequestSignature_UnauthorizedUser_ThrowsUnauthorizedAccessException()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Official";
        Assert.Throws<UnauthorizedAccessException>(() =>
            LeaseValidator.ValidateRequestSignature(lease, Guid.NewGuid(), "+351912345678"));
    }

    [Fact]
    public void ValidateRequestSignature_TenantBeforeLandlord_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Official";
        lease.Signatures.AddRange(new[]
        {
            new LeaseSignature { Id = Guid.NewGuid(), LeaseId = lease.Id, UserId = lease.LandlordId, Role = LeaseSignatoryRole.Landlord, SequenceOrder = 1 },
            new LeaseSignature { Id = Guid.NewGuid(), LeaseId = lease.Id, UserId = lease.TenantId, Role = LeaseSignatoryRole.Tenant, SequenceOrder = 2 }
        });

        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateRequestSignature(lease, lease.TenantId, "+351912345678"));
    }

    // --- ValidateConfirmSignature ---

    [Fact]
    public void ValidateConfirmSignature_AwaitingSignatures_Participant_DoesNotThrow()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        LeaseValidator.ValidateConfirmSignature(lease, lease.TenantId);
    }

    [Fact]
    public void ValidateConfirmSignature_NotAwaitingSignatures_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.Pending);
        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateConfirmSignature(lease, lease.TenantId));
    }

    [Fact]
    public void ValidateConfirmSignature_CoTenantBeforeTenant_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        var coTenantId = Guid.NewGuid();
        lease.CoTenantId = coTenantId;
        lease.Signatures.AddRange(new[]
        {
            new LeaseSignature { Id = Guid.NewGuid(), LeaseId = lease.Id, UserId = lease.LandlordId, Role = LeaseSignatoryRole.Landlord, SequenceOrder = 1, Signed = true },
            new LeaseSignature { Id = Guid.NewGuid(), LeaseId = lease.Id, UserId = lease.TenantId, Role = LeaseSignatoryRole.Tenant, SequenceOrder = 2 },
            new LeaseSignature { Id = Guid.NewGuid(), LeaseId = lease.Id, UserId = coTenantId, Role = LeaseSignatoryRole.CoTenant, SequenceOrder = 3 }
        });

        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateConfirmSignature(lease, coTenantId));
    }

    // --- ValidateAcceptTerms ---

    [Fact]
    public void ValidateAcceptTerms_InformalLease_AwaitingSignatures_DoesNotThrow()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Informal";
        LeaseValidator.ValidateAcceptTerms(lease, lease.LandlordId);
    }

    [Fact]
    public void ValidateAcceptTerms_OfficialLease_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Official";
        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateAcceptTerms(lease, lease.TenantId));
    }

    [Fact]
    public void ValidateAcceptTerms_LandlordAlreadyAccepted_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Informal";
        lease.LandlordSigned = true;
        lease.TermAcceptances.Add(new TrustRent.Modules.Leasing.Models.LeaseTermAcceptance
        {
            Id = Guid.NewGuid(),
            LeaseId = lease.Id,
            UserId = lease.LandlordId,
            Role = TrustRent.Shared.Models.LeaseSignatoryRole.Landlord
        });
        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateAcceptTerms(lease, lease.LandlordId));
    }

    [Fact]
    public void ValidateAcceptTerms_TenantBeforeLandlord_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.AwaitingSignatures);
        lease.ContractType = "Informal";
        lease.Signatures.AddRange(new[]
        {
            new LeaseSignature { Id = Guid.NewGuid(), LeaseId = lease.Id, UserId = lease.LandlordId, Role = LeaseSignatoryRole.Landlord, SequenceOrder = 1 },
            new LeaseSignature { Id = Guid.NewGuid(), LeaseId = lease.Id, UserId = lease.TenantId, Role = LeaseSignatoryRole.Tenant, SequenceOrder = 2 }
        });

        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateAcceptTerms(lease, lease.TenantId));
    }

    // --- ValidateCancel ---

    [Fact]
    public void ValidateCancel_PendingLease_Participant_DoesNotThrow()
    {
        var lease = CreateTestLease(LeaseStatus.Pending);
        LeaseValidator.ValidateCancel(lease, lease.TenantId);
    }

    [Fact]
    public void ValidateCancel_ActiveLease_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.Active);
        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateCancel(lease, lease.TenantId));
    }

    [Fact]
    public void ValidateCancel_AlreadyCancelled_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.Cancelled);
        Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateCancel(lease, lease.TenantId));
    }

    [Fact]
    public void ValidateCancel_UnauthorizedUser_ThrowsUnauthorizedAccessException()
    {
        var lease = CreateTestLease(LeaseStatus.Pending);
        Assert.Throws<UnauthorizedAccessException>(() =>
            LeaseValidator.ValidateCancel(lease, Guid.NewGuid()));
    }

    // --- ValidateDepositCap (Art. 1076.º n.º 2 do CC, Lei 56/2023) ---

    [Fact]
    public void ValidateDepositCap_TwoAndHalfTimesRent_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            LeaseValidator.ValidateDepositCap(500m, 1250m));
        Assert.Contains("1076", ex.Message);
        Assert.Contains("2 rendas mensais", ex.Message);
    }

    [Fact]
    public void ValidateDepositCap_ExactlyTwoTimesRent_DoesNotThrow()
    {
        LeaseValidator.ValidateDepositCap(500m, 1000m);
    }

    [Fact]
    public void ValidateDepositCap_BelowTwoTimesRent_DoesNotThrow()
    {
        LeaseValidator.ValidateDepositCap(500m, 999.99m);
    }

    [Fact]
    public void ValidateDepositCap_NullDeposit_DoesNotThrow()
    {
        LeaseValidator.ValidateDepositCap(500m, null);
    }

    [Fact]
    public void ValidateRenewal_DepositAboveCap_Landlord_ThrowsArgumentException()
    {
        var lease = CreateTestLease(LeaseStatus.Active);
        lease.MonthlyRent = 500m;
        lease.Deposit = 1250m;

        Assert.Throws<ArgumentException>(() => LeaseValidator.ValidateRenewal(lease, lease.LandlordId));
    }

    [Fact]
    public void ValidateRenewal_DepositAboveCap_Tenant_DoesNotThrow()
    {
        var lease = CreateTestLease(LeaseStatus.Active);
        lease.MonthlyRent = 500m;
        lease.Deposit = 1250m;

        LeaseValidator.ValidateRenewal(lease, lease.TenantId);
    }

    [Fact]
    public void ValidateRenewal_DepositWithinCap_Landlord_DoesNotThrow()
    {
        var lease = CreateTestLease(LeaseStatus.Active);
        lease.MonthlyRent = 500m;
        lease.Deposit = 1000m;

        LeaseValidator.ValidateRenewal(lease, lease.LandlordId);
    }

    // --- B4: Duração, clamp 30 anos, default 5 anos, contratos sem prazo (CC arts. 1094.º, 1095.º, 1100.º) ---

    [Fact]
    public void NormalizeFixedTermDurationMonths_Zero_DefaultsTo60Months()
    {
        Assert.Equal(60, LeaseValidator.NormalizeFixedTermDurationMonths(0));
    }

    [Fact]
    public void NormalizeFixedTermDurationMonths_Above360_ClampsTo360Months()
    {
        Assert.Equal(360, LeaseValidator.NormalizeFixedTermDurationMonths(480));
    }

    [Fact]
    public void NormalizeFixedTermDurationMonths_Negative_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() => LeaseValidator.NormalizeFixedTermDurationMonths(-1));
        Assert.Contains("negativa", ex.Message);
    }

    [Fact]
    public void ValidateInitiate_PermanentHousingUnder12Months_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            LeaseValidator.ValidateInitiate(
                (int)ApplicationStatus.Accepted,
                DateTime.UtcNow.AddDays(7),
                durationMonths: 6,
                leaseRegime: LeaseRegime.PermanentHousing));
    }

    [Fact]
    public void ValidateInitiate_OpenEnded_AllowsZeroDuration()
    {
        LeaseValidator.ValidateInitiate(
            (int)ApplicationStatus.Accepted,
            DateTime.UtcNow.AddDays(7),
            durationMonths: 0,
            leaseRegime: LeaseRegime.OpenEnded,
            isOpenEnded: true);
    }

    [Fact]
    public void ValidateEarlyTermination_OpenEndedBefore6Months_ThrowsInvalidOperationException()
    {
        var lease = CreateTestLease(LeaseStatus.Active);
        lease.LeaseRegime = LeaseRegime.OpenEnded;
        lease.DurationMonths = 0;
        lease.StartDate = DateTime.UtcNow.AddMonths(-3);
        lease.EndDate = Lease.OpenEndedSentinelEndDate;

        var ex = Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateEarlyTermination(lease, lease.TenantId));
        Assert.Contains("1100", ex.Message);
    }

    [Fact]
    public void ValidateEarlyTermination_OpenEndedAfter6Months_DoesNotThrow()
    {
        var lease = CreateTestLease(LeaseStatus.Active);
        lease.LeaseRegime = LeaseRegime.OpenEnded;
        lease.DurationMonths = 0;
        lease.StartDate = DateTime.UtcNow.AddMonths(-7);
        lease.EndDate = Lease.OpenEndedSentinelEndDate;

        LeaseValidator.ValidateEarlyTermination(lease, lease.TenantId);
        Assert.Equal(60, LeaseValidator.GetTenantDenunciaNoticeDays(lease));
    }

    [Fact]
    public void ValidateTenantOpenEndedDenuncia_With120DaysNotice_DoesNotThrow()
    {
        var now = DateTime.UtcNow;
        var lease = CreateTestLease(LeaseStatus.Active);
        lease.LeaseRegime = LeaseRegime.OpenEnded;
        lease.DurationMonths = 0;
        lease.StartDate = now.AddMonths(-14);
        lease.EndDate = Lease.OpenEndedSentinelEndDate;

        LeaseValidator.ValidateTenantOpenEndedDenuncia(lease, lease.TenantId, now.AddDays(120), now);
    }

    [Fact]
    public void ValidateTenantOpenEndedDenuncia_WithLessThan120DaysNotice_ThrowsArgumentException()
    {
        var now = DateTime.UtcNow;
        var lease = CreateTestLease(LeaseStatus.Active);
        lease.LeaseRegime = LeaseRegime.OpenEnded;
        lease.DurationMonths = 0;
        lease.StartDate = now.AddMonths(-14);
        lease.EndDate = Lease.OpenEndedSentinelEndDate;

        var ex = Assert.Throws<ArgumentException>(() =>
            LeaseValidator.ValidateTenantOpenEndedDenuncia(lease, lease.TenantId, now.AddDays(90), now));
        Assert.Contains("1100", ex.Message);
        Assert.Contains("120", ex.Message);
    }

    // --- B5: Licença de utilização no início de contratos oficiais (CC art. 1070.º) ---

    [Fact]
    public void ValidateUsageLicense_OfficialWithoutLicenseAndWithoutExemption_ThrowsInvalidOperationException()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            LeaseValidator.ValidateUsageLicense(true, null, "2020-01-01", "CML", false));
        Assert.Contains("1070", ex.Message);
    }

    [Fact]
    public void ValidateUsageLicense_OfficialWithPre1951Exemption_DoesNotThrow()
    {
        LeaseValidator.ValidateUsageLicense(true, null, null, null, true);
    }

    [Fact]
    public void ValidateUsageLicense_OfficialWithCompleteLicense_DoesNotThrow()
    {
        LeaseValidator.ValidateUsageLicense(true, "LU-123/2020", "2020-01-15", "CML", false);
    }

    [Fact]
    public void ValidateUsageLicense_InformalWithoutLicense_DoesNotThrow()
    {
        LeaseValidator.ValidateUsageLicense(false, null, null, null, false);
    }

    // --- A3: Teto de 2% em novos contratos (Art. 34.º Lei 56/2023) ---

    [Fact]
    public void ValidateNewContractRentCap_Within2Percent_DoesNotThrow()
    {
        LeaseValidator.ValidateNewContractRentCap(1020m, 1000m, 1.0m);
    }

    [Fact]
    public void ValidateNewContractRentCap_Exceeds2Percent_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            LeaseValidator.ValidateNewContractRentCap(1021m, 1000m, 1.0m));
        Assert.Contains("34.º", ex.Message);
        Assert.Contains("56/2023", ex.Message);
    }

    // --- B1: LeaseRegime parse-at-boundary e validação tipada ---

    [Theory]
    [InlineData("PermanentHousing", LeaseRegime.PermanentHousing)]
    [InlineData("NonPermanentHousing", LeaseRegime.NonPermanentHousing)]
    [InlineData("OpenEnded", LeaseRegime.OpenEnded)]
    [InlineData("permanenthousing", LeaseRegime.PermanentHousing)]
    [InlineData(" OpenEnded ", LeaseRegime.OpenEnded)]
    public void LeaseRegimeExtensions_Parse_ValidValues_ReturnsEnum(string input, LeaseRegime expected)
    {
        Assert.True(LeaseRegimeExtensions.TryParse(input, out var parsed));
        Assert.Equal(expected, parsed);
        Assert.Equal(expected, LeaseRegimeExtensions.Parse(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("InvalidRegime")]
    [InlineData("999")]
    [InlineData("0")]
    public void LeaseRegimeExtensions_Parse_InvalidValues_RejectedWithArgumentException(string? input)
    {
        Assert.False(LeaseRegimeExtensions.TryParse(input, out _));
        Assert.Throws<ArgumentException>(() => LeaseRegimeExtensions.Parse(input));
    }

    [Fact]
    public void ValidateInitiate_UndefinedLeaseRegimeEnum_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            LeaseValidator.ValidateInitiate(
                (int)ApplicationStatus.Accepted,
                DateTime.UtcNow.AddDays(7),
                durationMonths: 12,
                leaseRegime: (LeaseRegime)999));
        Assert.Contains("inválido", ex.Message);
    }

    [Theory]
    [InlineData("2018-10-06", false)]
    [InlineData("2018-10-07", true)]
    [InlineData("2023-10-06", true)]
    [InlineData("2023-10-07", false)]
    [InlineData("2026-01-01", false)]
    public void InitialRentLimit_UsesFixedExecutionWindow(string date, bool qualifies)
        => Assert.Equal(qualifies, InitialRentLimit.QualifyingContract(DateTime.Parse(date)));

    [Theory]
    [InlineData("Lisboa", "T2", 1150)]
    [InlineData("Porto", "T2", 1000)]
    [InlineData("Sintra", "T6", 1175)]
    [InlineData("Coimbra", "T3", 700)]
    [InlineData("Leiria", "T4", 600)]
    [InlineData("Abrantes", "T0", 200)]
    public void InitialRentLimit_SelectsAnnexBand(string municipality, string typology, int limit)
        => Assert.Equal((decimal)limit, InitialRentLimit.GeneralLimit(municipality, null, typology));

    [Fact]
    public void NoticeDays_ChangeAtOneYearAndAfterLandlordOpposition()
    {
        var lease = CreateTestLease(LeaseStatus.Active);
        lease.StartDate = new DateTime(2025, 1, 1);
        lease.LeaseRegime = LeaseRegime.OpenEnded;
        Assert.Equal(60, LeaseValidator.GetTenantDenunciaNoticeDays(lease, new DateTime(2025, 12, 31)));
        Assert.Equal(120, LeaseValidator.GetTenantDenunciaNoticeDays(lease, new DateTime(2026, 1, 1)));
        lease.LeaseRegime = LeaseRegime.PermanentHousing;
        Assert.Equal(30, LeaseValidator.GetTenantDenunciaNoticeDays(lease, landlordOpposed: true));
    }

    [Fact]
    public void ContractEnergyCertificate_RequiresNumberClassAndCurrentValidity()
    {
        var today = DateTime.UtcNow.Date;
        LeaseValidator.ValidateEnergyCertificate("SCE-123", "B", today);
        Assert.Throws<InvalidOperationException>(() => LeaseValidator.ValidateEnergyCertificate(null, "B", today));
        Assert.Throws<InvalidOperationException>(() => LeaseValidator.ValidateEnergyCertificate("SCE-123", " ", today));
        Assert.Throws<InvalidOperationException>(() => LeaseValidator.ValidateEnergyCertificate("SCE-123", "B", today.AddDays(-1)));
        Assert.Throws<InvalidOperationException>(() => LeaseValidator.ValidateEnergyCertificate("SCE-123", "B", null));
    }
}
