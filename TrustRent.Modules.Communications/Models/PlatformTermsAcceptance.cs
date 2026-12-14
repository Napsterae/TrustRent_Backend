namespace TrustRent.Modules.Communications.Models;

public sealed class PlatformTermsAcceptance
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public Guid AcceptanceCycle { get; set; }
    public required string Version { get; set; }
    public required string BodyHtml { get; set; }
    public required string ContentHash { get; set; }
    public DateTime AcceptedAt { get; set; }
}
