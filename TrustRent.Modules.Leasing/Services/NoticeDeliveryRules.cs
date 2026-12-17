using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public record DeliverySubmission(Guid RecipientId, string? Method, DateOnly ServedOn, string? Reference,
    string? DeliveredContent, string? Declaration, int ExpectedRevision, string? CorrectionReason, string? RecipientDeclaration = null);

public static class NoticeDeliveryRules
{
    public const string SingleRecipient = "Confirmo que a comunicação foi assinada e entregue por carta registada com aviso de receção e que não existem outros destinatários necessários, incluindo cônjuge ou outros titulares.";
    public const string Statement = "Declaro que o texto indicado foi entregue ao destinatário identificado, pelo meio e na data indicados, e que conservo o comprovativo.";
    public static readonly IReadOnlyDictionary<string, string> Methods = new Dictionary<string, string>
    {
        ["RegisteredPost"] = "Carta registada com aviso de receção",
        ["PersonalDelivery"] = "Entrega em mão",
        ["RegisteredElectronic"] = "Envio eletrónico registado",
        ["OfficialNotification"] = "Notificação judicial ou por profissional habilitado",
        ["Other"] = "Outro meio documentado"
    };

    private static readonly TimeZoneInfo Lisbon = TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon");
    public static DateOnly LocalDate(DateTime utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, Lisbon));

    public static bool IsEligible(Lease lease, LegalCommunicationLog log)
    {
        if (lease.Id != log.LeaseId || log.SenderId == Guid.Empty || log.RecipientId == Guid.Empty ||
            log.SenderId == log.RecipientId || string.IsNullOrWhiteSpace(log.Content) ||
            !string.Equals(log.ContentHash, Hash(log.Content), StringComparison.OrdinalIgnoreCase)) return false;

        var landlord = log.SenderId == lease.LandlordId && log.RecipientId == lease.TenantId;
        var tenant = log.SenderId == lease.TenantId && log.RecipientId == lease.LandlordId;
        return log.CommunicationType switch
        {
            "NonRenewalResponse" => landlord || tenant,
            "EarlyTerminationNotice" or "RentIncreaseContestation" => tenant,
            "RentIncreaseNotice" or "HousingNeedNotice" => landlord,
            _ => false
        };
    }

    public static string Hash(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    public static string? Validate(DeliverySubmission input, LegalCommunicationLog log, DateTime now)
    {
        if (input.RecipientId != log.RecipientId) return "O destinatário não corresponde à comunicação.";
        if (input.Declaration != Statement) return "Confirma a declaração de entrega atual.";
        if (input.Method is null || !Methods.ContainsKey(input.Method)) return "Seleciona o meio de entrega.";
        if (log.SentAt > now || input.ServedOn < LocalDate(log.SentAt) || input.ServedOn > LocalDate(now))
            return "A data de entrega tem de estar entre a data da comunicação e hoje.";
        if (string.IsNullOrWhiteSpace(input.Reference) || input.Reference.Length > 160 ||
            input.Reference.Any(char.IsControl) || !input.Reference.Any(char.IsLetterOrDigit))
            return "Indica uma referência válida do comprovativo (até 160 caracteres).";
        if (string.IsNullOrWhiteSpace(input.DeliveredContent) || input.DeliveredContent.Length > 20000 ||
            input.DeliveredContent.Contains('\0')) return "Indica o texto entregue (até 20 000 caracteres).";
        if (input.ExpectedRevision < 0 ||
            (input.ExpectedRevision == 0 && !string.IsNullOrWhiteSpace(input.CorrectionReason)) ||
            (input.ExpectedRevision > 0 && (string.IsNullOrWhiteSpace(input.CorrectionReason) ||
                input.CorrectionReason.Length > 500 || input.CorrectionReason.Any(char.IsControl))))
            return "Indica o motivo da correção (até 500 caracteres).";
        return null;
    }
}
