using System.Net;
using TrustRent.Shared.Communications;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Api.Services;

public sealed class RepairMail(IdentityDbContext identity, IEmailService sender, IConfiguration config, ILogger<RepairMail> logger,
    ICommunicationContentService? templates = null, INotificationService? notifications = null)
{
    public static string? WebLink(IConfiguration config, string path)
    {
        var origin = config["Frontend:BaseUrl"] ?? config["App:FrontendBaseUrl"];
        return Uri.TryCreate(origin, UriKind.Absolute, out var web) && web.Scheme == "https" && web.UserInfo == ""
            ? web.GetLeftPart(UriPartial.Authority) + path : null;
    }

    // Save the ticket first. Delivery failures must not replay a landlord's decision.
    public async Task NotifyAsync(Guid[] users, string message, string path,
        string template = CommunicationEmailTemplateKeys.PartnerUpdate, string? type = null, Guid? reference = null)
    {
        if (users.Length == 0) return;
        if (type == null && Guid.TryParse(path.Split('/', '=').Last(), out var id))
        {
            type = path.StartsWith("/reparacoes/") ? "ticket" : "partnerJob";
            reference = id;
        }
        try
        {
            var link = WebLink(config, path);
            var body = $"<p>{WebUtility.HtmlEncode(message)}</p>";
            if (link != null)
                body += $"<a href=\"{link}\">Abrir na WeKaza</a>";
            var subject = "WeKaza · Parceiros";
            if (templates != null && link != null)
            {
                try
                {
                    var email = await templates.RenderEmailTemplateAsync(template,
                        new Dictionary<string, string?> { ["PartnerMessage"] = message, ["PartnerUrl"] = link });
                    subject = email.Subject;
                    body = email.BodyHtml;
                }
                catch (Exception ex) { logger.LogWarning("Template unavailable ({Reason})", ex.GetType().Name); }
            }
            var addresses = await identity.Users.Where(u => users.Contains(u.Id) && !u.IsSuspended && u.AnonymizedAt == null)
                .Select(u => new { u.Id, u.Email }).ToArrayAsync();
            foreach (var address in addresses)
            {
                if (notifications != null && type != null)
                {
                    try { await notifications.SendNotificationAsync(address.Id, type, message, reference); }
                    catch (Exception ex) { logger.LogWarning("In-app notification failed ({Reason})", ex.GetType().Name); }
                }
                try { await sender.SendEmailAsync(address.Email, subject, body); }
                catch (Exception ex) { logger.LogWarning("Repair notification failed ({Reason})", ex.GetType().Name); }
            }
        }
        catch (Exception ex) { logger.LogWarning("Repair recipients unavailable ({Reason})", ex.GetType().Name); }
    }
}
