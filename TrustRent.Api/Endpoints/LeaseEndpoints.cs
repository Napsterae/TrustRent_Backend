using System.Security.Claims;
using System.Security.Cryptography;
using System.Net;
using System.Text;
using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.DTOs;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Shared.Communications;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Security;
using TrustRent.Shared.Models.DocumentExtraction;
using TrustRent.Shared.Models;
using TrustRent.Shared.Services;

namespace TrustRent.Api.Endpoints;

public static partial class LeaseEndpoints
{
    public static void MapLeaseEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/leases");
        group.AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (MalformedJsonBodyException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        });

        group.MapGet("/{leaseId:guid}/notice-deliveries", GetNoticeDeliveriesAsync).RequireAuthorization();
        group.MapPost("/{leaseId:guid}/notice-deliveries/{logId:guid}", RecordNoticeDeliveryAsync).RequireAuthorization();

        var guest = app.MapGroup("/api/guarantor-guest/{token}/lease");

        guest.MapGet("", async (string token, IGuarantorService guarantorService, ILeaseService leaseService) =>
        {
            try
            {
                var guarantor = await guarantorService.GetByGuestTokenAsync(token);
                var lease = await leaseService.GetLeaseByApplicationIdAsync(guarantor.ApplicationId, guarantor.Id);
                return lease is null ? Results.NotFound() : Results.Ok(lease);
            }
            catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
        });

        guest.MapGet("/signature-status", async (string token, IGuarantorService guarantorService, ILeaseService leaseService) =>
        {
            try
            {
                var guarantor = await guarantorService.GetByGuestTokenAsync(token);
                var lease = await leaseService.GetLeaseByApplicationIdAsync(guarantor.ApplicationId, guarantor.Id);
                if (lease is null) return Results.NotFound();
                var status = await leaseService.GetSignatureStatusAsync(lease.Id, guarantor.Id);
                return status is null ? Results.NotFound() : Results.Ok(status);
            }
            catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
        });

        guest.MapGet("/contract", async (string token, IGuarantorService guarantorService, ILeaseService leaseService) =>
        {
            try
            {
                var guarantor = await guarantorService.GetByGuestTokenAsync(token);
                var lease = await leaseService.GetLeaseByApplicationIdAsync(guarantor.ApplicationId, guarantor.Id);
                if (lease is null) return Results.NotFound();
                var bytes = await leaseService.GenerateContractAsync(lease.Id, guarantor.Id);
                return Results.File(bytes, "application/pdf", $"contrato_{lease.Id}.pdf");
            }
            catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
            catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
            catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
            catch (FileNotFoundException e) { return Results.NotFound(e.Message); }
        });

        guest.MapPost("/request-signature", async (string token, [FromBody] RequestLeaseSignatureDto dto, IGuarantorService guarantorService, ILeaseService leaseService) =>
        {
            try
            {
                var guarantor = await guarantorService.GetByGuestTokenAsync(token);
                var lease = await leaseService.GetLeaseByApplicationIdAsync(guarantor.ApplicationId, guarantor.Id);
                if (lease is null) return Results.NotFound();
                return Results.Ok(await leaseService.RequestSignatureAsync(lease.Id, guarantor.Id, dto));
            }
            catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
            catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
            catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
            catch (ArgumentException e) { return Results.BadRequest(e.Message); }
        });

        guest.MapPost("/confirm-signature", async (string token, [FromBody] ConfirmLeaseSignatureDto dto, IGuarantorService guarantorService, ILeaseService leaseService) =>
        {
            try
            {
                var guarantor = await guarantorService.GetByGuestTokenAsync(token);
                var lease = await leaseService.GetLeaseByApplicationIdAsync(guarantor.ApplicationId, guarantor.Id);
                if (lease is null) return Results.NotFound();
                return Results.Ok(await leaseService.ConfirmSignatureAsync(lease.Id, guarantor.Id, dto));
            }
            catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
            catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
            catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
        });

        guest.MapPost("/accept-terms", async (string token, [FromBody] AcceptLeaseTermsDto dto, IGuarantorService guarantorService, ILeaseService leaseService) =>
        {
            try
            {
                var guarantor = await guarantorService.GetByGuestTokenAsync(token);
                var lease = await leaseService.GetLeaseByApplicationIdAsync(guarantor.ApplicationId, guarantor.Id);
                if (lease is null) return Results.NotFound();
                return Results.Ok(await leaseService.AcceptLeaseTermsAsync(lease.Id, guarantor.Id, dto));
            }
            catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
            catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
            catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
            catch (ArgumentException e) { return Results.BadRequest(e.Message); }
        });

        guest.MapPost("/upload-signed-contract", async (string token, HttpRequest request, IGuarantorService guarantorService, ILeaseService leaseService) =>
        {
            if (!request.HasFormContentType) return Results.BadRequest("Enviar ficheiro como multipart/form-data.");
            var form = await request.ReadFormAsync();
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0) return Results.BadRequest("Ficheiro PDF não recebido.");
            if (!file.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return Results.BadRequest("Apenas ficheiros PDF são aceites.");
            if (file.Length > 50 * 1024 * 1024) return Results.BadRequest("O ficheiro excede o tamanho máximo permitido (50 MB).");
            try
            {
                var guarantor = await guarantorService.GetByGuestTokenAsync(token);
                var lease = await leaseService.GetLeaseByApplicationIdAsync(guarantor.ApplicationId, guarantor.Id);
                if (lease is null) return Results.NotFound();
                using var ms = new MemoryStream();
                await file.CopyToAsync(ms);
                return Results.Ok(await leaseService.UploadSignedContractAsync(lease.Id, guarantor.Id, ms.ToArray(), file.FileName));
            }
            catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
            catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
            catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
        }).DisableAntiforgery();

        // POST /api/leases/applications/{applicationId}/initiate
        group.MapPost("/applications/{applicationId:guid}/initiate",
            async (Guid applicationId, [FromBody] InitiateLeaseProcedureDto dto,
                   ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                try
                {
                    var lease = await service.InitiateLeaseProcedureAsync(applicationId, userId, dto);
                    return Results.Ok(lease);
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
                catch (ArgumentException e) { return Results.BadRequest(e.Message); }
            }).RequireAuthorization();

        // GET /api/leases/{leaseId}
        group.MapGet("/{leaseId:guid}",
            async (Guid leaseId, ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                try
                {
                    var lease = await service.GetLeaseByIdAsync(leaseId, userId);
                    return lease is null ? Results.NotFound() : Results.Ok(lease);
                }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
            }).RequireAuthorization();

        // GET /api/leases/application/{applicationId}
        group.MapGet("/application/{applicationId:guid}",
            async (Guid applicationId, ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                try
                {
                    var lease = await service.GetLeaseByApplicationIdAsync(applicationId, userId);
                    return lease is null ? Results.NotFound() : Results.Ok(lease);
                }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
            }).RequireAuthorization();

        // GET /api/leases/tenant
        group.MapGet("/tenant",
            async (ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                var leases = await service.GetLeasesForTenantAsync(userId);
                return Results.Ok(leases);
            }).RequireAuthorization();

        // PUT /api/leases/{leaseId}/confirm-start-date
        group.MapPut("/{leaseId:guid}/confirm-start-date",
            async (Guid leaseId, [FromBody] ConfirmLeaseStartDateDto dto,
                   ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                try
                {
                    var lease = await service.ConfirmLeaseStartDateAsync(leaseId, userId, dto);
                    return Results.Ok(lease);
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
                catch (ArgumentException e) { return Results.BadRequest(e.Message); }
            }).RequireAuthorization();

        // PUT /api/leases/{leaseId}/counter-propose-date
        group.MapPut("/{leaseId:guid}/counter-propose-date",
            async (Guid leaseId, [FromBody] ConfirmLeaseStartDateDto dto,
                   ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                try
                {
                    var lease = await service.CounterProposeStartDateAsync(leaseId, userId, dto);
                    return Results.Ok(lease);
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
                catch (ArgumentException e) { return Results.BadRequest(e.Message); }
            }).RequireAuthorization();

        // POST /api/leases/{leaseId}/request-signature
        group.MapPost("/{leaseId:guid}/request-signature",
            async (Guid leaseId, [FromBody] RequestLeaseSignatureDto dto,
                   ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                try
                {
                    var lease = await service.RequestSignatureAsync(leaseId, userId, dto);
                    return Results.Ok(lease);
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
                catch (ArgumentException e) { return Results.BadRequest(e.Message); }
            }).RequireAuthorization();

        // POST /api/leases/{leaseId}/confirm-signature
        group.MapPost("/{leaseId:guid}/confirm-signature",
            async (Guid leaseId, [FromBody] ConfirmLeaseSignatureDto dto,
                   ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                try
                {
                    var lease = await service.ConfirmSignatureAsync(leaseId, userId, dto);
                    return Results.Ok(lease);
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
            }).RequireAuthorization();

        // POST /api/leases/{leaseId}/accept-terms
        group.MapPost("/{leaseId:guid}/accept-terms",
            async (Guid leaseId, [FromBody] AcceptLeaseTermsDto dto,
                   ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                try
                {
                    var lease = await service.AcceptLeaseTermsAsync(leaseId, userId, dto);
                    return Results.Ok(lease);
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
                catch (ArgumentException e) { return Results.BadRequest(e.Message); }
            }).RequireAuthorization();

        // GET /api/leases/{leaseId}/signature-status
        group.MapGet("/{leaseId:guid}/signature-status",
            async (Guid leaseId, ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                try
                {
                    var status = await service.GetSignatureStatusAsync(leaseId, userId);
                    return status is null ? Results.NotFound() : Results.Ok(status);
                }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
            }).RequireAuthorization();

        // GET /api/leases/{leaseId}/contract
        group.MapGet("/{leaseId:guid}/contract",
            async (Guid leaseId, ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                try
                {
                    var bytes = await service.GenerateContractAsync(leaseId, userId);
                    return Results.File(bytes, "application/pdf", $"contrato_{leaseId}.pdf");
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
                catch (FileNotFoundException e) { return Results.NotFound(e.Message); }
            }).RequireAuthorization();

        // POST /api/leases/{leaseId}/upload-signed-contract  (multipart/form-data)
        group.MapPost("/{leaseId:guid}/upload-signed-contract",
            async (Guid leaseId, HttpRequest request, ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                if (!request.HasFormContentType) return Results.BadRequest("Enviar ficheiro como multipart/form-data.");
                var form = await request.ReadFormAsync();
                var file = form.Files.GetFile("file");
                if (file is null || file.Length == 0) return Results.BadRequest("Ficheiro PDF não recebido.");
                if (!file.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    return Results.BadRequest("Apenas ficheiros PDF são aceites.");
                if (file.Length > 50 * 1024 * 1024) // 50MB limit
                    return Results.BadRequest("O ficheiro excede o tamanho máximo permitido (50 MB).");
                try
                {
                    using var ms = new MemoryStream();
                    await file.CopyToAsync(ms);
                    var lease = await service.UploadSignedContractAsync(leaseId, userId, ms.ToArray(), file.FileName);
                    return Results.Ok(lease);
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (UnauthorizedAccessException e) { return Results.BadRequest(e.Message); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
            }).RequireAuthorization().DisableAntiforgery();

        // GET /api/leases/{leaseId}/landlord-signed-contract
        group.MapGet("/{leaseId:guid}/landlord-signed-contract",
            async (Guid leaseId, ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                try
                {
                    var bytes = await service.GetLandlordSignedContractAsync(leaseId, userId);
                    if (bytes is null) return Results.NotFound("O contrato assinado pelo proprietário ainda não está disponível.");
                    return Results.File(bytes, "application/pdf", $"contrato_assinado_proprietario_{leaseId}.pdf");
                }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
            }).RequireAuthorization();

        // POST /api/leases/{leaseId}/cancel
        group.MapPost("/{leaseId:guid}/cancel",
            async (Guid leaseId, [FromBody] CancelLeaseDto dto,
                   ILeaseService service, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();
                try
                {
                    var lease = await service.CancelLeaseAsync(leaseId, userId, dto);
                    return Results.Ok(lease);
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
            }).RequireAuthorization();

        // POST /api/leases/{leaseId}/renewal-response — respond to renewal notification
        group.MapPost("/{leaseId:guid}/renewal-response",
            async (Guid leaseId, [FromBody] RenewalResponseDto dto,
                   LeasingDbContext db, IdentityDbContext identityDb,
                   INotificationService notificationService, IEmailService emailService, ICommunicationContentService communicationContentService,
                   ClaimsPrincipal user, HttpContext httpContext) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();

                if (dto.Response != "Renew" && dto.Response != "Cancel")
                    return Results.BadRequest("Resposta deve ser 'Renew' ou 'Cancel'.");

                var notification = await db.LeaseRenewalNotifications
                    .FirstOrDefaultAsync(n => n.LeaseId == leaseId && !n.Processed);

                if (notification == null)
                    return Results.NotFound("Não existe notificação de renovação pendente para este contrato.");

                var lease = await db.Leases.FindAsync(leaseId);
                if (lease == null) return Results.NotFound("Arrendamento não encontrado.");

                // Art. 1076.º n.º 2 do CC (Lei 24-D/2022): a caução não pode exceder 2 rendas mensais,
                // inclusive à renovação do contrato (aplicado ao senhorio, que pode corrigir a caução).
                if (dto.Response == "Renew")
                {
                    try
                    {
                        LeaseValidator.ValidateRenewal(lease, userId);
                    }
                    catch (ArgumentException ex)
                    {
                        return Results.BadRequest(ex.Message);
                    }
                }

                if (userId != lease.TenantId && userId != lease.LandlordId) return Results.Forbid();
                if (lease.Status != LeaseStatus.Active || lease.IsOpenEnded || !lease.AllowsRenewal)
                    return Results.BadRequest("Este contrato não admite renovação.");
                if (DateTime.UtcNow.Date > LeaseValidator.ResponseDeadline(notification, userId == lease.LandlordId))
                    return Results.BadRequest("O prazo de resposta à renovação já terminou.");
                if (dto.Response == "Cancel" && userId == lease.LandlordId && LeaseValidator.IsFirstRenewalProtected(lease))
                    return Results.BadRequest("A oposição do senhorio à primeira renovação só pode produzir efeitos após três anos (Art. 1097.º, n.º 3).");

                var ipAddress = IpHashHelper.Hash(httpContext.Connection.RemoteIpAddress?.ToString()) ?? "unknown";
                var userAgent = UserAgentHelper.Simplify(httpContext.Request.Headers.UserAgent.ToString());
                var recipientId = Guid.Empty;

                if (userId == lease.LandlordId)
                {
                    if (notification.LandlordResponse != null)
                        return Results.BadRequest("Já respondeu a esta notificação de renovação.");
                    notification.LandlordResponse = dto.Response;
                    notification.LandlordRespondedAt = DateTime.UtcNow;
                    notification.LandlordResponseIpAddress = ipAddress;
                    recipientId = lease.TenantId;
                }
                else if (userId == lease.TenantId)
                {
                    if (notification.TenantResponse != null)
                        return Results.BadRequest("Já respondeu a esta notificação de renovação.");
                    notification.TenantResponse = dto.Response;
                    notification.TenantRespondedAt = DateTime.UtcNow;
                    notification.TenantResponseIpAddress = ipAddress;
                    recipientId = lease.LandlordId;
                }
                else
                {
                    return Results.Forbid();
                }

                // Registar comunicação legal com IP e timestamp
                var communicationType = dto.Response == "Cancel" ? "NonRenewalResponse" : "RenewalResponse";
                var content = dto.Response == "Cancel"
                    ? $"O utilizador comunicou a sua intenção de NÃO RENOVAR o contrato de arrendamento (Lease ID: {leaseId})."
                    : $"O utilizador comunicou a sua intenção de RENOVAR o contrato de arrendamento (Lease ID: {leaseId}).";

                var legalLog = new LegalCommunicationLog
                {
                    LeaseId = leaseId,
                    CommunicationType = communicationType,
                    SenderId = userId,
                    RecipientId = recipientId,
                    Content = content,
                    SentAt = DateTime.UtcNow,
                    SenderIpAddress = ipAddress,
                    SenderUserAgent = userAgent,
                    RenewalNotificationId = notification.Id,
                    ContentHash = ComputeSha256(content)
                };
                db.LegalCommunicationLogs.Add(legalLog);

                // Se ambas as partes responderam, processar decisão imediatamente
                if (notification.LandlordResponse != null && notification.TenantResponse != null)
                {
                    notification.Processed = true;

                    if (notification.LandlordResponse == "Renew" && notification.TenantResponse == "Renew")
                    {
                        try { LeaseValidator.Renew(lease); }
                        catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
                        await db.SaveChangesAsync();

                        await notificationService.SendNotificationAsync(
                            lease.LandlordId, "LeaseRenewed",
                            $"O contrato foi renovado até {lease.EndDate:dd/MM/yyyy}.", lease.Id);
                        await notificationService.SendNotificationAsync(
                            lease.TenantId, "LeaseRenewed",
                            $"O contrato foi renovado até {lease.EndDate:dd/MM/yyyy}.", lease.Id);
                    }
                    else
                    {
                        // Pelo menos uma parte não quer renovar — contrato termina na data prevista
                        lease.AllowsRenewal = false;
                        lease.UpdatedAt = DateTime.UtcNow;

                        var cancelledBy = notification.LandlordResponse == "Cancel" ? "senhorio" : "inquilino";
                        var nonRenewalContent = $"Decisão de não renovação do contrato de arrendamento. " +
                            $"O {cancelledBy} optou por não renovar. O contrato terminará em {lease.EndDate:dd/MM/yyyy}. " +
                            $"Nos termos do Art. 9.º do NRAU (Lei n.º 6/2006), esta comunicação tem valor legal.";

                        // Comunicação legal ao senhorio
                        db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                        {
                            LeaseId = leaseId,
                            CommunicationType = "NonRenewalDecision",
                            SenderId = Guid.Empty,
                            RecipientId = lease.LandlordId,
                            Content = nonRenewalContent,
                            SentAt = DateTime.UtcNow,
                            SenderIpAddress = "system",
                            RenewalNotificationId = notification.Id,
                            ContentHash = ComputeSha256(nonRenewalContent)
                        });

                        // Comunicação legal ao inquilino
                        db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                        {
                            LeaseId = leaseId,
                            CommunicationType = "NonRenewalDecision",
                            SenderId = Guid.Empty,
                            RecipientId = lease.TenantId,
                            Content = nonRenewalContent,
                            SentAt = DateTime.UtcNow,
                            SenderIpAddress = "system",
                            RenewalNotificationId = notification.Id,
                            ContentHash = ComputeSha256(nonRenewalContent)
                        });

                        await notificationService.SendNotificationAsync(
                            lease.LandlordId, "LeaseNotRenewed",
                            $"O contrato não será renovado. O {cancelledBy} optou por não renovar. Termina em {lease.EndDate:dd/MM/yyyy}.", lease.Id);
                        await notificationService.SendNotificationAsync(
                            lease.TenantId, "LeaseNotRenewed",
                            $"O contrato não será renovado. O {cancelledBy} optou por não renovar. Termina em {lease.EndDate:dd/MM/yyyy}.", lease.Id);

                        // Enviar emails de notificação de não renovação
                        var landlordUser = await identityDb.Users.FindAsync(lease.LandlordId);
                        var tenantUser = await identityDb.Users.FindAsync(lease.TenantId);
                        var renderedTemplate = await communicationContentService.RenderEmailTemplateAsync(
                            CommunicationEmailTemplateKeys.LeaseNonRenewalNotice,
                            new Dictionary<string, string?>
                            {
                                ["LeaseReference"] = leaseId.ToString()[..8],
                                ["DecisionActor"] = cancelledBy,
                                ["LeaseEndDate"] = lease.EndDate.ToString("dd/MM/yyyy")
                            });

                        if (landlordUser?.Email != null)
                            await emailService.SendEmailAsync(landlordUser.Email, renderedTemplate.Subject, renderedTemplate.BodyHtml);
                        if (tenantUser?.Email != null)
                            await emailService.SendEmailAsync(tenantUser.Email, renderedTemplate.Subject, renderedTemplate.BodyHtml);
                    }
                }

                await db.SaveChangesAsync();

                return Results.Ok(new LeaseRenewalStatusDto
                {
                    Id = notification.Id,
                    LeaseId = notification.LeaseId,
                    LandlordId = lease.LandlordId,
                    TenantId = lease.TenantId,
                    NotifiedAt = notification.NotifiedAt,
                    DeadlineDate = LeaseValidator.ResponseDeadline(notification, userId == lease.LandlordId),
                    FirstRenewalProtected = LeaseValidator.IsFirstRenewalProtected(lease),
                    LandlordResponse = notification.LandlordResponse,
                    LandlordRespondedAt = notification.LandlordRespondedAt,
                    TenantResponse = notification.TenantResponse,
                    TenantRespondedAt = notification.TenantRespondedAt,
                    Processed = notification.Processed,
                    LandlordNoticeDays = notification.LandlordNoticeDays,
                    TenantNoticeDays = notification.TenantNoticeDays
                });
            }).RequireAuthorization();

        // GET /api/leases/{leaseId}/renewal-status — get renewal notification status
        group.MapGet("/{leaseId:guid}/renewal-status",
            async (Guid leaseId, LeasingDbContext db, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();

                // Primeiro tentar notificação pendente, depois a mais recente processada
                var notification = await db.LeaseRenewalNotifications
                    .FirstOrDefaultAsync(n => n.LeaseId == leaseId && !n.Processed);

                notification ??= await db.LeaseRenewalNotifications
                    .Where(n => n.LeaseId == leaseId && n.Processed)
                    .OrderByDescending(n => n.NotifiedAt)
                    .FirstOrDefaultAsync();

                if (notification == null)
                    return Results.NotFound("Não existe notificação de renovação para este contrato.");

                var lease = await db.Leases.FindAsync(leaseId);
                if (lease == null) return Results.NotFound();

                if (userId != lease.LandlordId && userId != lease.TenantId)
                    return Results.Forbid();

                return Results.Ok(new LeaseRenewalStatusDto
                {
                    Id = notification.Id,
                    LeaseId = notification.LeaseId,
                    LandlordId = lease.LandlordId,
                    TenantId = lease.TenantId,
                    NotifiedAt = notification.NotifiedAt,
                    DeadlineDate = LeaseValidator.ResponseDeadline(notification, userId == lease.LandlordId),
                    FirstRenewalProtected = LeaseValidator.IsFirstRenewalProtected(lease),
                    LandlordResponse = notification.LandlordResponse,
                    LandlordRespondedAt = notification.LandlordRespondedAt,
                    TenantResponse = notification.TenantResponse,
                    TenantRespondedAt = notification.TenantRespondedAt,
                    Processed = notification.Processed,
                    LandlordNoticeDays = notification.LandlordNoticeDays,
                    TenantNoticeDays = notification.TenantNoticeDays
                });
            }).RequireAuthorization();

        // POST /api/leases/communications/{logId}/viewed — marcar comunicação legal como visualizada (registo de IP e timestamp)
        group.MapPost("/communications/{logId:guid}/viewed",
            async (Guid logId, LeasingDbContext db, ClaimsPrincipal user, HttpContext httpContext) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();

                var log = await db.LegalCommunicationLogs.FindAsync(logId);
                if (log == null) return Results.NotFound("Comunicação não encontrada.");

                if (log.RecipientId != userId) return Results.Forbid();

                if (log.ViewedAt == null)
                {
                    log.ViewedAt = DateTime.UtcNow;
                    log.ViewerIpAddress = IpHashHelper.Hash(httpContext.Connection.RemoteIpAddress?.ToString()) ?? "unknown";
                    log.ViewerUserAgent = UserAgentHelper.Simplify(httpContext.Request.Headers.UserAgent.ToString());
                    await db.SaveChangesAsync();
                }

                return Results.Ok(new { log.Id, log.ViewedAt, log.ViewerIpAddress });
            }).RequireAuthorization();

        // POST /api/leases/communications/{logId}/acknowledge — confirmar receção da comunicação legal
        group.MapPost("/communications/{logId:guid}/acknowledge",
            async (Guid logId, LeasingDbContext db, ClaimsPrincipal user, HttpContext httpContext) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();

                var log = await db.LegalCommunicationLogs.FindAsync(logId);
                if (log == null) return Results.NotFound("Comunicação não encontrada.");

                if (log.RecipientId != userId) return Results.Forbid();

                if (log.AcknowledgedAt == null)
                {
                    log.AcknowledgedAt = DateTime.UtcNow;
                    log.AcknowledgerIpAddress = IpHashHelper.Hash(httpContext.Connection.RemoteIpAddress?.ToString()) ?? "unknown";

                    // Marcar como visualizada também se ainda não foi
                    if (log.ViewedAt == null)
                    {
                        log.ViewedAt = DateTime.UtcNow;
                        log.ViewerIpAddress = log.AcknowledgerIpAddress;
                        log.ViewerUserAgent = UserAgentHelper.Simplify(httpContext.Request.Headers.UserAgent.ToString());
                    }

                    await db.SaveChangesAsync();
                }

                return Results.Ok(new { log.Id, log.AcknowledgedAt, log.AcknowledgerIpAddress });
            }).RequireAuthorization();

        // GET /api/leases/{leaseId}/communications — listar comunicações legais de um contrato
        group.MapGet("/{leaseId:guid}/communications",
            async (Guid leaseId, LeasingDbContext db, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId)) return Results.Unauthorized();

                var lease = await db.Leases.FindAsync(leaseId);
                if (lease == null) return Results.NotFound();

                if (userId != lease.LandlordId && userId != lease.TenantId)
                    return Results.Forbid();

                var logs = await db.LegalCommunicationLogs
                    .Where(l => l.LeaseId == leaseId)
                    .OrderByDescending(l => l.SentAt)
                    .Select(l => new
                    {
                        l.Id,
                        l.CommunicationType,
                        l.SenderId,
                        l.RecipientId,
                        l.Content,
                        l.SentAt,
                        l.ViewedAt,
                        l.AcknowledgedAt,
                        l.EmailSent,
                        l.EmailSentAt
                    })
                    .ToListAsync();

                return Results.Ok(logs);
            }).RequireAuthorization();

        // ── Denúncia Antecipada (Art. 1098.º CC) / Denúncia Sem Prazo (Art. 1100.º CC) ──

        group.MapGet("/{leaseId:guid}/early-termination-info",
            async (Guid leaseId, LeasingDbContext db, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                var lease = await db.Leases.FindAsync(leaseId);
                if (lease == null) return Results.NotFound("Arrendamento não encontrado.");

                if (userId != lease.TenantId && userId != lease.LandlordId)
                    return Results.Forbid();

                var now = DateTime.UtcNow;
                var opposed = await LandlordOpposedAsync(db, lease);
                var eligibilityDate = LeaseValidator.GetTenantDenunciaEarliestEligibilityDate(lease, opposed);
                var canTerminate = userId == lease.TenantId && now >= eligibilityDate && lease.Status == LeaseStatus.Active;
                var noticeStart = now.Date < eligibilityDate ? eligibilityDate : now.Date;
                var noticeDays = LeaseValidator.GetTenantDenunciaNoticeDays(lease, noticeStart, opposed);
                var noticeEnd = noticeStart.AddDays(noticeDays);
                var earliestDate = LeaseValidator.MonthEnd(noticeEnd);

                // Calcular indemnização potencial se saísse hoje + notice
                decimal? potentialIndemnification = null;
                string? indemnificationReason = null;

                if (canTerminate)
                {
                    // Mostrar o que aconteceria se pedisse para a data mais cedo possível
                    potentialIndemnification = 0;
                }

                var hasPending = await db.LeaseTerminationRequests
                    .AnyAsync(r => r.LeaseId == leaseId && r.Status == "Pending");

                return Results.Ok(new EarlyTerminationInfoDto
                {
                    LeaseId = leaseId,
                    LeaseStartDate = lease.StartDate,
                    LeaseEndDate = lease.IsOpenEnded ? null : lease.EndDate,
                    DurationMonths = lease.DurationMonths,
                    IsOpenEnded = lease.IsOpenEnded,
                    DurationType = lease.IsOpenEnded ? "OpenEnded" : "FixedTerm",
                    OneThirdDate = eligibilityDate,
                    CanTerminateNow = canTerminate,
                    RequiredNoticeDays = noticeDays,
                    EarliestTerminationDate = earliestDate,
                    NoticeEndDate = noticeEnd,
                    MonthlyRent = lease.MonthlyRent,
                    PotentialIndemnification = potentialIndemnification,
                    IndemnificationReason = indemnificationReason,
                    HasPendingRequest = hasPending
                });
            }).RequireAuthorization();

        group.MapPost("/{leaseId:guid}/request-early-termination",
            async (Guid leaseId, [FromBody] RequestEarlyTerminationDto dto,
                   LeasingDbContext db, IdentityDbContext identityDb,
                   INotificationService notificationService, IEmailService emailService, ICommunicationContentService communicationContentService,
                   HttpContext httpContext, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                var lease = await db.Leases.FindAsync(leaseId);
                if (lease == null) return Results.NotFound("Arrendamento não encontrado.");

                var now = DateTime.UtcNow;
                var proposedDate = dto.ProposedTerminationDate.ToUniversalTime().Date;
                var opposed = await LandlordOpposedAsync(db, lease);

                // Validação completa (prazo certo: Art. 1098.º CC; duração indeterminada: Art. 1100.º n.º 1 CC)
                try
                {
                    if (lease.IsOpenEnded)
                        LeaseValidator.ValidateTenantOpenEndedDenuncia(lease, userId, proposedDate, now);
                    else
                        LeaseValidator.ValidateEarlyTermination(lease, userId, opposed);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(ex.Message);
                }
                catch (InvalidOperationException ex)
                {
                    return Results.BadRequest(ex.Message);
                }
                catch (UnauthorizedAccessException ex)
                {
                    return Results.Json(new { error = ex.Message }, statusCode: 403);
                }

                // Verificar se já existe pedido pendente
                var existingRequest = await db.LeaseTerminationRequests
                    .AnyAsync(r => r.LeaseId == leaseId && r.Status == "Pending");
                if (existingRequest)
                    return Results.BadRequest("Já existe um pedido de denúncia antecipada pendente para este contrato.");

                var ipAddress = IpHashHelper.Hash(httpContext.Connection.RemoteIpAddress?.ToString()) ?? "unknown";
                var userAgent = UserAgentHelper.Simplify(httpContext.Request.Headers.UserAgent.ToString());

                if (proposedDate <= now.Date || proposedDate != LeaseValidator.MonthEnd(proposedDate))
                    return Results.BadRequest("Escolha o último dia de um mês futuro ou do mês em curso (Art. 1098.º ou 1100.º do Código Civil).");
                var eligibilityDate = LeaseValidator.GetTenantDenunciaEarliestEligibilityDate(lease, opposed);
                var noticeDays = LeaseValidator.GetTenantDenunciaNoticeDays(lease, now, opposed);
                var noticeEnd = now.Date.AddDays(noticeDays);
                var earliestDate = LeaseValidator.MonthEnd(noticeEnd);

                // A data proposta não pode ser posterior ao fim do contrato em contratos com prazo certo
                if (!lease.IsOpenEnded && proposedDate > lease.EndDate)
                    return Results.BadRequest("A data proposta não pode ser posterior à data de término do contrato. Utilize a oposição à renovação em vez da denúncia antecipada.");

                // Use the notice shortfall, excluding any extra days to the end of the month.
                decimal? indemnification = null;
                var indemnificationRequired = false;
                string? indemnificationReason = null;

                if (!lease.IsOpenEnded && proposedDate < earliestDate)
                {
                    var missingDays = (noticeEnd - proposedDate).TotalDays;
                    var dailyRent = lease.MonthlyRent / 30m;
                    indemnification = Math.Round(Math.Ceiling((decimal)missingDays) * dailyRent, 2);
                    indemnificationRequired = true;
                    indemnificationReason = $"Pré-aviso insuficiente: faltam {(int)Math.Ceiling(missingDays)} dias para o mínimo legal de {noticeDays} dias. " +
                        $"Indemnização calculada: {(int)Math.Ceiling(missingDays)} dias × {dailyRent:F2}€/dia = {indemnification:F2}€";
                }

                var terminationRequest = new LeaseTerminationRequest
                {
                    LeaseId = leaseId,
                    RequestedById = userId,
                    TerminationType = "EarlyTermination",
                    Reason = dto.Reason,
                    RequiredNoticeDays = noticeDays,
                    EarliestTerminationDate = earliestDate,
                    ProposedTerminationDate = proposedDate,
                    OneThirdDate = eligibilityDate,
                    HasPassedOneThird = now >= eligibilityDate,
                    IndemnificationAmount = indemnification,
                    IndemnificationRequired = indemnificationRequired,
                    IndemnificationReason = indemnificationReason,
                    RequesterIpAddress = ipAddress,
                    RequesterUserAgent = userAgent
                };
                db.LeaseTerminationRequests.Add(terminationRequest);

                // Criar comunicação legal
                var content = lease.IsOpenEnded
                    ? $"Denúncia do contrato de arrendamento de duração indeterminada (Art. 1100.º n.º 1 CC). " +
                      $"O inquilino comunicou a sua intenção de terminar o contrato em {proposedDate:dd/MM/yyyy}. " +
                      $"Pré-aviso legal: {noticeDays} dias. Sem indemnização (pré-aviso cumprido). " +
                      $"Motivo: {dto.Reason}"
                    : $"Denúncia antecipada do contrato de arrendamento (Art. 1098.º CC). " +
                      $"O inquilino comunicou a sua intenção de terminar o contrato em {proposedDate:dd/MM/yyyy}. " +
                      $"Pré-aviso legal: {noticeDays} dias. " +
                      (indemnificationRequired
                          ? $"Indemnização devida: {indemnification:F2}€. "
                          : "Sem indemnização (pré-aviso cumprido). ") +
                      $"Motivo: {dto.Reason}";

                var legalLog = new LegalCommunicationLog
                {
                    LeaseId = leaseId,
                    CommunicationType = "EarlyTerminationNotice",
                    SenderId = userId,
                    RecipientId = lease.LandlordId,
                    Content = content,
                    SentAt = DateTime.UtcNow,
                    SenderIpAddress = ipAddress,
                    SenderUserAgent = userAgent,
                    ContentHash = ComputeSha256(content)
                };
                db.LegalCommunicationLogs.Add(legalLog);

                await db.SaveChangesAsync();

                // Notificação ao senhorio
                await notificationService.SendNotificationAsync(
                    lease.LandlordId, "EarlyTermination",
                    $"O inquilino solicitou a denúncia antecipada do contrato. Data proposta de saída: {proposedDate:dd/MM/yyyy}.",
                    lease.Id);

                // Email ao senhorio
                var landlordUser = await identityDb.Users.FindAsync(lease.LandlordId);
                if (landlordUser?.Email != null)
                {
                    var renderedTemplate = await communicationContentService.RenderEmailTemplateAsync(
                        CommunicationEmailTemplateKeys.LeaseEarlyTerminationNotice,
                        new Dictionary<string, string?>
                        {
                            ["LeaseReference"] = leaseId.ToString()[..8],
                            ["ProposedTerminationDate"] = proposedDate.ToString("dd/MM/yyyy"),
                            ["NoticeDays"] = $"{noticeDays} dias",
                            ["IndemnificationAmount"] = indemnificationRequired && indemnification.HasValue ? $"{indemnification.Value:F2}€" : string.Empty,
                            ["Reason"] = dto.Reason
                        });
                    await emailService.SendEmailAsync(landlordUser.Email, renderedTemplate.Subject, renderedTemplate.BodyHtml);
                }

                return Results.Ok(new EarlyTerminationResultDto
                {
                    TerminationRequestId = terminationRequest.Id,
                    ProposedTerminationDate = proposedDate,
                    EarliestTerminationDate = earliestDate,
                    RequiredNoticeDays = noticeDays,
                    IndemnificationAmount = indemnification,
                    IndemnificationRequired = indemnificationRequired,
                    IndemnificationReason = indemnificationReason,
                    Status = "Pending"
                });
            }).RequireAuthorization();

        group.MapGet("/{leaseId:guid}/termination-requests",
            async (Guid leaseId, LeasingDbContext db, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                var lease = await db.Leases.FindAsync(leaseId);
                if (lease == null) return Results.NotFound("Arrendamento não encontrado.");
                if (userId != lease.TenantId && userId != lease.LandlordId)
                    return Results.Forbid();

                var requests = await db.LeaseTerminationRequests
                    .Where(r => r.LeaseId == leaseId)
                    .OrderByDescending(r => r.RequestedAt)
                    .Select(r => new
                    {
                        r.Id,
                        r.TerminationType,
                        r.Reason,
                        r.RequestedAt,
                        r.RequiredNoticeDays,
                        r.EarliestTerminationDate,
                        r.ProposedTerminationDate,
                        r.OneThirdDate,
                        r.IndemnificationAmount,
                        r.IndemnificationRequired,
                        r.IndemnificationReason,
                        r.Status,
                        r.ProcessedAt
                    })
                    .ToListAsync();

                return Results.Ok(requests);
            }).RequireAuthorization();

        // ── Necessidade de Habitação (Art. 1102.º CC) — denúncia pelo senhorio ──

        // POST /api/leases/{leaseId}/request-housing-need — denúncia pelo senhorio para
        // habitação própria permanente (ou descendente de 1.º grau): pré-aviso de 6 meses +
        // indemnização de 12 rendas mensais (Art. 1102.º CC).
        // LIMITAÇÃO: o modelo Property não regista a data de aquisição/propriedade, pelo que o
        // requisito de propriedade há ≥2 anos (Art. 1102.º n.º 1 CC) não é verificável
        // automaticamente — o senhorio declara-o expressamente no pedido
        // (DeclaresOwnershipOverTwoYears); a verificação documental fica para uma fase posterior.
        group.MapPost("/{leaseId:guid}/request-housing-need",
            async (Guid leaseId, [FromBody] RequestHousingNeedDto dto,
                   LeasingDbContext db, INotificationService notificationService,
                   HttpContext httpContext, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                var lease = await db.Leases.FindAsync(leaseId);
                if (lease == null) return Results.NotFound("Arrendamento não encontrado.");

                if (userId != lease.LandlordId)
                    return Results.Json(new { error = "Apenas o senhorio pode denunciar o contrato para necessidade de habitação (Art. 1102.º CC)." }, statusCode: 403);

                if (lease.Status != LeaseStatus.Active)
                    return Results.BadRequest("Apenas contratos ativos podem ser denunciados para necessidade de habitação (Art. 1102.º CC).");

                if (!lease.IsOpenEnded)
                    return Results.BadRequest(
                        "Nos termos do Art. 1102.º do Código Civil, a denúncia para necessidade de habitação aplica-se " +
                        "apenas a contratos de duração indeterminada (sem prazo). Nos contratos com prazo certo, " +
                        "o senhorio dispõe da oposição à renovação (Art. 1097.º CC).");

                if (lease.HousingPurpose == LeaseRegime.NonPermanentHousing)
                    return Results.BadRequest(
                        "A denúncia para necessidade de habitação (Art. 1102.º CC) aplica-se apenas a contratos com finalidade de habitação permanente.");

                var beneficiaryName = dto.BeneficiaryName?.Trim();
                if (string.IsNullOrEmpty(beneficiaryName))
                    return Results.BadRequest("Indica o nome do beneficiário da habitação (Art. 1102.º CC).");

                var relation = dto.BeneficiaryRelation?.Trim();
                if (relation is not ("Self" or "FirstDegreeDescendant"))
                    return Results.BadRequest("O beneficiário da habitação tem de ser o próprio senhorio ou um descendente de 1.º grau (Art. 1102.º CC).");

                if (!dto.DeclaresOwnershipOverTwoYears)
                    return Results.BadRequest(
                        "Nos termos do Art. 1102.º n.º 1 do Código Civil, a denúncia para necessidade de habitação exige " +
                        "propriedade do prédio há mais de 2 anos. A plataforma não regista a data de aquisição do imóvel, " +
                        "pelo que este requisito não pode ser verificado automaticamente e exige a declaração expressa do senhorio.");

                if (!dto.DeclaresNoOwnHomeOverOneYear)
                    return Results.BadRequest(
                        "Nos termos do Art. 1102.º n.º 1 b) do Código Civil, a denúncia para necessidade de habitação exige " +
                        "que o senhorio não tenha, há mais de 1 ano, outra casa própria que satisfaça as necessidades " +
                        "de habitação própria ou do seu descendente, pelo que é necessária a declaração expressa deste requisito.");

                var hasPending = await db.LeaseTerminationRequests
                    .AnyAsync(r => r.LeaseId == leaseId && r.Status == "Pending");
                if (hasPending)
                    return Results.BadRequest("Já existe um pedido de terminação pendente para este contrato.");

                var ipAddress = IpHashHelper.Hash(httpContext.Connection.RemoteIpAddress?.ToString()) ?? "unknown";
                var userAgent = UserAgentHelper.Simplify(httpContext.Request.Headers.UserAgent.ToString());

                var now = DateTime.UtcNow;
                var proposedDate = now.AddMonths(6);
                var noticeDays = (proposedDate.Date - now.Date).Days;
                var indemnification = Math.Round(lease.MonthlyRent * 12m, 2, MidpointRounding.AwayFromZero);

                var terminationRequest = new LeaseTerminationRequest
                {
                    LeaseId = leaseId,
                    RequestedById = userId,
                    TerminationType = "HousingNeed",
                    Reason = dto.Reason ?? string.Empty,
                    RequiredNoticeDays = noticeDays,
                    EarliestTerminationDate = proposedDate,
                    ProposedTerminationDate = proposedDate,
                    DeclaresNoAlternativeHousing = dto.DeclaresNoOwnHomeOverOneYear,
                    BeneficiaryName = beneficiaryName,
                    BeneficiaryRelation = relation,
                    IndemnificationAmount = indemnification,
                    IndemnificationRequired = true,
                    IndemnificationReason = $"Indemnização de 12 rendas mensais (Art. 1102.º n.º 1 CC): {lease.MonthlyRent:F2}€ × 12 = {indemnification:F2}€.",
                    RequesterIpAddress = ipAddress,
                    RequesterUserAgent = userAgent
                };
                db.LeaseTerminationRequests.Add(terminationRequest);

                var content = $"Denúncia do contrato pelo senhorio para necessidade de habitação (Art. 1102.º do Código Civil). " +
                    $"O senhorio comunica a denúncia para habitação própria permanente do beneficiário {beneficiaryName} " +
                    $"({(relation == "Self" ? "próprio senhorio" : "descendente de 1.º grau")}). " +
                    $"Requisitos legais do Art. 1102.º n.º 1 CC (propriedade há ≥2 anos e ausência de outra habitação própria há ≥1 ano): declaração do senhorio, não verificada pela plataforma. " +
                    $"Pré-aviso legal: 6 meses — o contrato termina em {proposedDate:dd/MM/yyyy}. " +
                    $"Indemnização devida ao inquilino: 12 rendas mensais = {indemnification:F2}€ (Art. 1102.º n.º 1 CC).";

                db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                {
                    LeaseId = leaseId,
                    TerminationRequestId = terminationRequest.Id,
                    CommunicationType = "HousingNeedNotice",
                    SenderId = userId,
                    RecipientId = lease.TenantId,
                    Content = content,
                    SentAt = now,
                    SenderIpAddress = ipAddress,
                    SenderUserAgent = userAgent,
                    ContentHash = ComputeSha256(content)
                });

                await db.SaveChangesAsync();

                await notificationService.SendNotificationAsync(
                    lease.TenantId, "HousingNeed",
                    $"O senhorio denunciou o contrato para necessidade de habitação (Art. 1102.º CC). " +
                    $"O contrato termina em {proposedDate:dd/MM/yyyy} e é devida indemnização de 12 rendas ({indemnification:F2}€).",
                    lease.Id);

                return Results.Ok(new
                {
                    TerminationRequestId = terminationRequest.Id,
                    ProposedTerminationDate = proposedDate,
                    RequiredNoticeDays = noticeDays,
                    IndemnificationAmount = indemnification,
                    IndemnificationRequired = true,
                    Status = "Pending"
                });
            }).RequireAuthorization();

        // ── Atualização de Renda (Art. 1077.º CC + Art. 24.º NRAU) ──

        group.MapGet("/{leaseId:guid}/rent-increase-info",
            async (Guid leaseId, LeasingDbContext db, [FromServices] IIneCoefficientService ineCoefficients, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                var lease = await db.Leases.FindAsync(leaseId);
                if (lease == null) return Results.NotFound("Arrendamento não encontrado.");
                if (userId != lease.TenantId && userId != lease.LandlordId)
                    return Results.Forbid();

                // Verificar último aumento
                var lastIncrease = await db.RentIncreaseRequests
                    .Where(r => r.LeaseId == leaseId && r.Applied)
                    .OrderByDescending(r => r.ProcessedAt)
                    .FirstOrDefaultAsync();

                var lastIncreaseDate = lastIncrease?.ProcessedAt;
                var referenceDate = lastIncreaseDate ?? lease.StartDate;
                var oneYearAfter = referenceDate.AddYears(1);
                var canIncreaseNow = lease.Status == LeaseStatus.Active
                    && userId == lease.LandlordId
                    && DateTime.UtcNow >= oneYearAfter;

                string? cannotReason = null;
                if (lease.Status != LeaseStatus.Active)
                    cannotReason = "O contrato não está ativo.";
                else if (userId != lease.LandlordId)
                    cannotReason = "Apenas o senhorio pode solicitar atualização de renda.";
                else if (DateTime.UtcNow < oneYearAfter)
                    cannotReason = $"A atualização só é possível após {oneYearAfter:dd/MM/yyyy} (1 ano desde o início ou última atualização).";

                var hasPending = await db.RentIncreaseRequests
                    .AnyAsync(r => r.LeaseId == leaseId && (r.Status == "Pending" || r.Status == "Contested"));
                if (hasPending)
                {
                    canIncreaseNow = false;
                    cannotReason = "Já existe um pedido de aumento de renda pendente.";
                }

                // Coeficiente atual — falha explícita se o ano não tiver coeficiente configurado
                // (nunca aplicar silenciosamente 1.0; Art. 24.º do NRAU).
                var nextEffectiveDate = DateTime.UtcNow.AddDays(30);
                if (nextEffectiveDate >= lease.EndDate)
                {
                    canIncreaseNow = false;
                    cannotReason = "O contrato termina antes de a atualização poder produzir efeitos.";
                }
                var currentYear = nextEffectiveDate.Year;
                decimal currentCoeff = 0m;
                decimal proposedRent = 0m;
                decimal increasePercentage = 0m;
                string? coefficientError = null;

                try
                {
                    currentCoeff = ineCoefficients.GetCoefficient(currentYear);
                }
                catch (InvalidOperationException ex)
                {
                    coefficientError = ex.Message;
                    canIncreaseNow = false;
                    cannotReason = ex.Message;
                }

                if (coefficientError == null)
                {
                    proposedRent = RentIncreaseRequest.CalculateNewRent(lease.MonthlyRent, currentCoeff);
                    increasePercentage = Math.Round((currentCoeff - 1) * 100, 4);
                }

                // Acumulação (se não aumentou nos últimos 3 anos)
                var lastIncreaseYear = lastIncrease?.CoefficientYear ?? lease.StartDate.Year;
                var yearsWithout = currentYear - lastIncreaseYear;
                var canAccumulate = yearsWithout > 1;
                decimal? accCoeff = null;
                decimal? accRent = null;
                decimal? accPercentage = null;
                string? accDetails = null;

                if (canAccumulate && coefficientError == null)
                {
                    try
                    {
                        var (coefficient, details) = ineCoefficients.GetAccumulatedCoefficient(lastIncreaseYear, currentYear);
                        accCoeff = coefficient;
                        accRent = RentIncreaseRequest.CalculateNewRent(lease.MonthlyRent, coefficient);
                        accPercentage = Math.Round((coefficient - 1) * 100, 4);
                        accDetails = details;
                    }
                    catch (InvalidOperationException ex)
                    {
                        // Ano sem coeficiente configurado — sem no-op silencioso.
                        canAccumulate = false;
                        accDetails = ex.Message;
                    }
                }

                return Results.Ok(new RentIncreaseInfoDto
                {
                    LeaseId = leaseId,
                    CurrentRent = lease.MonthlyRent,
                    CurrentCoefficient = currentCoeff,
                    CoefficientYear = currentYear,
                    ProposedRent = proposedRent,
                    IncreasePercentage = increasePercentage,
                    IncreaseAmount = proposedRent - lease.MonthlyRent,
                    CanIncreaseNow = canIncreaseNow,
                    CannotIncreaseReason = cannotReason,
                    EarliestIncreaseDate = canIncreaseNow ? null : oneYearAfter,
                    CanAccumulate = canAccumulate,
                    AccumulatedCoefficient = accCoeff,
                    AccumulatedProposedRent = accRent,
                    AccumulatedIncreasePercentage = accPercentage,
                    AccumulatedDetails = accDetails,
                    HasPendingRequest = hasPending,
                    LastIncreaseDate = lastIncreaseDate
                });
            }).RequireAuthorization();

        group.MapPost("/{leaseId:guid}/request-rent-increase",
            async (Guid leaseId, [FromBody] RequestRentIncreaseDto dto,
                   LeasingDbContext db, IdentityDbContext identityDb, [FromServices] IIneCoefficientService ineCoefficients,
                   INotificationService notificationService, IEmailService emailService, ICommunicationContentService communicationContentService,
                   HttpContext httpContext, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                var lease = await db.Leases.FindAsync(leaseId);
                if (lease == null) return Results.NotFound("Arrendamento não encontrado.");
                if (userId != lease.LandlordId)
                    return Results.Json(new { error = "Apenas o senhorio pode solicitar atualização de renda." }, statusCode: 403);
                if (lease.Status != LeaseStatus.Active)
                    return Results.BadRequest("Apenas contratos ativos podem ter a renda atualizada.");

                // Verificar 1 ano desde último aumento ou início
                var lastIncrease = await db.RentIncreaseRequests
                    .Where(r => r.LeaseId == leaseId && r.Applied)
                    .OrderByDescending(r => r.ProcessedAt)
                    .FirstOrDefaultAsync();

                var referenceDate = lastIncrease?.ProcessedAt ?? lease.StartDate;
                if (DateTime.UtcNow < referenceDate.AddYears(1))
                    return Results.BadRequest($"A atualização só é possível após {referenceDate.AddYears(1):dd/MM/yyyy} (1 ano desde o início ou última atualização).");

                // Verificar pedido pendente
                var hasPending = await db.RentIncreaseRequests
                    .AnyAsync(r => r.LeaseId == leaseId && (r.Status == "Pending" || r.Status == "Contested"));
                if (hasPending)
                    return Results.BadRequest("Já existe um pedido de aumento de renda pendente.");

                var ipAddress = IpHashHelper.Hash(httpContext.Connection.RemoteIpAddress?.ToString()) ?? "unknown";
                var userAgent = UserAgentHelper.Simplify(httpContext.Request.Headers.UserAgent.ToString());

                // Calcular coeficiente — um ano sem coeficiente configurado rejeita o pedido
                // em vez de aplicar silenciosamente 1.0 (Art. 24.º do NRAU).
                var effectiveDate = DateTime.UtcNow.AddDays(30);
                if (effectiveDate >= lease.EndDate)
                    return Results.BadRequest("O contrato termina antes de a atualização poder produzir efeitos.");
                decimal coefficient;
                string details;
                bool accumulated = false;

                try
                {
                    if (dto.UseAccumulated)
                    {
                        var lastYear = lastIncrease?.CoefficientYear ?? lease.StartDate.Year;
                        (coefficient, details) = ineCoefficients.GetAccumulatedCoefficient(lastYear, effectiveDate.Year);
                        accumulated = effectiveDate.Year - lastYear > 1;
                    }
                    else
                    {
                        coefficient = ineCoefficients.GetCoefficient(effectiveDate.Year);
                        details = $"Coeficiente {effectiveDate.Year}: {coefficient}";
                    }
                }
                catch (InvalidOperationException ex)
                {
                    return Results.BadRequest(ex.Message);
                }

                var newRent = RentIncreaseRequest.CalculateNewRent(lease.MonthlyRent, coefficient);
                var percentage = Math.Round((coefficient - 1) * 100, 4);
                var contestDeadline = effectiveDate;

                var request = new RentIncreaseRequest
                {
                    LeaseId = leaseId,
                    RequestedById = userId,
                    CurrentRent = lease.MonthlyRent,
                    ProposedRent = newRent,
                    IncreasePercentage = percentage,
                    CoefficientApplied = coefficient,
                    CoefficientYear = effectiveDate.Year,
                    AccumulatedCoefficients = accumulated,
                    AccumulatedDetails = accumulated ? details : null,
                    EffectiveDate = effectiveDate,
                    ContestationDeadline = contestDeadline,
                    RequesterIpAddress = ipAddress,
                    RequesterUserAgent = userAgent
                };
                db.RentIncreaseRequests.Add(request);

                // Comunicação legal
                var content = $"Atualização de renda comunicada pelo senhorio (Art. 1077.º CC / Art. 24.º NRAU). " +
                    $"Renda atual: {lease.MonthlyRent:F2}€. Nova renda proposta: {newRent:F2}€ " +
                    $"(aumento de {percentage}%, coeficiente {coefficient}). " +
                    $"Data de entrada em vigor: {effectiveDate:dd/MM/yyyy}. " +
                    $"Prazo para contestação: {contestDeadline:dd/MM/yyyy}. " +
                    (accumulated ? $"Coeficientes acumulados: {details}." : $"Coeficiente {effectiveDate.Year}: {coefficient}.");

                db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                {
                    LeaseId = leaseId,
                    CommunicationType = "RentIncreaseNotice",
                    RentIncreaseRequestId = request.Id,
                    SenderId = userId,
                    RecipientId = lease.TenantId,
                    Content = content,
                    SentAt = DateTime.UtcNow,
                    SenderIpAddress = ipAddress,
                    SenderUserAgent = userAgent,
                    ContentHash = ComputeSha256(content)
                });

                await db.SaveChangesAsync();

                // Notificação ao inquilino
                await notificationService.SendNotificationAsync(
                    lease.TenantId, "RentIncrease",
                    $"O senhorio comunicou uma atualização de renda de {lease.MonthlyRent:F2}€ para {newRent:F2}€ (aumento de {percentage}%). " +
                    $"Entra em vigor a {effectiveDate:dd/MM/yyyy}. Tem até {contestDeadline:dd/MM/yyyy} para contestar.",
                    lease.Id);

                // Email ao inquilino
                var tenantUser = await identityDb.Users.FindAsync(lease.TenantId);
                if (tenantUser?.Email != null)
                {
                    var renderedTemplate = await communicationContentService.RenderEmailTemplateAsync(
                        CommunicationEmailTemplateKeys.LeaseRentIncreaseNotice,
                        new Dictionary<string, string?>
                        {
                            ["LeaseReference"] = leaseId.ToString()[..8],
                            ["CurrentRent"] = $"{lease.MonthlyRent:F2}€",
                            ["NewRent"] = $"{newRent:F2}€ (aumento de {percentage}%)",
                            ["IncreasePercentage"] = $"{percentage}%",
                            ["CoefficientApplied"] = $"{coefficient}",
                            ["EffectiveDate"] = effectiveDate.ToString("dd/MM/yyyy"),
                            ["ContestationDeadline"] = contestDeadline.ToString("dd/MM/yyyy")
                        });
                    await emailService.SendEmailAsync(tenantUser.Email, renderedTemplate.Subject, renderedTemplate.BodyHtml);
                }

                return Results.Ok(new RentIncreaseResultDto
                {
                    RequestId = request.Id,
                    CurrentRent = lease.MonthlyRent,
                    NewRent = newRent,
                    IncreasePercentage = percentage,
                    CoefficientApplied = coefficient,
                    EffectiveDate = effectiveDate,
                    ContestationDeadline = contestDeadline,
                    Status = "Pending"
                });
            }).RequireAuthorization();

        group.MapPost("/{leaseId:guid}/rent-increase/{requestId:guid}/contest",
            async (Guid leaseId, Guid requestId, [FromBody] ContestRentIncreaseDto dto,
                   LeasingDbContext db, IdentityDbContext identityDb,
                   INotificationService notificationService, IEmailService emailService, ICommunicationContentService communicationContentService,
                   HttpContext httpContext, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                var lease = await db.Leases.FindAsync(leaseId);
                if (lease == null) return Results.NotFound("Arrendamento não encontrado.");
                if (userId != lease.TenantId)
                    return Results.Json(new { error = "Apenas o inquilino pode contestar a atualização de renda." }, statusCode: 403);

                var request = await db.RentIncreaseRequests.FindAsync(requestId);
                if (request == null || request.LeaseId != leaseId)
                    return Results.NotFound("Pedido de aumento não encontrado.");
                if (request.Status != "Pending")
                    return Results.BadRequest("Este pedido já não pode ser contestado.");
                if (DateTime.UtcNow > request.ContestationDeadline)
                    return Results.BadRequest($"O prazo para contestação expirou em {request.ContestationDeadline:dd/MM/yyyy}.");
                if (string.IsNullOrWhiteSpace(dto.Reason))
                    return Results.BadRequest("O motivo da contestação é obrigatório.");

                var ipAddress = IpHashHelper.Hash(httpContext.Connection.RemoteIpAddress?.ToString()) ?? "unknown";
                var userAgent = UserAgentHelper.Simplify(httpContext.Request.Headers.UserAgent.ToString());

                request.Status = "Contested";
                request.Contested = true;
                request.ContestedAt = DateTime.UtcNow;
                request.ContestationReason = dto.Reason;

                // Comunicação legal
                var content = $"Contestação de atualização de renda pelo inquilino (Art. 1077.º CC). " +
                    $"O inquilino contesta o aumento de {request.CurrentRent:F2}€ para {request.ProposedRent:F2}€. " +
                    $"Motivo: {dto.Reason}";

                db.LegalCommunicationLogs.Add(new LegalCommunicationLog
                {
                    LeaseId = leaseId,
                    CommunicationType = "RentIncreaseContestation",
                    RentIncreaseRequestId = request.Id,
                    SenderId = userId,
                    RecipientId = lease.LandlordId,
                    Content = content,
                    SentAt = DateTime.UtcNow,
                    SenderIpAddress = ipAddress,
                    SenderUserAgent = userAgent,
                    ContentHash = ComputeSha256(content)
                });

                await db.SaveChangesAsync();

                // Notificação ao senhorio
                await notificationService.SendNotificationAsync(
                    lease.LandlordId, "RentIncreaseContested",
                    $"O inquilino contestou a atualização de renda. Motivo: {dto.Reason}",
                    lease.Id);

                // Email ao senhorio
                var landlordUser = await identityDb.Users.FindAsync(lease.LandlordId);
                if (landlordUser?.Email != null)
                {
                    var renderedTemplate = await communicationContentService.RenderEmailTemplateAsync(
                        CommunicationEmailTemplateKeys.LeaseRentIncreaseContestation,
                        new Dictionary<string, string?>
                        {
                            ["LeaseReference"] = leaseId.ToString()[..8],
                            ["CurrentRent"] = $"{request.CurrentRent:F2}€",
                            ["NewRent"] = $"{request.ProposedRent:F2}€",
                            ["Reason"] = dto.Reason
                        });
                    await emailService.SendEmailAsync(landlordUser.Email, renderedTemplate.Subject, renderedTemplate.BodyHtml);
                }

                return Results.Ok(new { message = "Contestação registada com sucesso.", requestId = request.Id, status = request.Status });
            }).RequireAuthorization();

        group.MapGet("/{leaseId:guid}/rent-increase-history",
            async (Guid leaseId, LeasingDbContext db, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                var lease = await db.Leases.FindAsync(leaseId);
                if (lease == null) return Results.NotFound("Arrendamento não encontrado.");
                if (userId != lease.TenantId && userId != lease.LandlordId)
                    return Results.Forbid();

                var history = await db.RentIncreaseRequests
                    .Where(r => r.LeaseId == leaseId)
                    .OrderByDescending(r => r.RequestedAt)
                    .Select(r => new
                    {
                        r.Id,
                        r.CurrentRent,
                        r.ProposedRent,
                        r.IncreasePercentage,
                        r.CoefficientApplied,
                        r.CoefficientYear,
                        r.AccumulatedCoefficients,
                        r.AccumulatedDetails,
                        r.RequestedAt,
                        r.EffectiveDate,
                        r.ContestationDeadline,
                        r.Status,
                        r.Contested,
                        r.ContestedAt,
                        r.ContestationReason,
                        r.Applied,
                        r.ProcessedAt
                    })
                    .ToListAsync();

                return Results.Ok(history);
            }).RequireAuthorization();

        // PUT /api/leases/{leaseId}/tax-registration — Registar contrato nas Finanças com extração automática
        group.MapPut("/{leaseId:guid}/tax-registration",
            async (Guid leaseId, IFormFile document, LeasingDbContext db, ClaimsPrincipal user, IGeminiDocumentService geminiService, IUserService userService) =>
            {
                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                if (document == null || document.Length == 0)
                    return Results.BadRequest("É obrigatório enviar o comprovativo de registo da AT.");

                var allowedExtensions = new[] { ".pdf", ".jpg", ".jpeg", ".png", ".webp" };
                var extension = Path.GetExtension(document.FileName).ToLowerInvariant();
                if (!allowedExtensions.Contains(extension))
                    return Results.BadRequest("Formato de ficheiro inválido. Usa PDF, JPG, PNG ou WEBP.");

                var lease = await db.Leases
                    .Include(l => l.History)
                    .FirstOrDefaultAsync(l => l.Id == leaseId);
                if (lease == null) return Results.NotFound("Arrendamento não encontrado.");
                if (userId != lease.LandlordId) return Results.Forbid();
                if (lease.IsRegisteredWithTaxAuthority)
                    return Results.BadRequest("Este contrato já se encontra registado nas Finanças.");

                var landlord = await userService.GetProfileAsync(userId);
                if (landlord == null)
                    return Results.NotFound("Utilizador não encontrado.");
                if (string.IsNullOrWhiteSpace(landlord.Nif) || string.IsNullOrWhiteSpace(landlord.Name))
                    return Results.BadRequest("Para validar o comprovativo, o senhorio deve ter Nome e NIF preenchidos no perfil.");

                TaxRegistrationValidationResponse extraction;
                await using (var stream = document.OpenReadStream())
                {
                    extraction = await geminiService.ExtractDocumentAsync<TaxRegistrationValidationResponse>(
                        stream,
                        document.FileName,
                        DocumentPrompts.RegistoAtTaxValidation);
                }

                var validationError = ValidateTaxRegistrationExtraction(extraction, landlord.Name, landlord.Nif);
                if (validationError != null)
                    return Results.BadRequest(validationError);

                var extractedReference = extraction.AtRegistrationNumber?.Trim();
                if (string.IsNullOrWhiteSpace(extractedReference))
                    return Results.BadRequest("Não foi possível extrair a referência do comprovativo da AT.");

                lease.IsRegisteredWithTaxAuthority = true;
                lease.TaxRegistrationDate = DateTime.UtcNow;
                lease.TaxRegistrationReference = extractedReference;
                lease.UpdatedAt = DateTime.UtcNow;

                lease.History.Add(new LeaseHistory
                {
                    LeaseId = lease.Id,
                    ActorId = userId,
                    Action = "TaxRegistered",
                    Message = $"Contrato registado nas Finanças (validação automática com comprovativo). Referência: {extractedReference}"
                });

                await db.SaveChangesAsync();
                return Results.Ok(new
                {
                    message = "Registo nas Finanças confirmado com sucesso após validação automática do comprovativo.",
                    reference = extractedReference
                });
            }).RequireAuthorization();

        // Simula registo nas Finanças sem comprovativo nem chamada à IA.
        group.MapPost("/{leaseId:guid}/tax-registration/simulate",
            async (Guid leaseId, LeasingDbContext db, ClaimsPrincipal user, IWebHostEnvironment env, IStagingAccessService stagingAccessService) =>
            {
                if (!await StagingSimulationPolicy.IsEnabledAsync(env, stagingAccessService))
                    return Results.NotFound();

                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                var lease = await db.Leases
                    .Include(l => l.History)
                    .FirstOrDefaultAsync(l => l.Id == leaseId);
                if (lease == null) return Results.NotFound("Arrendamento não encontrado.");
                if (userId != lease.LandlordId) return Results.Forbid();
                if (lease.IsRegisteredWithTaxAuthority)
                    return Results.BadRequest("Este contrato já se encontra registado nas Finanças.");

                var fakeReference = $"DEV-{DateTime.UtcNow:yyyyMMddHHmmss}";
                lease.IsRegisteredWithTaxAuthority = true;
                lease.TaxRegistrationDate = DateTime.UtcNow;
                lease.TaxRegistrationReference = fakeReference;
                lease.UpdatedAt = DateTime.UtcNow;

                lease.History.Add(new LeaseHistory
                {
                    LeaseId = lease.Id,
                    ActorId = userId,
                    Action = "TaxRegistered",
                    Message = $"[DEV] Registo nas Finanças simulado. Referência: {fakeReference}"
                });

                await db.SaveChangesAsync();
                return Results.Ok(new
                {
                    message = "[DEV] Registo nas Finanças simulado com sucesso.",
                    reference = fakeReference
                });
            }).RequireAuthorization();

        // ═══════════════════════════════════════════════════════════════════
        // ── Mora e Resolução por Incumprimento (Arts. 1041.º, 1083.º e 1084.º CC) ──
        // Região própria do motor legal de rendas em atraso (IArrearsService).
        // ═══════════════════════════════════════════════════════════════════

        // GET /api/leases/{leaseId}/arrears — mapa de rendas em atraso (mora) do contrato
        group.MapGet("/{leaseId:guid}/arrears",
            async (Guid leaseId, [FromServices] IArrearsService arrearsService, LeasingDbContext db, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                var lease = await db.Leases.FindAsync(leaseId);
                if (lease == null) return Results.NotFound("Arrendamento não encontrado.");
                if (userId != lease.TenantId && userId != lease.LandlordId && userId != lease.CoTenantId)
                    return Results.Forbid();

                var ledger = await arrearsService.GetArrearsLedgerAsync(leaseId);
                return ledger == null ? Results.NotFound() : Results.Ok(ledger);
            }).RequireAuthorization();

        // POST /api/leases/{leaseId}/request-breach-resolution — resolução por incumprimento
        // (Art. 1083.º CC). Fundamento "ArrearsMonths" (n.º 3): ≥3 meses de rendas em mora.
        // Fundamento "LateFrequency" (n.º 4): repetição de atrasos (mais de 4 em 12 meses) com
        // aviso escrito por registo (n.º 6) — sem prazo de sanação.
        group.MapPost("/{leaseId:guid}/request-breach-resolution",
            async (Guid leaseId,
                   [FromServices] IArrearsService arrearsService, HttpContext httpContext, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                var dto = await ReadOptionalJsonAsync<RequestBreachResolutionDto>(httpContext);
                var ipAddress = IpHashHelper.Hash(httpContext.Connection.RemoteIpAddress?.ToString()) ?? "unknown";
                var userAgent = UserAgentHelper.Simplify(httpContext.Request.Headers.UserAgent.ToString());

                var ground = BreachResolutionGround.ArrearsMonths;
                if (!string.IsNullOrWhiteSpace(dto?.Ground))
                {
                    if (!Enum.TryParse<BreachResolutionGround>(dto.Ground, ignoreCase: true, out var parsedGround) || !Enum.IsDefined(parsedGround))
                        return Results.BadRequest("Fundamento de resolução inválido. Valores aceites: ArrearsMonths, LateFrequency.");
                    ground = parsedGround;
                }

                try
                {
                    var request = await arrearsService.RequestBreachResolutionAsync(
                        leaseId, userId, dto?.Reason, ipAddress, userAgent, isAdmin: false, ground, dto?.Notice);

                    return Results.Ok(new
                    {
                        request.Id,
                        request.TerminationType,
                        request.RequestedAt,
                        request.CureDeadline,
                        request.ProposedTerminationDate,
                        request.IndemnificationAmount,
                        request.Status,
                        request.ArrearsEvidence
                    });
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
            }).RequireAuthorization();

        // POST /api/leases/{leaseId}/cure-breach-resolution — sanação da resolução
        // Article 1084 applies once per lease to eligible non-payment resolutions.
        // Aceita pedido do inquilino (após pagamento das rendas) ou confirmação do senhorio.
        group.MapPost("/{leaseId:guid}/cure-breach-resolution",
            async (Guid leaseId, [FromServices] IArrearsService arrearsService, HttpContext httpContext, ClaimsPrincipal user) =>
            {
                if (!TryGetUserId(user, out var userId))
                    return Results.Unauthorized();

                var dto = await ReadOptionalJsonAsync<CureBreachResolutionDto>(httpContext);
                var ipAddress = IpHashHelper.Hash(httpContext.Connection.RemoteIpAddress?.ToString()) ?? "unknown";
                var userAgent = UserAgentHelper.Simplify(httpContext.Request.Headers.UserAgent.ToString());

                try
                {
                    await arrearsService.CureBreachResolutionAsync(
                        leaseId, userId, ipAddress, userAgent,
                        isAdmin: false, confirmationNote: dto?.Note);

                    return Results.Ok(new
                    {
                        message = "Resolução sanada com sucesso (Art. 1084.º CC). O contrato mantém-se em vigor. " +
                                  "O direito de sanação foi usado e não pode ser usado novamente neste contrato."
                    });
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
            }).RequireAuthorization();

        // ── EMBEDDED SIGNING (Phase 1) ──

        // Step 1: Request PIN code (authenticated)
        group.MapPost("/{leaseId:guid}/request-signing-pin",
            async (Guid leaseId, HttpContext ctx,
                   DocumentSigningPinService pinSvc) =>
            {
                if (!TryGetUserId(ctx.User, out var userId))
                    return Results.Unauthorized();
                try
                {
                    var result = await pinSvc.RequestPinAsync(userId, leaseId);
                    return Results.Ok(result);
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
            }).RequireAuthorization();

        // Step 2: Verify PIN + get embedded signing URL (authenticated)
        group.MapPost("/{leaseId:guid}/verify-signing-pin",
            async (Guid leaseId, VerifyPinRequest body, HttpContext ctx,
                   DocumentSigningPinService pinSvc, ISigningProviderService svc) =>
            {
                if (!TryGetUserId(ctx.User, out var userId))
                    return Results.Unauthorized();
                try
                {
                    var valid = await pinSvc.VerifyPinAsync(userId, leaseId, body.Code);
                    if (!valid)
                        return Results.BadRequest(new { error = "Código inválido ou expirado." });
                    var result = await svc.InitiateEmbeddedSigningAsync(leaseId, userId);
                    return Results.Ok(result);
                }
                catch (KeyNotFoundException e) { return Results.NotFound(e.Message); }
                catch (UnauthorizedAccessException e) { return Results.Forbid(); }
                catch (InvalidOperationException e) { return Results.BadRequest(e.Message); }
            }).RequireAuthorization();

        // Guest guarantor: request PIN (token-based, unauthenticated)
        guest.MapPost("/request-signing-pin",
            async (string token, DocumentSigningPinService pinSvc) =>
            {
                try
                {
                    var result = await pinSvc.RequestPinForGuestAsync(token);
                    return Results.Ok(result);
                }
                catch (NotImplementedException) { return Results.StatusCode(501); }
            });

        // Guest guarantor: verify PIN + get embedded signing URL (token-based)
        guest.MapPost("/verify-signing-pin",
            async (string token, VerifyPinRequest body,
                   DocumentSigningPinService pinSvc, ISigningProviderService svc) =>
            {
                try
                {
                    var valid = await pinSvc.VerifyPinForGuestAsync(token, body.Code);
                    if (!valid)
                        return Results.BadRequest(new { error = "Código inválido ou expirado." });
                    var result = await svc.InitiateEmbeddedSigningForGuestAsync(token);
                    return Results.Ok(result);
                }
                catch (NotImplementedException) { return Results.StatusCode(501); }
            });

        // Webhook: Documenso (no auth — HMAC verified in handler)
        app.MapPost("/api/leases/signature-webhook/documenso",
            async (HttpContext ctx, ISigningProviderService svc) =>
            {
                var body = await new StreamReader(ctx.Request.Body).ReadToEndAsync();
                var sig = ctx.Request.Headers["Documenso-Signature"].ToString();
                await svc.HandleWebhookAsync("Documenso", body, sig);
                return Results.Ok();
            });

        // Webhook: DocuSeal (no auth — HMAC verified in handler)
        app.MapPost("/api/leases/signature-webhook/docuseal",
            async (HttpContext ctx, ISigningProviderService svc) =>
            {
                var body = await new StreamReader(ctx.Request.Body).ReadToEndAsync();
                var sig = ctx.Request.Headers["DocuSeal-Signature"].ToString();
                await svc.HandleWebhookAsync("DocuSeal", body, sig);
                return Results.Ok();
            });
    }

    public record VerifyPinRequest(string Code);

    public record CureBreachResolutionDto(string? Note);

    /// <summary>
    /// Pedido de denúncia pelo senhorio para necessidade de habitação (Art. 1102.º CC).
    /// </summary>
    public record RequestHousingNeedDto(
        string BeneficiaryName,
        string BeneficiaryRelation,
        bool DeclaresOwnershipOverTwoYears,
        bool DeclaresNoOwnHomeOverOneYear,
        string? Reason);

    private sealed class MalformedJsonBodyException(string message) : Exception(message);

    private static async Task<T?> ReadOptionalJsonAsync<T>(HttpContext ctx) where T : class
    {
        if (ctx.Request.ContentLength == 0 || !ctx.Request.HasJsonContentType())
            return null;

        try
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            var raw = await reader.ReadToEndAsync(ctx.RequestAborted);
            if (string.IsNullOrWhiteSpace(raw))
            {
                if (ctx.Request.ContentLength > 0)
                    throw new MalformedJsonBodyException("O corpo JSON do pedido é inválido.");
                return null;
            }

            var jsonOptions = ctx.RequestServices.GetService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()?.Value.SerializerOptions
                ?? new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);

            return System.Text.Json.JsonSerializer.Deserialize<T>(raw, jsonOptions);
        }
        catch (System.Text.Json.JsonException)
        {
            throw new MalformedJsonBodyException("O corpo JSON do pedido é inválido.");
        }
        catch (NotSupportedException)
        {
            throw new MalformedJsonBodyException("O corpo JSON do pedido é inválido.");
        }
    }

    private static bool TryGetUserId(ClaimsPrincipal user, out Guid userId)
    {
        var val = user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(val, out userId);
    }

    private static string? ValidateTaxRegistrationExtraction(TaxRegistrationValidationResponse extraction, string landlordName, string landlordNif)
    {
        if (!extraction.IsAuthentic)
            return "O comprovativo enviado não passou na verificação de autenticidade.";

        var qualityMessage = extraction.ImageQuality switch
        {
            "blurry" => "A imagem está desfocada. Envia um comprovativo mais nítido.",
            "dark" => "A imagem está escura. Envia um comprovativo com melhor iluminação.",
            "cropped" => "O comprovativo está cortado. Envia o documento completo.",
            "unreadable" => "Não foi possível ler o comprovativo. Envia o PDF original ou uma imagem mais nítida.",
            _ => null
        };

        if (qualityMessage != null)
            return qualityMessage;

        if (!extraction.AllFieldsExtracted)
            return "Não foi possível extrair todos os campos obrigatórios do comprovativo da AT.";

        var extractedNif = NormalizeDigits(extraction.LandlordNif);
        var expectedNif = NormalizeDigits(landlordNif);
        if (string.IsNullOrWhiteSpace(extractedNif) || extractedNif != expectedNif)
            return "O NIF extraído do comprovativo não corresponde ao NIF do proprietário.";

        if (!NamesMatch(extraction.LandlordName, landlordName))
            return "O nome no comprovativo não corresponde ao nome do proprietário.";

        return null;
    }

    private static string NormalizeDigits(string? input)
        => new((input ?? string.Empty).Where(char.IsDigit).ToArray());

    private static bool NamesMatch(string? extractedName, string expectedName)
    {
        if (string.IsNullOrWhiteSpace(extractedName) || string.IsNullOrWhiteSpace(expectedName))
            return false;

        var normalizedExtracted = NormalizeName(extractedName);
        var normalizedExpected = NormalizeName(expectedName);

        var expectedParts = normalizedExpected.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (expectedParts.Length == 0)
            return false;

        var firstName = expectedParts.First();
        var lastName = expectedParts.Last();

        var hasFirstName = normalizedExtracted.Contains(firstName, StringComparison.OrdinalIgnoreCase);
        var hasLastName = normalizedExtracted.Contains(lastName, StringComparison.OrdinalIgnoreCase);

        return hasFirstName && hasLastName;
    }

    private static string NormalizeName(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                builder.Append(ch);
        }

        return builder.ToString().Normalize(NormalizationForm.FormC).ToUpperInvariant().Trim();
    }

    private static Task<bool> LandlordOpposedAsync(LeasingDbContext db, Lease lease) =>
        lease.IsOpenEnded ? Task.FromResult(false) : db.LeaseRenewalNotifications.AnyAsync(n =>
            n.LeaseId == lease.Id && n.LandlordResponse == "Cancel" && n.LandlordRespondedAt >= lease.StartDate);

    private static string BuildLeaseNoticeEmail(string title, string intro, string legalNote, params (string Label, string Value)[] details)
    {
        var detailRows = string.Join(string.Empty, details
            .Where(detail => !string.IsNullOrWhiteSpace(detail.Value))
            .Select(detail => $"""
                <tr>
                    <td style="padding:0 14px 10px 0;font-size:12px;line-height:1.5;font-weight:700;letter-spacing:1.2px;text-transform:uppercase;color:#1e6b66;vertical-align:top;white-space:nowrap">{EncodeHtml(detail.Label)}</td>
                    <td style="padding:0 0 10px;font-size:14px;line-height:1.7;color:#334155">{EncodeHtml(detail.Value)}</td>
                </tr>
                """));

        return $"""
               <p style="margin:0 0 16px;font-size:16px;line-height:1.7;color:#334155">{EncodeHtml(intro)}</p>
               <table role="presentation" width="100%" cellspacing="0" cellpadding="0" border="0" style="border-collapse:collapse;margin:0 0 18px;mso-table-lspace:0pt;mso-table-rspace:0pt">
                   <tr>
                       <td style="padding:18px 20px;background-color:#f7f3ee;background-image:linear-gradient(90deg,#fff7ef 0%,#f3fbf9 100%);border:1px solid #e5d6c6;border-radius:20px">
                           <p style="margin:0 0 12px;font-size:12px;line-height:1.4;letter-spacing:1.6px;text-transform:uppercase;font-weight:700;color:#a65710">{EncodeHtml(title)}</p>
                           <table role="presentation" width="100%" cellspacing="0" cellpadding="0" border="0" style="border-collapse:collapse;mso-table-lspace:0pt;mso-table-rspace:0pt">
                               {detailRows}
                           </table>
                       </td>
                   </tr>
               </table>
               <p style="margin:0;font-size:13px;line-height:1.7;color:#64748b">{EncodeHtml(legalNote)}</p>
               """;
    }

    private static string EncodeHtml(string? value)
        => WebUtility.HtmlEncode(value ?? string.Empty).Replace("\r\n", "<br />").Replace("\n", "<br />");

    private static string ComputeSha256(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}