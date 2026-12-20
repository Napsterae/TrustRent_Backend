namespace TrustRent.Modules.Admin.Models;

public class ListingReportChallenge
{
    public string MailboxIndex { get; set; } = null!;
    public Guid Id { get; set; }
    public Guid PropertyId { get; set; }
    public string CodeIndex { get; set; } = null!;
    public int Attempts { get; set; }
    public DateTime IssuedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}
