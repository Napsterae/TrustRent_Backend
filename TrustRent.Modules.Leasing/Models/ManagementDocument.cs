using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrustRent.Modules.Leasing.Contracts.DTOs;

namespace TrustRent.Modules.Leasing.Models;

public sealed class ManagementDocument
{
    public const string Acceptance = "Acceptance";
    public const string Withdrawal = "Withdrawal";
    public required Guid LeaseId { get; init; }
    public required Guid LandlordId { get; init; }
    public required string Kind { get; init; }
    public required DateTime RecordedAt { get; init; }
    public required string Body { get; init; }
    public required string Hash { get; init; }
    public string? QuoteJson { get; init; }

    public DateTime? SentAt { get; set; }
    public DateTime RetryAt { get; set; }
    public int Attempts { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public Guid? ReviewedBy { get; set; }
    public string? ReviewReference { get; set; }

    public static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static ManagementDocument Record(Lease lease, DateTime now, ServicePricingDto? quote = null)
    {
        var kind = quote == null ? Withdrawal : Acceptance;
        var title = quote == null ? "Receção da declaração de livre resolução" : "Aceitação das condições de gestão";
        var content = quote == null
            ? "Declaro que exerço o direito de livre resolução do serviço de gestão da WeKaza.\n" +
              "A declaração foi recebida. A WeKaza analisará os valores a regularizar. A resolução do serviço não termina o arrendamento nem autoriza a devolução da caução."
            : quote.OfferText +
              (lease.GuaranteeLimit.HasValue ? FormattableString.Invariant(
                  $"\n\nProposta de fiança sujeita a assinatura · Rendas em dívida até {lease.GuaranteeThrough:dd/MM/yyyy} · Limite total de {lease.GuaranteeLimit:F2} EUR.") : "") + "\n\nEsta confirmação não é uma fatura nem comprova o pagamento.";
        var body = $"WeKaza · {title}\nGestão {lease.Id}\nConta do senhorio {lease.LandlordId}\n{now:O}\n\n{content}";
        return new()
        {
            LeaseId = lease.Id, LandlordId = lease.LandlordId, Kind = kind, RecordedAt = now,
            Body = body, Hash = Digest(body), QuoteJson = quote == null ? null : JsonSerializer.Serialize(quote),
            RetryAt = now
        };
    }

    public ManagementReceiptDto Receipt() => new(Body, Hash, RecordedAt, SentAt, ReviewedAt);
}
