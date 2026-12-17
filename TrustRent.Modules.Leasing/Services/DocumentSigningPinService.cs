using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Identity.Models;
using TrustRent.Shared.Communications;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Modules.Leasing.Services;

public class DocumentSigningPinService
{
    private const int CodeDigits = 6;
    private const int CodeTtlMinutes = 10;
    private const int MaxAttempts = 5;
    private const int ResendCooldownSeconds = 60;
    private static string SigningPurpose(Guid leaseId) => $"document_signing:{leaseId:N}";

    private readonly IdentityDbContext _identityDb;
    private readonly IUserRepository _userRepository;
    private readonly ITelegramMessagingPlatformService? _telegramMessagingPlatformService;
    private readonly IWhatsAppService? _whatsAppService;
    private readonly ICommunicationContentService _communicationContentService;
    private readonly IEmailService _emailService;
    private readonly IConfiguration _config;
    private readonly ILogger<DocumentSigningPinService> _logger;

    public DocumentSigningPinService(
        IdentityDbContext identityDb,
        IUserRepository userRepository,
        ICommunicationContentService communicationContentService,
        IEmailService emailService,
        IConfiguration config,
        ILogger<DocumentSigningPinService> logger,
        ITelegramMessagingPlatformService? telegramMessagingPlatformService = null,
        IWhatsAppService? whatsAppService = null)
    {
        _identityDb = identityDb;
        _userRepository = userRepository;
        _communicationContentService = communicationContentService;
        _emailService = emailService;
        _config = config;
        _logger = logger;
        _telegramMessagingPlatformService = telegramMessagingPlatformService;
        _whatsAppService = whatsAppService;
    }

    /// <summary>
    /// Generate a 6-digit PIN, store in WhatsAppOneTimeCodes with Purpose="document_signing",
    /// and send via the user's preferred channel (Telegram, WhatsApp, or email fallback).
    /// </summary>
    public async Task<PinSentResult> RequestPinAsync(Guid userId, Guid leaseId)
    {
        var user = await _userRepository.GetByIdAsync(userId)
            ?? throw new KeyNotFoundException("Utilizador não encontrado.");

        return await SendAsync(user, leaseId);
    }

    public Task<PinSentResult> RequestGuestPinAsync(Guid recordId, string email, Guid leaseId)
        => SendAsync(new User { Id = recordId, Email = email }, leaseId);

    private async Task<PinSentResult> SendAsync(User user, Guid leaseId)
    {
        var userId = user.Id;
        var now = DateTime.UtcNow;

        // Check cooldown: any active code for this user + purpose
        var latestActiveCode = await _identityDb.WhatsAppOneTimeCodes
            .Where(x => x.UserId == userId
                        && x.Purpose == SigningPurpose(leaseId)
                        && x.VerifiedAt == null
                        && x.InvalidatedAt == null
                        && x.ExpiresAt > now)
            .OrderByDescending(x => x.RequestedAt)
            .FirstOrDefaultAsync();

        if (latestActiveCode != null && latestActiveCode.RequestedAt > now.AddSeconds(-ResendCooldownSeconds))
            throw new InvalidOperationException("Ainda enviámos um código recentemente. Aguarda um minuto e tenta novamente.");

        // Invalidate any existing pending codes
        var pendingCodes = await _identityDb.WhatsAppOneTimeCodes
            .Where(x => x.UserId == userId
                        && x.Purpose == SigningPurpose(leaseId)
                        && x.VerifiedAt == null
                        && x.InvalidatedAt == null
                        && x.ExpiresAt > now)
            .ToListAsync();

        foreach (var pending in pendingCodes)
        {
            pending.InvalidatedAt = now;
        }

        // Generate 6-digit code
        var code = RandomNumberGenerator.GetInt32(0, (int)Math.Pow(10, CodeDigits)).ToString($"D{CodeDigits}");
        var phoneNumber = user.PhoneNumber ?? string.Empty;

        var oneTimeCode = new WhatsAppOneTimeCode
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            PhoneNumber = phoneNumber,
            Purpose = SigningPurpose(leaseId),
            CodeHash = HashCode(userId.ToString(), SigningPurpose(leaseId), code),
            RequestedAt = now,
            ExpiresAt = now.AddMinutes(CodeTtlMinutes)
        };

        _identityDb.WhatsAppOneTimeCodes.Add(oneTimeCode);
        await _identityDb.SaveChangesAsync();

