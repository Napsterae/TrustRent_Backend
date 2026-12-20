using System.Net;
using System.Text.Json;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using TrustRent.Api.Endpoints;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;
using TrustRent.Shared.Models.DocumentExtraction;

namespace TrustRent.Tests.Api;

public partial class LeaseEndpointsIntegrationTests
{
    [Fact]
    public async Task SignatureStatus_WhenAuthenticated_ReturnsLeaseSignaturePayload()
    {
        var userId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(userId);
        harness.LeaseService
            .Setup(service => service.GetSignatureStatusAsync(leaseId, userId))
            .ReturnsAsync(new LeaseSignatureStatusDto
            {
                LeaseId = leaseId,
                ContractType = "Official",
                LeaseStatus = "PendingTenantSignature",
                RequiredSignaturesCount = 2,
                SignedCount = 1,
                Signatories = new List<LeaseSignatoryDto>
                {
                    new()
                    {
                        UserId = Guid.NewGuid(),
                        Name = "Senhorio",
                        Role = "Landlord",
                        SequenceOrder = 1,
                        Signed = true,
                    },
                    new()
                    {
                        UserId = userId,
                        Name = "Inquilino",
                        Role = "Tenant",
                        SequenceOrder = 2,
                        Signed = false,
                    },
                },
            });

        var response = await harness.Client.GetAsync($"/api/leases/{leaseId}/signature-status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadFromJsonAsync<LeaseSignatureStatusDto>();
        Assert.NotNull(payload);
        Assert.Equal(leaseId, payload.LeaseId);
        Assert.Equal("Official", payload.ContractType);
        Assert.Equal(2, payload.RequiredSignaturesCount);
        Assert.Equal("Inquilino", payload.Signatories.Last().Name);

        harness.LeaseService.Verify(service => service.GetSignatureStatusAsync(leaseId, userId), Times.Once);
    }

    [Fact]
    public async Task SignatureStatus_WhenLeaseIsMissing_ReturnsNotFound()
    {
        var userId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(userId);
        harness.LeaseService
            .Setup(service => service.GetSignatureStatusAsync(leaseId, userId))
            .ReturnsAsync((LeaseSignatureStatusDto?)null);

        var response = await harness.Client.GetAsync($"/api/leases/{leaseId}/signature-status");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task SignatureStatus_WhenServiceRejectsUser_ReturnsForbidden()
    {
        var userId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(userId);
        harness.LeaseService
            .Setup(service => service.GetSignatureStatusAsync(leaseId, userId))
            .ThrowsAsync(new UnauthorizedAccessException("Sem permissão."));

        var response = await harness.Client.GetAsync($"/api/leases/{leaseId}/signature-status");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task SignatureStatus_WhenNoAuthenticatedUser_ReturnsUnauthorized()
    {
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync();

        var response = await harness.Client.GetAsync($"/api/leases/{leaseId}/signature-status");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        harness.LeaseService.Verify(service => service.GetSignatureStatusAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task RenewalResponse_TenantRenewWithExcessiveDeposit_Succeeds()
    {
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(tenantId);
        await harness.SeedLeaseForRenewalAsync(leaseId, landlordId, tenantId, monthlyRent: 500m, deposit: 1250m);

        var response = await harness.Client.PostAsJsonAsync(
            $"/api/leases/{leaseId}/renewal-response",
            new { response = "Renew" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<LeaseRenewalStatusDto>();
        Assert.NotNull(payload);
        Assert.Equal("Renew", payload!.TenantResponse);
        Assert.Null(payload.LandlordResponse);
    }

    [Fact]
    public async Task RenewalResponse_LandlordRenewWithExcessiveDeposit_ReturnsBadRequest()
    {
        var tenantId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(landlordId);
        await harness.SeedLeaseForRenewalAsync(leaseId, landlordId, tenantId, monthlyRent: 500m, deposit: 1250m);

        var response = await harness.Client.PostAsJsonAsync(
            $"/api/leases/{leaseId}/renewal-response",
            new { response = "Renew" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("1076", body);
    }

    [Fact]
    public async Task RequestBreachResolution_MalformedJsonBody_ReturnsBadRequest()
    {
        var userId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(userId);
        using var content = new StringContent("{not valid json", Encoding.UTF8, "application/json");

        var response = await harness.Client.PostAsync(
            $"/api/leases/{leaseId}/request-breach-resolution",
            content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("inválido", body);
        harness.ArrearsService.Verify(
            s => s.RequestBreachResolutionAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<BreachResolutionGround>(), It.IsAny<BreachNotice?>()),
            Times.Never);
    }

    [Fact]
    public async Task RequestBreachResolution_AbsentBody_RejectsMissingFormalNotice()
    {
        var userId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(userId);
        harness.ArrearsService
            .Setup(s => s.RequestBreachResolutionAsync(leaseId, userId, null, It.IsAny<string?>(), It.IsAny<string?>(), false, BreachResolutionGround.ArrearsMonths, null))
            .ThrowsAsync(new InvalidOperationException("Comprovativo em falta."));

        var response = await harness.Client.PostAsync(
            $"/api/leases/{leaseId}/request-breach-resolution",
            content: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        harness.ArrearsService.Verify(
            s => s.RequestBreachResolutionAsync(leaseId, userId, null, It.IsAny<string?>(), It.IsAny<string?>(), false, BreachResolutionGround.ArrearsMonths, null),
            Times.Once);
    }

    [Fact]
    public async Task RequestBreachResolution_ValidJsonBody_ForwardsReason()
    {
        var userId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(userId);
        var notice = new BreachNotice("AR-123", DateOnly.FromDateTime(DateTime.UtcNow));
        harness.ArrearsService
            .Setup(s => s.RequestBreachResolutionAsync(leaseId, userId, "Três rendas em mora", It.IsAny<string?>(), It.IsAny<string?>(), false, BreachResolutionGround.ArrearsMonths, notice))
            .ReturnsAsync(new LeaseTerminationRequest { Id = Guid.NewGuid(), LeaseId = leaseId });

        var response = await harness.Client.PostAsJsonAsync(
            $"/api/leases/{leaseId}/request-breach-resolution",
            new { reason = "Três rendas em mora", notice });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        harness.ArrearsService.Verify(
            s => s.RequestBreachResolutionAsync(leaseId, userId, "Três rendas em mora", It.IsAny<string?>(), It.IsAny<string?>(), false, BreachResolutionGround.ArrearsMonths, notice),
            Times.Once);
    }

    // ── Necessidade de Habitação (Art. 1102.º CC) ──

    [Fact]
    public async Task RequestHousingNeed_WhenLandlordOnOpenEndedLease_CreatesRequestWith6MonthNoticeAnd12RentIndemnity()
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(landlordId);
        await harness.SeedActiveLeaseAsync(leaseId, landlordId, tenantId, 850m,
            leaseRegime: LeaseRegime.OpenEnded, housingPurpose: LeaseRegime.PermanentHousing,
            durationMonths: 0, allowsRenewal: false);

        var response = await harness.Client.PostAsJsonAsync(
            $"/api/leases/{leaseId}/request-housing-need",
            new
            {
                beneficiaryName = "Maria Silva",
                beneficiaryRelation = "Self",
                declaresOwnershipOverTwoYears = true,
                declaresNoOwnHomeOverOneYear = true,
                reason = "Habitação própria"
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.NotNull(payload);
        Assert.Equal(10200m, payload!.RootElement.GetProperty("indemnificationAmount").GetDecimal()); // 12 × 850
        Assert.True(payload.RootElement.GetProperty("indemnificationRequired").GetBoolean());
        Assert.Equal((DateTime.UtcNow.Date.AddMonths(6) - DateTime.UtcNow.Date).Days, payload.RootElement.GetProperty("requiredNoticeDays").GetInt32());
        Assert.Equal("Pending", payload.RootElement.GetProperty("status").GetString());

        var proposed = payload.RootElement.GetProperty("proposedTerminationDate").GetDateTime();
        var expected = DateTime.UtcNow.AddMonths(6);
        Assert.True((proposed - expected).Duration() < TimeSpan.FromDays(2)); // pré-aviso de 6 meses

        var (request, logs) = await harness.GetTerminationStateAsync(leaseId);
        Assert.NotNull(request);
        Assert.Equal("HousingNeed", request!.TerminationType);
        Assert.Equal("Pending", request.Status);
        Assert.Equal("Maria Silva", request.BeneficiaryName);
        Assert.Equal("Self", request.BeneficiaryRelation);
        Assert.True(request.DeclaresNoAlternativeHousing);
        Assert.Equal(10200m, request.IndemnificationAmount);
        Assert.True(request.IndemnificationRequired);
        Assert.Contains("1102", request.IndemnificationReason);

        var noticeLogs = logs.Where(l => l.CommunicationType == "HousingNeedNotice").ToList();
        var noticeLog = Assert.Single(noticeLogs);
        Assert.Equal(64, noticeLog.ContentHash!.Length);
        Assert.Contains("1102", noticeLog.Content);
        Assert.Contains("declaração do senhorio, não verificada pela plataforma", noticeLog.Content);
        Assert.Equal(request.Id, noticeLog.TerminationRequestId);
    }

    [Fact]
    public async Task RequestHousingNeed_WhenNotLandlord_ReturnsForbidden()
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(tenantId);
        await harness.SeedActiveLeaseAsync(leaseId, landlordId, tenantId, 850m,
            leaseRegime: LeaseRegime.OpenEnded, housingPurpose: LeaseRegime.PermanentHousing,
            durationMonths: 0, allowsRenewal: false);

        var response = await harness.Client.PostAsJsonAsync(
            $"/api/leases/{leaseId}/request-housing-need",
            new
            {
                beneficiaryName = "Maria Silva",
                beneficiaryRelation = "Self",
                declaresOwnershipOverTwoYears = true,
                declaresNoOwnHomeOverOneYear = true
            });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var (request, _) = await harness.GetTerminationStateAsync(leaseId);
        Assert.Null(request);
    }

    [Fact]
    public async Task RequestHousingNeed_WhenOwnershipOverTwoYearsNotDeclared_ReturnsBadRequest()
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(landlordId);
        await harness.SeedActiveLeaseAsync(leaseId, landlordId, tenantId, 850m,
            leaseRegime: LeaseRegime.OpenEnded, housingPurpose: LeaseRegime.PermanentHousing,
            durationMonths: 0, allowsRenewal: false);

        // A plataforma não regista a data de aquisição do imóvel (Art. 1102.º n.º 1 CC exige
        // propriedade há ≥2 anos) — sem a declaração expressa do senhorio, o pedido é recusado.
        var response = await harness.Client.PostAsJsonAsync(
            $"/api/leases/{leaseId}/request-housing-need",
            new
            {
                beneficiaryName = "Maria Silva",
                beneficiaryRelation = "Self",
                declaresOwnershipOverTwoYears = false,
                declaresNoOwnHomeOverOneYear = true
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var (request, _) = await harness.GetTerminationStateAsync(leaseId);
        Assert.Null(request);
    }

    [Fact]
    public async Task RequestHousingNeed_WhenNoOwnHomeOverOneYearNotDeclared_ReturnsBadRequest()
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(landlordId);
        await harness.SeedActiveLeaseAsync(leaseId, landlordId, tenantId, 850m,
            leaseRegime: LeaseRegime.OpenEnded, housingPurpose: LeaseRegime.PermanentHousing,
            durationMonths: 0, allowsRenewal: false);

        var response = await harness.Client.PostAsJsonAsync(
            $"/api/leases/{leaseId}/request-housing-need",
            new
            {
                beneficiaryName = "Maria Silva",
                beneficiaryRelation = "Self",
                declaresOwnershipOverTwoYears = true,
                declaresNoOwnHomeOverOneYear = false
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("1102", body);

        var (request, _) = await harness.GetTerminationStateAsync(leaseId);
        Assert.Null(request);
    }

    [Fact]
    public async Task RequestHousingNeed_WhenFixedTermPermanentHousing_ReturnsBadRequestCitingArt1102()
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(landlordId);
        await harness.SeedActiveLeaseAsync(leaseId, landlordId, tenantId, 850m, leaseRegime: LeaseRegime.PermanentHousing);

        var response = await harness.Client.PostAsJsonAsync(
            $"/api/leases/{leaseId}/request-housing-need",
            new
            {
                beneficiaryName = "Maria Silva",
                beneficiaryRelation = "Self",
                declaresOwnershipOverTwoYears = true,
                declaresNoOwnHomeOverOneYear = true
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("1102", body);
        Assert.Contains("duração indeterminada", body);

        var (request, _) = await harness.GetTerminationStateAsync(leaseId);
        Assert.Null(request);
    }

    [Fact]
    public async Task RequestHousingNeed_WhenOpenEndedNonPermanentPurpose_ReturnsBadRequest()
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(landlordId);
        await harness.SeedActiveLeaseAsync(leaseId, landlordId, tenantId, 850m,
            leaseRegime: LeaseRegime.OpenEnded, housingPurpose: LeaseRegime.NonPermanentHousing,
            durationMonths: 0, allowsRenewal: false);

        var response = await harness.Client.PostAsJsonAsync(
            $"/api/leases/{leaseId}/request-housing-need",
            new
            {
                beneficiaryName = "Maria Silva",
                beneficiaryRelation = "Self",
                declaresOwnershipOverTwoYears = true,
                declaresNoOwnHomeOverOneYear = true
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var (request, _) = await harness.GetTerminationStateAsync(leaseId);
        Assert.Null(request);
    }

    // ── Denúncia sem prazo pelo inquilino (Art. 1100.º n.º 1 CC) ──

    [Fact]
    public async Task GetEarlyTerminationInfo_OpenEndedBefore6Months_ReturnsCannotTerminateAndNullEndDate()
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var startDate = DateTime.UtcNow.AddMonths(-2);

        await using var harness = await LeaseEndpointHarness.CreateAsync(tenantId);
        await harness.SeedActiveLeaseAsync(leaseId, landlordId, tenantId, 900m,
            leaseRegime: LeaseRegime.OpenEnded, housingPurpose: LeaseRegime.PermanentHousing,
            durationMonths: 0, startDate: startDate, allowsRenewal: false);

        var response = await harness.Client.GetAsync($"/api/leases/{leaseId}/early-termination-info");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.NotNull(payload);
        var root = payload!.RootElement;
        Assert.False(root.GetProperty("canTerminateNow").GetBoolean());
        Assert.Equal(60, root.GetProperty("requiredNoticeDays").GetInt32());
        Assert.True(root.GetProperty("isOpenEnded").GetBoolean());
        Assert.Equal("OpenEnded", root.GetProperty("durationType").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("leaseEndDate").ValueKind);

        var eligibilityDate = root.GetProperty("oneThirdDate").GetDateTime();
        Assert.True((eligibilityDate - startDate.AddMonths(6)).Duration() < TimeSpan.FromDays(1));
    }

    [Fact]
    public async Task GetEarlyTerminationInfo_OpenEndedAfter6Months_ReturnsCanTerminateAnd60NoticeDays()
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var startDate = DateTime.UtcNow.AddMonths(-8);

        await using var harness = await LeaseEndpointHarness.CreateAsync(tenantId);
        await harness.SeedActiveLeaseAsync(leaseId, landlordId, tenantId, 900m,
            leaseRegime: LeaseRegime.OpenEnded, housingPurpose: LeaseRegime.PermanentHousing,
            durationMonths: 0, startDate: startDate, allowsRenewal: false);

        var response = await harness.Client.GetAsync($"/api/leases/{leaseId}/early-termination-info");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.NotNull(payload);
        var root = payload!.RootElement;
        Assert.True(root.GetProperty("canTerminateNow").GetBoolean());
        Assert.Equal(60, root.GetProperty("requiredNoticeDays").GetInt32());
        Assert.True(root.GetProperty("isOpenEnded").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("leaseEndDate").ValueKind);
    }

    [Fact]
    public async Task RequestEarlyTermination_OpenEndedBefore6Months_ReturnsBadRequest()
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(tenantId);
        await harness.SeedActiveLeaseAsync(leaseId, landlordId, tenantId, 900m,
            leaseRegime: LeaseRegime.OpenEnded, housingPurpose: LeaseRegime.PermanentHousing,
            durationMonths: 0, startDate: DateTime.UtcNow.AddMonths(-2), allowsRenewal: false);

        var response = await harness.Client.PostAsJsonAsync(
            $"/api/leases/{leaseId}/request-early-termination",
            new { reason = "Mudança de cidade", proposedTerminationDate = DateTime.UtcNow.AddDays(130) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("1100", body);

        var (request, _) = await harness.GetTerminationStateAsync(leaseId);
        Assert.Null(request);
    }

    [Fact]
    public async Task RequestEarlyTermination_OpenEndedWith60DayNotice_ReturnsBadRequest()
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(tenantId);
        await harness.SeedActiveLeaseAsync(leaseId, landlordId, tenantId, 900m,
            leaseRegime: LeaseRegime.OpenEnded, housingPurpose: LeaseRegime.PermanentHousing,
            durationMonths: 0, startDate: DateTime.UtcNow.AddMonths(-14), allowsRenewal: false);

        var response = await harness.Client.PostAsJsonAsync(
            $"/api/leases/{leaseId}/request-early-termination",
            new { reason = "Mudança de cidade", proposedTerminationDate = DateTime.UtcNow.AddDays(60) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("1100", body);
        Assert.Contains("120", body);

        var (request, _) = await harness.GetTerminationStateAsync(leaseId);
        Assert.Null(request);
    }

    [Fact]
    public async Task RequestEarlyTermination_OpenEndedWith120DayNotice_Succeeds()
    {
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(tenantId);
        await harness.SeedActiveLeaseAsync(leaseId, landlordId, tenantId, 900m,
            leaseRegime: LeaseRegime.OpenEnded, housingPurpose: LeaseRegime.PermanentHousing,
            durationMonths: 0, startDate: DateTime.UtcNow.AddMonths(-14), allowsRenewal: false);

        var proposed = TrustRent.Modules.Leasing.Services.LeaseValidator.MonthEnd(DateTime.UtcNow.Date.AddDays(120));
        var response = await harness.Client.PostAsJsonAsync(
            $"/api/leases/{leaseId}/request-early-termination",
            new { reason = "Mudança de emprego", proposedTerminationDate = proposed });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.NotNull(payload);
        Assert.Equal(120, payload!.RootElement.GetProperty("requiredNoticeDays").GetInt32());
        Assert.False(payload.RootElement.GetProperty("indemnificationRequired").GetBoolean());

        var (request, logs) = await harness.GetTerminationStateAsync(leaseId);
        Assert.NotNull(request);
        Assert.Equal(120, request!.RequiredNoticeDays);
        var log = Assert.Single(logs, l => l.CommunicationType == "EarlyTerminationNotice");
        Assert.Contains("1100", log.Content);
    }

    // ── PUT /api/leases/{leaseId}/tax-registration ──
    // Regressão QA-09: o binding de IFormFile adiciona metadados de antiforgery nas Minimal
    // APIs (.NET 8). Sem .DisableAntiforgery(), TODOS os pedidos multipart devolviam 500
    // antes de qualquer guarda do endpoint. Estes testes provam que as guards executam.

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InitialTaxDeclarationIsExplicitOwnerOnlyAndIdempotent(bool owner)
    {
        var actor = Guid.NewGuid();
        var id = Guid.NewGuid();
        await using var harness = await LeaseEndpointHarness.CreateAsync(actor);
        await harness.SeedActiveLeaseAsync(id, owner ? actor : Guid.NewGuid(), owner ? Guid.NewGuid() : actor, 900m);
        var url = $"/api/leases/{id}/tax-registration/declare";
        if (owner)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await harness.Client.PostAsJsonAsync(url, new { confirmed = false })).StatusCode);
            for (int i = 0; i < 2; i++)
                (await harness.Client.PostAsJsonAsync(url, new { confirmed = true })).EnsureSuccessStatusCode();
        }
        else Assert.Equal(HttpStatusCode.Forbidden, (await harness.Client.PostAsJsonAsync(url, new { confirmed = true })).StatusCode);
        using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
        var lease = await db.Leases.SingleAsync();
        Assert.Equal(owner, lease.TaxDeclaredAt.HasValue);
        Assert.False(lease.TaxDocumentSubmitted);
        Assert.Null(lease.TaxRegistrationDate);
        Assert.Equal(owner ? 1 : 0, await db.LeaseHistories.CountAsync(h => h.Action == "TaxDeclared"));
    }

    [Theory]
    [InlineData("2026-01-01", "222222222", true)]
    [InlineData("2026-02-01", "222222222", false)]
    [InlineData("2026-01-01", "333333333", false)]
    public async Task TaxRegistration_OptionalProofAfterDeclarationMustMatchLease(string date, string nif, bool matches)
    {
        var owner = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var id = Guid.NewGuid();
        await using var harness = await LeaseEndpointHarness.CreateAsync(owner);
        await harness.SeedActiveLeaseAsync(id, owner, tenant, 900m, startDate: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        using var scope = harness.CreateScope();
        var users = Mock.Get(scope.ServiceProvider.GetRequiredService<IUserService>());
        users.Setup(x => x.GetProfileAsync(owner)).ReturnsAsync(new TrustRent.Modules.Identity.Models.User { Name = "Ana Maria", Nif = "111111111" });
        users.Setup(x => x.GetProfileAsync(tenant)).ReturnsAsync(new TrustRent.Modules.Identity.Models.User { Nif = "222222222" });
        var gemini = Mock.Get(scope.ServiceProvider.GetRequiredService<IGeminiDocumentService>());
        gemini.Setup(x => x.ExtractDocumentAsync<TaxRegistrationValidationResponse>(It.IsAny<Stream>(), "proof.pdf", It.IsAny<string>()))
            .ReturnsAsync(new TaxRegistrationValidationResponse
            {
                IsAuthentic = true, AllFieldsExtracted = true, StartDate = date, TenantNifs = new[] { nif },
                LandlordName = "Ana Maria", LandlordNif = "111111111", AtRegistrationNumber = "PRIVATE-123"
            });

        var url = $"/api/leases/{id}/tax-registration";
        (await harness.Client.PostAsJsonAsync(url + "/declare", new { confirmed = true })).EnsureSuccessStatusCode();
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new ByteArrayContent(Encoding.ASCII.GetBytes("%PDF-1.7")), "document", "proof.pdf");
        var result = await harness.Client.PutAsync(url, multipart);
        Assert.Equal(matches ? HttpStatusCode.OK : HttpStatusCode.BadRequest, result.StatusCode);
        var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
        var lease = await db.Leases.SingleAsync();
        Assert.NotNull(lease.TaxDeclaredAt);
        Assert.Equal(matches, lease.TaxDocumentSubmitted);
        Assert.Equal(matches ? "PRIVATE-123" : null, lease.TaxRegistrationReference);
        Assert.DoesNotContain(await db.LeaseHistories.ToListAsync(), x => x.Message?.Contains("PRIVATE-123") == true);
    }

    [Fact]
    public async Task TaxRegistration_WhenMultipartHasNoFile_ReturnsBadRequestComprovativo()
    {
        var userId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(userId);

        // Ficheiro vazio (0 bytes): o binding IFormFile sucede e a guarda do endpoint
        // devolve o 400 pt-PT "comprovativo". (Parte ausente → 400 automático do framework.)
        using var multipart = new MultipartFormDataContent();
        using var emptyFile = new ByteArrayContent(Array.Empty<byte>());
        emptyFile.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        multipart.Add(emptyFile, "document", "comprovativo.pdf");

        var response = await harness.Client.PutAsync($"/api/leases/{leaseId}/tax-registration", multipart);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("comprovativo", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TaxRegistration_WhenFileHasUnsupportedFormat_ReturnsBadRequestFormato()
    {
        var userId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(userId);

        using var multipart = new MultipartFormDataContent();
        using var file = new ByteArrayContent(Encoding.UTF8.GetBytes("nao e um comprovativo"));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        multipart.Add(file, "document", "comprovativo.txt");

        var response = await harness.Client.PutAsync($"/api/leases/{leaseId}/tax-registration", multipart);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Formato de ficheiro inválido", body);
    }

    [Fact]
    public async Task TaxRegistration_WhenCallerIsNotLandlord_ReturnsForbidden()
    {
        var userId = Guid.NewGuid();
        var landlordId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();

        await using var harness = await LeaseEndpointHarness.CreateAsync(userId);
        await harness.SeedActiveLeaseAsync(leaseId, landlordId, tenantId: Guid.NewGuid(), 900m);

        using var multipart = new MultipartFormDataContent();
        using var file = new ByteArrayContent(new byte[] { 0x25, 0x50, 0x44, 0x46 }); // "%PDF"
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        multipart.Add(file, "document", "comprovativo.pdf");

        var response = await harness.Client.PutAsync($"/api/leases/{leaseId}/tax-registration", multipart);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private sealed class LeaseEndpointHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private LeaseEndpointHarness(
            WebApplication app,
            HttpClient client,
            Mock<ILeaseService> leaseService,
            Mock<IArrearsService> arrearsService)
        {
            _app = app;
            Client = client;
            LeaseService = leaseService;
            ArrearsService = arrearsService;
        }

        public HttpClient Client { get; }
        public IServiceScope CreateScope() => _app.Services.CreateScope();

        public Mock<ILeaseService> LeaseService { get; }

        public Mock<IArrearsService> ArrearsService { get; }

        public async Task<LegalCommunicationLog> SeedNoticeAsync(Guid leaseId, Guid sender, Guid recipient,
            string type = "RentIncreaseNotice", bool tampered = false)
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
            var log = new LegalCommunicationLog
            {
                LeaseId = leaseId, SenderId = sender, RecipientId = recipient, CommunicationType = type,
                SentAt = DateTime.UtcNow.AddDays(-3), Content = "Original",
                ContentHash = NoticeDeliveryRules.Hash(tampered ? "Alterado" : "Original")
            };
            db.LegalCommunicationLogs.Add(log);
            await db.SaveChangesAsync();
            return log;
        }

        public async Task SeedLeaseForRenewalAsync(Guid leaseId, Guid landlordId, Guid tenantId, decimal monthlyRent, decimal? deposit)
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
            db.Leases.Add(new Lease
            {
                Id = leaseId,
                PropertyId = Guid.NewGuid(),
                ApplicationId = Guid.NewGuid(),
                LandlordId = landlordId,
                TenantId = tenantId,
                Status = LeaseStatus.Active,
                MonthlyRent = monthlyRent,
                Deposit = deposit,
                DurationMonths = 12,
                LeaseRegime = LeaseRegime.PermanentHousing,
                AllowsRenewal = true,
                StartDate = DateTime.UtcNow.AddMonths(-11),
                EndDate = DateTime.UtcNow.AddMonths(1),
                CreatedAt = DateTime.UtcNow.AddMonths(-11)
            });
            db.LeaseRenewalNotifications.Add(new LeaseRenewalNotification
            {
                Id = Guid.NewGuid(),
                LeaseId = leaseId,
                DeadlineDate = DateTime.UtcNow.AddDays(15),
                Processed = false
            });
            await db.SaveChangesAsync();
        }

        public async Task SeedActiveLeaseAsync(Guid leaseId, Guid landlordId, Guid tenantId,
            decimal monthlyRent, LeaseRegime leaseRegime = LeaseRegime.PermanentHousing, LeaseRegime? housingPurpose = null,
            int durationMonths = 24, DateTime? startDate = null, bool allowsRenewal = true)
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
            var effectiveStart = startDate ?? DateTime.UtcNow.AddMonths(-13);
            var isOpenEnded = leaseRegime == LeaseRegime.OpenEnded;
            db.Leases.Add(new Lease
            {
                Id = leaseId,
                PropertyId = Guid.NewGuid(),
                ApplicationId = Guid.NewGuid(),
                LandlordId = landlordId,
                TenantId = tenantId,
                Status = LeaseStatus.Active,
                MonthlyRent = monthlyRent,
                Deposit = monthlyRent * 2,
                DurationMonths = isOpenEnded ? 0 : durationMonths,
                LeaseRegime = leaseRegime,
                HousingPurpose = housingPurpose ?? leaseRegime,
                StartDate = effectiveStart,
                EndDate = isOpenEnded ? Lease.OpenEndedSentinelEndDate : effectiveStart.AddMonths(durationMonths),
                AllowsRenewal = !isOpenEnded && allowsRenewal,
                CreatedAt = effectiveStart
            });
            await db.SaveChangesAsync();
        }

        public async Task<(LeaseTerminationRequest? Request, List<LegalCommunicationLog> Logs)>
            GetTerminationStateAsync(Guid leaseId)
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
            var request = await db.LeaseTerminationRequests
                .FirstOrDefaultAsync(r => r.LeaseId == leaseId);
            var logs = await db.LegalCommunicationLogs
                .Where(l => l.LeaseId == leaseId)
                .ToListAsync();
            return (request, logs);
        }

        public static async Task<LeaseEndpointHarness> CreateAsync(Guid? userId = null, string? environmentName = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = environmentName ?? Environments.Development,
            });

            builder.WebHost.UseTestServer();
            builder.Services
                .AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            builder.Services.AddAuthorization();

            var leasingDbName = $"lease-endpoints-{Guid.NewGuid()}";
            var identityDbName = $"identity-endpoints-{Guid.NewGuid()}";
            builder.Services.AddDbContext<LeasingDbContext>(options =>
                options.UseInMemoryDatabase(leasingDbName));
            builder.Services.AddDbContext<IdentityDbContext>(options =>
                options.UseInMemoryDatabase(identityDbName));

            var leaseService = new Mock<ILeaseService>(MockBehavior.Strict);
            var arrearsService = new Mock<IArrearsService>(MockBehavior.Strict);
            // Exercise future effective dates independently of the last published coefficient.
            builder.Services.AddSingleton<IIneCoefficientService>(new IneCoefficientService(
                new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        [$"Leasing:IneCoefficients:{DateTime.UtcNow.Year}"] = "1.0224",
                        [$"Leasing:IneCoefficients:{DateTime.UtcNow.Year + 1}"] = "1.0256"
                    }).Build()));
            builder.Services.AddSingleton(leaseService.Object);
            builder.Services.AddSingleton(arrearsService.Object);
            builder.Services.AddSingleton(Mock.Of<IStripePaymentService>());
            builder.Services.AddSingleton(Mock.Of<IGuarantorService>());
            var catalogName = $"catalog-handover-{Guid.NewGuid()}";
            builder.Services.AddDbContext<TrustRent.Modules.Catalog.Contracts.Database.CatalogDbContext>(options =>
                options.UseInMemoryDatabase(catalogName));
            builder.Services.AddScoped<ICatalogAccessService, TrustRent.Api.Services.CatalogAccessService>();
            builder.Services.AddSingleton(Mock.Of<IReviewService>());
            builder.Services.AddSingleton(Mock.Of<INotificationService>());
            builder.Services.AddSingleton(Mock.Of<IEmailService>());
            builder.Services.AddSingleton(Mock.Of<ICommunicationContentService>());
            builder.Services.AddSingleton(Mock.Of<IUserService>());
            builder.Services.AddSingleton(Mock.Of<IGeminiDocumentService>());
            builder.Services.AddSingleton(Mock.Of<IStagingAccessService>());
            builder.Services.AddSingleton(Mock.Of<ISigningProviderService>());
            builder.Services.AddSingleton(Mock.Of<IUserRepository>());
            builder.Services.AddScoped<DocumentSigningPinService>();

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapLeaseEndpoints();

            await app.StartAsync();

            var client = app.GetTestClient();
            if (userId.HasValue)
            {
                client.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, userId.Value.ToString());
            }

            return new LeaseEndpointHarness(app, client, leaseService, arrearsService);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "Test";
        public const string UserIdHeader = "X-Test-UserId";

        public TestAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(UserIdHeader, out var userIdValues)
                || !Guid.TryParse(userIdValues.ToString(), out var userId))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            };

            var identity = new ClaimsIdentity(claims, SchemeName);
            var principal = new ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, SchemeName);

            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}