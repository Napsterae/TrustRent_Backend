using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;
using TrustRent.Shared.Security;

namespace TrustRent.Modules.Leasing.Jobs;

public sealed class SigningDeliveryJob(LeasingDbContext db, IEmailService mail, IConfiguration configuration,
    ILogger<SigningDeliveryJob> logger)
{
    public async Task RetryAsync()
    {
        var now = DateTime.UtcNow;
        var pending = await db.SigningDeliveries.Where(d => d.SentAt == null && d.RetryAt <= now)
            .OrderBy(d => d.RetryAt).Take(50).ToListAsync();
        foreach (var delivery in pending)
        {
            // Optimistic claim. A crashed worker leaves a scheduled retry.
            delivery.Attempts++;
            delivery.RetryAt = now.AddMinutes(Math.Min(60, 5 * delivery.Attempts));
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException)
            {
                db.Entry(delivery).State = EntityState.Detached;
                continue;
            }

            try
            {
                var lease = await db.Leases.AsNoTracking().Include(l => l.Signatures)
                    .SingleAsync(l => l.Id == delivery.LeaseId);
                var signer = lease.Signatures.Single(s => s.UserId == delivery.SignerId && s.Signed);
                var address = EncryptionHelperV2.Decrypt(delivery.EncryptedEmail);
                if (string.IsNullOrWhiteSpace(address) || (delivery.Final &&
                    (signer.SignedFileHash == null || !SigningReceipt.IsCompleted(lease, signer.SignedFileHash))))
                    throw new InvalidOperationException();
                var verify = new Uri(SigningReceipt.VerificationUrl(configuration));
                var guest = signer.Role == LeaseSignatoryRole.Guarantor && lease.GuarantorUserId == null;
                var route = signer.Role is LeaseSignatoryRole.Landlord or LeaseSignatoryRole.Tenant
                    ? $"/applications/{lease.ApplicationId}" : "/contracts";
                var link = WebUtility.HtmlEncode(new Uri(verify, route).AbsoluteUri);
                var access = guest
                    ? "Use o convite pessoal que recebeu como fiador. Se o acesso tiver expirado, contacte o apoio."
                    : $"<a href=\"{link}\">Consulte o contrato na sua conta WeKaza</a>.";
                var title = delivery.Final ? "Contrato assinado por todos os intervenientes" : "Assinatura registada";
                var detail = delivery.Final
                    ? $"Guarde o contrato final e o comprovativo de assinatura. <a href=\"{WebUtility.HtmlEncode(verify.AbsoluteUri)}\">Verifique o PDF original</a> na WeKaza."
                    : "A sua assinatura foi registada. Enviaremos uma confirmação quando todos tiverem assinado.";
                var body = $"<p>{title}</p><p>Contrato WK-{lease.Id.ToString("N")[..10].ToUpperInvariant()} · {delivery.RecordedAt:dd/MM/yyyy HH:mm:ss} UTC</p>" +
                    $"<p>{detail}</p><p>{access}</p><p>Se não reconhecer a assinatura, guarde esta mensagem e contacte de imediato o apoio através da opção «Abrir report» no rodapé da WeKaza. Nunca partilhe códigos ou ligações pessoais.</p>";
                await mail.SendEmailAsync(address, "WeKaza · " + title, body,
                    new EmailSendOptions(BypassUserNotificationPreferences: true));
                delivery.SentAt = DateTime.UtcNow;
                delivery.EncryptedEmail = "";
                await db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                db.Entry(delivery).State = EntityState.Detached;
                logger.LogWarning("Signing delivery {Id} pending retry ({Failure})", delivery.Id, ex.GetType().Name);
            }
        }
    }
}
