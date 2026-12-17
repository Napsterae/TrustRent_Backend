# Local Documenso signing

This is a dedicated Documenso 2.23.1 stack for synthetic data. Docker binds the web app and Mailpit inbox to loopback. Documenso has a separate PostgreSQL database and signing certificate. No Railway credentials are required.

## Start

From this directory on Windows with Docker Desktop, PowerShell and Git for Windows or OpenSSL installed, run the following.

```powershell
.\Start-LocalSigning.ps1
docker compose --env-file .local/settings.env ps
```

Open [Documenso](http://localhost:4311) after migrations complete. Create a synthetic account and confirm it using [Mailpit](http://localhost:8431). Use a dedicated test email such as qa@example.test. In team settings create an API token. Save its value alone in `.local/apikey.txt`. Enable the signing certificate page and leave additional audit pages off. Configure a v1 document webhook with the value of WEBHOOK_SECRET in `.local/settings.env`. Select document.signed, document.completed, document.rejected, document.cancelled and recipient.expired.

Keep the local directory private. It contains credentials, certificate material and temporary signing links. The certificate is valid for 180 days. Keep the environment file paired with its database volume. Regenerating the encryption keys can make the database unreadable. To stop the containers while preserving data, run `docker compose --env-file .local/settings.env stop`.

## Test the real provider

Use the webhook target `http://host.docker.internal:15482/api/leases/signature-webhook/documenso` for the isolated test. Only this local Docker stack permits the internal callback host. The test starts the signing routes on loopback. The normal API can stay stopped.

```powershell
$env:WEKAZA_LOCAL_DOCUMENSO = (Resolve-Path .local).Path
Set-Location ..
dotnet test TrustRent.Tests --filter "FullyQualifiedName~RentalActivationFlowTests|FullyQualifiedName~DocumentSigningPinServiceTests"
```

By default the tests use in-memory storage. To run migrations and verify concurrent code consumption in PostgreSQL, supply WEKAZA_ACTIVATION_TEST_POSTGRES with a dedicated local test connection string using a database whose name begins with wk106_. Use a fresh database. Test data and rejected envelopes can persist. Do not configure WEKAZA_SIGNING_TEST_URL for this run.

One case needs four human or browser test actions. Open the URL from `local-documenso/.local/session.txt` privately in a clean browser context. Sign only the synthetic contract. At confirmation, use the code addressed to that test signer in the isolated Mailpit inbox. This tests Documenso confirmation. It is separate from the WeKaza PIN. After each callback, the test replaces that URL with the next recipient's link. Repeat in order for the owner, tenant, co-tenant and guest guarantor. Each step times out after five minutes. Never paste the links in a report. The test checks the seal, page contents, signature positions and certificate attachment. It rejects a wrong envelope, wrong participant and changed stored export. It also checks the initial payment transition using a simulated payment service. PIN dispatch uses a separate mocked transport test.

## Use the local WeKaza API

Change the webhook target to `http://host.docker.internal:5281/api/leases/signature-webhook/documenso` for the normal local API. Use only a development environment with local test users and controlled delivery channels. In a separate PowerShell terminal run the following from this folder.

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
.\Use-LocalSigning.ps1
dotnet run --project ../TrustRent.Api --launch-profile http
```

The helper overrides the development simulator on port 4310 for this terminal only. Keep the simulator available for repeatable negative tests. Switch the webhook back to 15482 for the isolated integration test.

## Testing timestamp enforcement

The integration harness accepts `WK_TSA_PIN` from the ignored local settings file or the test process environment. For an isolated test, use a throwaway RFC 3161 service with a dedicated signing certificate and critical timestamping usage. Set `WK_TSA_URL` for Docker Compose and supply the matching 64-character SHA-256 leaf pin to the test process. Restart the Documenso app before signing. Check that the signed export passes and the provider event records the pin. Restore the original app configuration afterwards. No customer PDF or production key is needed. The offline `TimestampTests` also exercise missing, untrusted and wrong-imprint tokens.

## WeKaza branding and return path

In the team used by the API key, open Settings → Branding, enable branding and upload [the WeKaza logo](../TrustRent.Modules.Leasing/Contracts/Assets/WeKazaLogo.png). Set Primary to `#12625c`, Primary Foreground to `#ffffff` and Ring to `#19766d`. Leave each colour field before closing the picker. Save changes, reload and verify the logo on a test signing page. These settings live in the provider database. Apply them separately to each environment.

The app handles review, consent, PIN and status. The browser navigates to the standard Documenso signing page. This uses the [Community API integration](https://docs.documenso.com/docs/policies/enterprise-edition) and preserves provider disclosures. Check [the licensing FAQ](https://docs.documenso.com/docs/policies/licenses) before considering an iframe, SDK or source changes.

Set `ElectronicSignature__Documenso__ReturnOrigin` on the API to the public WeKaza web origin, e.g. `https://staging.wekaza.pt` for staging. The local helper uses `http://localhost:5173`. Serve `/assinatura/regresso` on direct browser requests. New envelopes share this fixed return address. Only the original authenticated application tab remembers the application path until expiry. Guest links, signing tokens and application IDs stay out of the return address. Guests, missing browser storage and envelopes without a matching return address use a separate tab. On mobile, close the in-app browser to refresh. Always confirm completion through the API.

## Hosted deployment checklist

Follow the [Railway configuration and certificate runbook](../Documentation/Documenso/README.md) for the full setup, staging callback checks and key rotation.

- Keep the original documents, signature records and certificate secrets backed up. Review historical in-progress manual or non-Documenso requests before deploying. They cannot silently switch method. Apply the SigningEvidence migration before this release.
- Deploy API, web and mobile together. PIN verification now returns `signingUrl` and an optional `returnUrl` instead of `embeddedUrl`. Finish pending signing sessions before switching where possible. Earlier sessions lack the new recipient name binding and can require manual review. Preserve any prior signatures. PIN verification requires the versioned electronic signing agreement. The final Documenso confirmation records the signature separately.
- Configure ElectronicSignature__Provider as Documenso. Set ElectronicSignature__Documenso__BaseUrl to the public HTTPS origin, ApiKey and WebhookSecret under the same prefix, and SealSha256 to the independently verified 64-digit SHA-256 fingerprint of the DER leaf certificate. Use a separate production certificate and credentials. Do not use any local settings or private network exceptions.
- Configure the same v1 events on the public HTTPS API endpoint. Match the deployed Documenso version and export settings. Validate the standard signing link, branding, return page, user identities, PIN channels, sequential signing and return of the matching PDF using test users before enabling customer contracts.
- Keep the certificate attachment enabled. Do not remove verification checks to accommodate an unknown format. Confirm the deployment's signing disclosure with Portuguese counsel before launch. The service seal does not establish a qualified signature for any participant.
