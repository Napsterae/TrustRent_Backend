using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using TrustRent.Modules.Leasing.Services;

namespace TrustRent.Modules.Leasing.Models;

public class MutualExit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LeaseId { get; set; }
    public Guid ProposedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateOnly Through { get; set; }
    public bool Official { get; set; }
    [ConcurrencyCheck] public Guid Version { get; set; } = Guid.NewGuid();
    public string State { get; set; } = "Pending";
    public string QuoteJson { get; set; } = "";
    public string FactsHash { get; set; } = "";
    public string Terms { get; set; } = "";
    public string TermsHash { get; set; } = "";
    public string PartiesJson { get; set; } = "[]";
    public string ReturnsJson { get; set; } = "[]";
    public string? EnvelopeId { get; set; }
    public string? OriginalLocator { get; set; }
    public string? SignedLocator { get; set; }
    public string? SignedHash { get; set; }
    public string? AuditHash { get; set; }
    public DateTime? AgreedAt { get; set; }
    public DateTime? ClosedAt { get; set; }

    [NotMapped] public ExitRentQuote Quote => JsonSerializer.Deserialize<ExitRentQuote>(QuoteJson)!;
    [NotMapped] public ExitParty[] Parties => JsonSerializer.Deserialize<ExitParty[]>(PartiesJson)!;
    [NotMapped] public ExitReturn[] Returns => JsonSerializer.Deserialize<ExitReturn[]>(ReturnsJson)!;
}

public record ExitParty(Guid UserId, string Role, DateTime? AcceptedAt = null, string? Recipient = null,
    string? IdentityHash = null, DateTime? OpenedAt = null, DateTime? ExpiresAt = null, DateTime? SignedAt = null);

public record ExitReturn(Guid PaymentId, Guid PayerId, decimal Amount, bool Initial);