        // Determine channel and send
        try
        {
            if (user.WhatsAppNotificationsEnabled && user.IsPhoneNumberVerified)
            {
                var platform = PhoneContactPlatforms.Normalize(user.PhoneContactPlatform, PhoneContactPlatforms.Telegram);

                if (platform == PhoneContactPlatforms.Telegram && !string.IsNullOrWhiteSpace(user.TelegramChatId))
                {
                    if (_telegramMessagingPlatformService == null)
                        throw new InvalidOperationException("O serviço de envio por Telegram não está disponível.");

                    await _telegramMessagingPlatformService.SendLoginCodeAsync(user, code);
                    return new PinSentResult("telegram");
                }

                if (platform == PhoneContactPlatforms.WhatsApp)
                {
                    if (_whatsAppService == null)
                        throw new InvalidOperationException("O serviço de envio por WhatsApp não está disponível.");

                    await _whatsAppService.SendLoginCodeAsync(phoneNumber, code);
                    return new PinSentResult("whatsapp");
                }
            }

            // Fallback: send via email
            var renderedTemplate = await _communicationContentService.RenderEmailTemplateAsync(
                CommunicationEmailTemplateKeys.DocumentSigningCode,
                new Dictionary<string, string?>
                {
                    ["SigningCode"] = code,
                    ["SigningCodeExpiresMinutes"] = CodeTtlMinutes.ToString()
                });

            await _emailService.SendEmailAsync(
                user.Email,
                renderedTemplate.Subject,
                renderedTemplate.BodyHtml, new EmailSendOptions(BypassUserNotificationPreferences: true));

            return new PinSentResult("email");
        }
        catch (Exception ex)
        {
            oneTimeCode.InvalidatedAt = DateTime.UtcNow;
            await _identityDb.SaveChangesAsync();
            _logger.LogError(ex, "Falha ao enviar código de assinatura para o utilizador {UserId}", userId);
            throw;
        }
    }

    /// <summary>
    /// Verify a PIN code for document signing. Constant-time comparison, max 5 attempts, 10-min TTL.
    /// </summary>
    public async Task<bool> VerifyPinAsync(Guid userId, Guid leaseId, string code)
    {
        var sanitizedCode = new string((code ?? string.Empty).Where(ch => !char.IsWhiteSpace(ch)).ToArray());
        var now = DateTime.UtcNow;

        if (sanitizedCode.Length != CodeDigits || sanitizedCode.Any(ch => !char.IsDigit(ch)))
            return false;

        var storedCode = await _identityDb.WhatsAppOneTimeCodes
            .Where(x => x.UserId == userId
                        && x.Purpose == SigningPurpose(leaseId)
                        && x.VerifiedAt == null
                        && x.InvalidatedAt == null)
            .OrderByDescending(x => x.RequestedAt)
            .FirstOrDefaultAsync();

        if (storedCode == null || storedCode.ExpiresAt <= now)
            return false;

        // Consume once even when two API instances receive a verification concurrently.
        if (_identityDb.Database.IsRelational())
        {
            var pending = _identityDb.WhatsAppOneTimeCodes.Where(c => c.Id == storedCode.Id &&
                c.VerifiedAt == null && c.InvalidatedAt == null && c.ExpiresAt > now && c.AttemptCount < MaxAttempts);
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(storedCode.CodeHash),
                Convert.FromHexString(HashCode(userId.ToString(), SigningPurpose(leaseId), sanitizedCode))))
            {
                await pending.ExecuteUpdateAsync(update => update
                    .SetProperty(c => c.AttemptCount, c => c.AttemptCount + 1)
                    .SetProperty(c => c.InvalidatedAt, c => c.AttemptCount >= MaxAttempts - 1 ? now : (DateTime?)null));
                return false;
            }
            return await pending.ExecuteUpdateAsync(update => update
                .SetProperty(c => c.AttemptCount, c => c.AttemptCount + 1)
                .SetProperty(c => c.VerifiedAt, now)) == 1;
        }

        storedCode.AttemptCount++;

        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(storedCode.CodeHash),
                Convert.FromHexString(HashCode(userId.ToString(), SigningPurpose(leaseId), sanitizedCode))))
        {
            if (storedCode.AttemptCount >= MaxAttempts)
                storedCode.InvalidatedAt = now;

            await _identityDb.SaveChangesAsync();
            return false;
        }

        storedCode.VerifiedAt = now;
        await _identityDb.SaveChangesAsync();
        return true;
    }

    private string HashCode(string identifier, string purpose, string code)
    {
        var pepper = _config["AuthCodeSettings:HashPepper"]
                     ?? _config["JwtSettings:SecretKey"]
                     ?? throw new InvalidOperationException("Falta AuthCodeSettings:HashPepper ou JwtSettings:SecretKey para calcular o hash do código.");

        var payload = Encoding.UTF8.GetBytes($"{identifier}:{purpose}:{code}:{pepper}");
        return Convert.ToHexString(SHA256.HashData(payload));
    }
}

public record PinSentResult(string SentVia); // "telegram" | "whatsapp" | "email"
