# WeKaza signing on Railway

Use this checklist on the **existing** Documenso service. Complete staging with synthetic data before production. Record the version and team in each environment. The local reference is Documenso 2.23.1 in [Docker](../../local-documenso/compose.yaml). Railway settings have not been verified.

Review the [Portuguese legal sign-off record](RevisaoJuridica.md) before customer use.

## 1. Inventory and backups

- [ ] In Railway, select the environment and identify the Documenso service, its database and document storage, the WeKaza API and its contract storage. Record the current image digest, deployment revisions and public HTTPS origins. Avoid changing the Documenso version during setup.
- [ ] Back up both databases, original and final PDFs, any object storage, and the encryption and signing keys in protected storage. Test restoration in isolation. Keep existing keys paired with their data. Review outstanding envelopes before changing team, certificate or application versions.
- [ ] Follow the [private archive deployment report](../Storage/Railway.md). Back up the existing API filesystem before changing Railway variables. Configure S3 or an absolute path within a mounted Railway volume. Test the final PDF and signing receipt after redeploy.
- [ ] Keep staging and production data, API keys, webhook secrets and certificates separate. Never paste passwords, private keys, signed URLs or PDFs into release notes. Restrict access to Railway variables and seal sensitive values after secure backup.

See [Railway variables](https://docs.railway.com/variables) and [volume backups](https://docs.railway.com/volumes/backups).

## 2. Documenso service

Under **Settings → Networking**, check that the public domain serves the signing app over HTTPS at its root. Route to the actual listening port, normally 3000. Use the same public origin for the API client and browsers. A Railway private hostname cannot serve external recipients.

Under **Variables**, check existing values first. Replace example domains with the actual hosts. See [Documenso on Railway](https://docs.documenso.com/docs/self-hosting/deployment/railway) and the [environment reference](https://docs.documenso.com/docs/self-hosting/configuration/environment).

| Variable | Required configuration or check |
|---|---|
| `NEXT_PUBLIC_WEBAPP_URL`, `NEXTAUTH_URL` | Public signing origin, e.g. `https://sign.example.com`. Test sign-in and links after a domain change. |
| `NEXT_PRIVATE_INTERNAL_WEBAPP_URL` | If set, confirm background jobs can reach the app at this URL and port. |
| `NEXT_PRIVATE_DATABASE_URL`, `NEXT_PRIVATE_DIRECT_DATABASE_URL` | Documenso PostgreSQL connection and direct migration connection. Use the actual database service reference. |
| `NEXTAUTH_SECRET`, `NEXT_PRIVATE_ENCRYPTION_KEY`, `NEXT_PRIVATE_ENCRYPTION_SECONDARY_KEY` | Preserve existing secrets. For new environments generate independent random values, with at least 32 characters per encryption key. |
| `NEXT_PRIVATE_SIGNING_TRANSPORT` | `local` for the tested PKCS#12 configuration. This means the Documenso process uses the signing key. |
| `NEXT_PRIVATE_SIGNING_LOCAL_FILE_CONTENTS` | Single-line Base64 of the password-protected signing P12, including the private key and required intermediates. Treat as a secret. |
| `NEXT_PRIVATE_SIGNING_PASSPHRASE` | Password for that P12. Store separately from the certificate file. |
| `NEXT_PUBLIC_DISABLE_SIGNUP` | Set to `true` after provisioning administrator access. Confirm invited recipients can still sign. |
| `NEXT_PRIVATE_SMTP_FROM_ADDRESS`, `NEXT_PRIVATE_SMTP_FROM_NAME` | Verified sender and WeKaza display name. Test delivery and account recovery with a controlled inbox. |

If using SMTP, configure `NEXT_PRIVATE_SMTP_TRANSPORT=smtp-auth`, plus `NEXT_PRIVATE_SMTP_HOST`, `NEXT_PRIVATE_SMTP_PORT`, `NEXT_PRIVATE_SMTP_USERNAME`, `NEXT_PRIVATE_SMTP_PASSWORD` and `NEXT_PRIVATE_SMTP_SECURE` according to the provider. [Railway restricts outbound SMTP](https://docs.railway.com/networking/outbound-networking) to Pro and higher plans. Otherwise choose a supported [HTTPS mail transport](https://docs.documenso.com/docs/self-hosting/configuration/email). WeKaza sends its own PINs and requests sequential signing with provider distribution set to `NONE`.

Do not copy the Docker test certificate, Mailpit settings or `NEXT_PRIVATE_WEBHOOK_SSRF_BYPASS_HOSTS` into Railway.

## 3. Choose and verify the signing certificate

For a public trust indicator, obtain a document-signing certificate whose chain the target readers trust, and confirm the issuer permits automated server signing. Verify compatibility before purchase. A hardware-bound or remote signing key may require a different integration. The HTTPS certificate for the Railway domain serves a separate purpose.

For the tested configuration, get the public **leaf certificate** from the approved issuer or key custodian. Check the subject, issuer, validity, signing usage and chain. For a DER-encoded public certificate, calculate the pin in PowerShell.

```powershell
$leaf = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new(
    (Resolve-Path -LiteralPath '.\signing-leaf.cer').Path
)
try {
    $leaf | Select-Object Subject, Issuer, NotBefore, NotAfter
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($leaf.RawData)).Replace('-', '') }
    finally { $sha.Dispose() }
} finally { $leaf.Dispose() }
```

Compare the resulting 64 hexadecimal digits with an independently verified record and then with a staged PDF. Never derive the approved value solely from an incoming PDF. The P12 file hash, PDF hash, HTTPS fingerprint and default SHA-1 thumbprint are all unsuitable here. Only Documenso needs the signing private key.

## 4. Configure the Documenso team

- [ ] In the team that owns the API key, create an environment-specific token. Configure one appended signing certificate page and turn off extra audit pages in the export. The hosted verifier requires exactly one additional page containing the envelope ID and all signatory email addresses. Preserve the audit evidence separately.
- [ ] Under **Settings → Branding**, enable branding and upload the [WeKaza logo](../../TrustRent.Modules.Leasing/Contracts/Assets/WeKazaLogo.png). Set Primary to `#12625c`, Primary Foreground to `#ffffff`, Ring to `#19766d`. Leave each colour field before closing its picker. Save and reload, then check a signing page.
- [ ] Add a **v1** webhook to `https://<public-api-host>/api/leases/signature-webhook/documenso`. Use a new random secret. Select `document.signed`, `document.completed`, `document.rejected`, `document.cancelled` and `recipient.expired`. Confirm the delivered payload has `payload.envelopeId` and exactly one [X-Documenso-Secret header](https://docs.documenso.com/docs/developers/webhooks/verification). The integration uses API v2 for envelopes and v1 for events.
- [ ] Test callback delivery without browser credentials. With the staging login enabled, [the request guard](../../TrustRent.Api/Services/StagingAccessRequestGuardMiddleware.cs) can return `401 staging_access_required` on a direct API callback. Only the exact webhook POST is exempt in the updated API. Verify the deployed ingress path. If blocked, resolve routing or review a narrowly scoped POST exception that retains webhook authentication. Do not send browser cookies or disable access controls to pass the test.

## 5. WeKaza API service

Set these under **Variables** on the API. Use the Documenso team and environment from step 4. Keep secrets server-side.

| Variable | Value |
|---|---|
| `ElectronicSignature__Provider` | `Documenso` |
| `ElectronicSignature__Documenso__BaseUrl` | Public signing origin from step 2, without an API suffix |
| `ElectronicSignature__Documenso__ApiKey` | Team token |
| `ElectronicSignature__Documenso__WebhookSecret` | Exact webhook secret |
| `ElectronicSignature__Documenso__SealSha256` | Verified leaf fingerprint from step 3 |
| `ElectronicSignature__Documenso__ReturnOrigin` | WeKaza web origin only. Staging uses `https://staging.wekaza.pt`. Confirm the production origin separately. |

Apply leasing migration `20261216211639_SigningEvidence` after backup and duplicate checks. Coordinate API, web and mobile releases. The PIN response uses `signingUrl` and optional `returnUrl`. Older sessions may require manual review because new sessions bind the recipient name. Keep the existing environment mode appropriate to each service. Never deploy with Development settings.

## 6. Verify before enabling customer contracts

- [ ] Generate a new test lease. Sign in order, first with two people and then with a co-tenant and guarantor. Verify correct PIN delivery, consent, names, branding, language and signing disclosure. Use the standard signing link.
- [ ] Check direct navigation to `/assinatura/regresso` on the web origin. New envelopes return to this shared address. Check same-tab return for authenticated users, a separate tab for guests, and mobile browser dismissal. A browser redirect cannot prove completion.
- [ ] Confirm successful event deliveries **and** matching recipient state in WeKaza. A wrong secret must be rejected. Check an interrupted callback, manual status refresh, repeat delivery and a rejected envelope. No duplicate charges or signatures should follow.
- [ ] Confirm the final lease and application reach `AwaitingPayment` only after successful verification. Compare the downloaded files from all authorized accounts by SHA-256. Open one in Acrobat Reader and inspect the signature, chain and modification status. Check that management without a generated contract remains separate.
- [ ] Check the same PDF again after redeploy. Record the image digest, app revisions, test results, certificate issuer and expiry, reader/version and any warnings. Resolve unexpected warnings and disclosure questions before release.

## 7. Failures and renewal

| Symptom | Action |
|---|---|
| 401 on callbacks | Distinguish the staging gate from a missing or incorrect webhook secret. Check team, endpoint and proxy header forwarding. |
| Successful HTTP response with no progress | Confirm v1 event and envelope ID, recipient order and the matching environment. Reconcile from provider status. |
| 503, review flag or absent final file | Check provider connectivity, identity match, seal, export format and durable storage. Preserve both files. Avoid resubmission until the existing envelope is accounted for. |
| Browser stays on the signing site | Verify web origin and direct return route on a newly created envelope. Existing envelopes retain their original return metadata. |
| Reader reports unknown issuer | Check the actual certificate chain and trust list on a clean device. A matching API pin alone cannot confer public trust. |

Track expiry in advance. The API accepts one final certificate pin and checks current validity. Pause new signing sessions, reconcile outstanding envelopes, back up evidence and coordinate the new signing key and API pin in a maintenance window. Rehearse on staging. Validate a fresh contract and a historical download before resuming. If the check fails, pause signing and preserve evidence. Restore the last compatible configuration only if its key remains secure and valid. Investigate requests made during the switch separately. Never re-sign customer contracts automatically or relax verification.

## Independent timestamp pilot

On 17 December 2026 the local Docker test completed with four synthetic signers and two timestamps from an isolated test authority. All five integration tests passed. No public trust or commercial licensing was tested. The test service was removed from the local configuration afterward.

Use one approved RFC 3161 service in Documenso's `NEXT_PRIVATE_SIGNING_TIMESTAMP_AUTHORITY`. Version 2.23.1 selects randomly between multiple entries. Confirm commercial terms, service continuity, network access and token size on a test environment first. Get the TSA **signing leaf** SHA-256 from an authenticated source, separately from the PDF seal. Configure the API's `ElectronicSignature__Documenso__TimestampSignerSha256` to require it. For local Docker use `WK_TSA_URL` and `WK_TSA_PIN` in the ignored settings file. Both are off by default.

When a pin is set, a missing token, wrong issuer pin, bad signature, mismatched imprint or time more than five minutes ahead blocks completion. Test those failures, a provider outage and renewal on staging. Allow for coordination when the TSA rotates keys. When unset, no independent time is asserted. Documenso 2.23.1 requested two tokens in the local trial. WeKaza checks the CMS signature value and, when present, the archive timestamp over its PDF revision, each against the same pinned certificate. Only a narrowly checked update to the PDF validation store (DSS) may follow the archive timestamp. The DSS is never a trust anchor. Separate participant times come from provider records. Alert before certificate renewal and monitor pending envelopes when the service is unreachable. A pinned TSA alone does not establish qualified status, revocation status or long-term validation. See [timestamp settings](https://docs.documenso.com/docs/self-hosting/configuration/signing-certificate/timestamp-server).

## WeKaza metadata and key generation

Set `NEXT_PRIVATE_SIGNING_REASON` to `Documento assinado eletronicamente através da WeKaza` and `NEXT_PUBLIC_SIGNING_CONTACT_INFO` to an approved public support address on Documenso. Check the exported signature properties. Keep the public web address accurate.

For a self-issued organisation certificate run [New-WeKazaSeal.ps1](New-WeKazaSeal.ps1) using PowerShell 7 on a private workstation. Supply the verified legal name, controlled domain, public contact, environment, an existing owner-only directory outside source control and a strong unique password via `-Password (Read-Host -AsSecureString)`. Restrict access before generation. The script creates an encrypted P12 and a public CER with a one-year lifetime. Back up the key and password separately. Follow the pin and rotation procedures above. Self-asserted organisation details confer no external trust.

## Audit storage

In S3 mode, back up the signed PDF, linked SigningAudit object, PostgreSQL metadata and matching document key ring. In legacy filesystem mode back up the encrypted `.pdf.audit.enc` file beside the final PDF and preserve the matching WeKaza encryption keys. It contains sensitive provider events for restricted investigations only. Hash the decrypted UTF-8 JSON bytes and compare to AuditSha256 in the final ProviderSignatureRecorded event. Keep contract storage private and outside any static file root.

The local direct connection produced unknown IPs. Documenso reads proxy headers, starting with X-Forwarded-For. Verify the trusted ingress strips untrusted input and supplies accurate values on Railway. Leave missing IPs unknown. Never infer identity from these headers. Confirm retention and lawful disclosure before customer use.

## Recipient access

Configure working Documenso mail delivery for all signers, including guests. New envelopes require Documenso email verification via TWO_FACTOR_AUTH. When both codes use one mailbox, they establish repeated access to that mailbox. They are not independent identity factors. A second check limits the value of forwarding a link. Set `ElectronicSignature__Documenso__ExpiryDays` on the API (default 7, allowed 1–30). Confirm provider expiry for each sequential recipient. WeKaza accepts signatures only inside the latest PIN session, at most 30 minutes. Provider page access may last longer. Late or previously issued unprotected sessions need review. A missed callback may arrive later if the provider recorded the signature on time.

## Signing convention rollout

Release the API, web and mobile changes together. The request for a PIN returns the server's convention, both labels, version and original PDF hash. Both signed-in and guest verification require the two independent decisions and a matching version and hash. Older clients must update. The session history carries the exact wording and time without a schema change. The signing receipt distinguishes acceptance from signing.

Check [the Portuguese review record](RevisaoJuridica.md) before launch. New PDFs include the convention. Existing files are never rewritten. Inventory older pending envelopes and resolve them before cutover, especially partially signed leases. A signature arriving under an earlier session without the new agreement requires review. Never copy a decision to a different draft or mark past participants as having accepted a later version.

## Browser acceptance

The standard page in 2.23.1 allows preview by link holders and requests the six-digit email code at completion. Treat URLs as sensitive even after the API window closes. This configuration does not impose account sign-in for guests. Test mail delivery and the provider verification screen. Do not equate email access with proof of natural-person identity.

Set the public web origin before generating a document. The QR code encodes only the generic /verificar page on that origin. The default without an origin is https://wekaza.pt/verificar. The page hashes PDFs up to 25 MB locally, then POSTs only the hex digest to /api/leases/verify-document. Keep request bodies out of logs. Test the public route directly and verify new and modified files. No personal details are returned. The result indicates a match to a stored final digest, independent of whether the lease remains active.

## Automatic delivery

Apply migration `20261217001634_SigningDelivery` before exposing new signing requests. It adds the delivery outbox and the final digest lookup index. Verify Hangfire job `signing-deliveries` runs each minute and outbound transactional email works. Confirm a registered signer can access the application or contracts page. The invited guarantor uses their original invitation. No signed document, invitation secret or provider token travels in the notification.

Each non-final signature queues an alert for its signer. Completion queues one final message for each participant, including the last signer. For four parties expect three alerts and four final messages. Queued addresses are encrypted and cleared after the mail transport accepts each message. Monitor unsent rows, retry times and repeated failures. Investigate stale invitations through support. Retries are at least once. A crash between mail acceptance and the database update can duplicate a message. Provider acceptance alone does not confirm delivery to the inbox.
