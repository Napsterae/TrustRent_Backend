using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;

namespace TrustRent.Modules.Leasing.Jobs;

public sealed class ManagementEmailJob(LeasingDbContext db, IUserService users, IEmailService email,
    ILogger<ManagementEmailJob> logger)
{
    public async Task RetryAsync()
    {
        var now = DateTime.UtcNow;
        var pending = await db.ManagementDocuments.Where(d => d.SentAt == null && d.RetryAt <= now)
            .OrderBy(d => d.RetryAt).Take(50).ToListAsync();
        foreach (var document in pending)
            await DispatchAsync(db, document, users, email, logger);
    }

    public static async Task<bool> DispatchAsync(LeasingDbContext db, ManagementDocument document,
        IUserService users, IEmailService email, ILogger logger)
    {
        if (document.SentAt.HasValue) return true;
        if (document.RetryAt > DateTime.UtcNow) return false;

        // The attempt counter claims delivery across HTTP requests and Hangfire workers.
        document.Attempts++;
        document.RetryAt = DateTime.UtcNow.AddMinutes(Math.Min(60, 2 * document.Attempts));
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException)
        {
            await db.Entry(document).ReloadAsync();
            return document.SentAt.HasValue;
        }

        try
        {
            var owner = await users.GetProfileAsync(document.LandlordId);
            if (string.IsNullOrWhiteSpace(owner?.Email) || ManagementDocument.Digest(document.Body) != document.Hash)
                throw new InvalidOperationException();
            var subject = document.Kind == ManagementDocument.Acceptance
                ? "WeKaza · Condições de gestão aceites" : "WeKaza · Recebemos a declaração de livre resolução";
            var body = WebUtility.HtmlEncode(document.Body).Replace("\n", "<br>");
            await email.SendEmailAsync(owner.Email, subject, $"<p>{body}</p><p>SHA-256 · {document.Hash}</p>",
                new EmailSendOptions(BypassUserNotificationPreferences: true));
            document.SentAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            document.SentAt = null;
            logger.LogWarning("Management receipt {Kind} for lease {LeaseId} pending delivery ({Failure})",
                document.Kind, document.LeaseId, ex.GetType().Name);
            return false;
        }
    }
}
