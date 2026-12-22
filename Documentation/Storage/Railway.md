# WeKaza private documents on Railway

**19 December 2026 · Deployment report for 2.02.11**

**Release decision** · Local storage implementation tested. Hosted rollout pending. No Railway project, region, credentials, volume, provider or backup was inspected or changed. The operator must establish those facts for each environment.

**First action before any redeploy** · Preserve the current API filesystem and database references while the existing deployment is accessible. Changing variables or attaching a volume can replace the deployment or obscure the old directory. A new empty bucket cannot recover PDFs previously lost from ephemeral storage.

## 1. Preserve and inventory

- [ ] Pause new signings and contract changes for the cutover. Coordinate in-flight Documenso events, Hangfire workers and retries. Record deployment IDs, versions, environment and current working directory. Do not copy customer files into tickets, terminals, local Git folders or build artifacts.
- [ ] Identify the actual API contract root and volume. The image works in /app and the default relative root is ./storage/leases. Check older signed fallbacks under contracts/signed. Preserve originals, signed PDFs, all .audit.enc files, the application and Documenso databases, existing encryption keys and the Documenso document store. Use an authorised encrypted destination with restricted access. Preserve the directory hierarchy.
- [ ] Compare the database references with the filesystem inventory. Account for files without references separately. Record missing files and which copies can be obtained from Documenso or backups. Do not regenerate, re-sign or substitute a new PDF for a missing signed original.
- [ ] Back up PostgreSQL and prove a restore. Take a second snapshot after migration. Keep the old source read-only until reconciliation, recovery testing and release approval.

## 2. Location and data processing

Choose **EU West, Amsterdam** for WeKaza API, workers, PostgreSQL, Documenso and its database. Check replicas, volume locations, backups and any external recovery service separately. The [service region](https://docs.railway.com/deployments/regions) is `europe-west4-drams3a`. The [bucket creation region](https://docs.railway.com/cli/bucket) is `ams`. These settings are independent. The S3 API signing region may be `auto` and is not proof of residency. [Railway bucket region selection](https://docs.railway.com/storage-buckets) is fixed at creation. Move an incorrectly located bucket through a verified copy to a newly provisioned one.

We recommend EU storage as an operating policy. The GDPR permits certain transfers outside the EEA subject to Chapter V. Check adequacy or appropriate safeguards, any necessary assessment and supplementary measures with counsel. Check remote access, support, logs, subprocessors, cloud OCR, email and document copies as well as storage. See the [EDPB transfer guidance](https://www.edpb.europa.eu/sme/be-compliant/international-data-transfers_en) and [European Commission adequacy decisions](https://commission.europa.eu/law/law-topic/data-protection/international-dimension-data-protection/adequacy-decisions_en).

- [ ] Review and execute the [Railway DPA](https://railway.com/legal/dpa) using its execution procedure. Keep the countersigned document and subprocessor list. Confirm end-user and guarantor coverage. Exhibit A refers to end-user data and lists no special-category data. Review incidental sensitive information before enabling new uploads. Region selection alone cannot establish compliance.
- [ ] Confirm legal retention and erasure rules for agreements, records, backups and holds. The existing Storage__RetentionYears value does not schedule deletion or establish a legal period. See the [inventory](../RentalRules/DocumentStorage.md).

## 3. Provision four private buckets per environment

Deploy staging first with synthetic data. Use new credentials, encryption keys and buckets for production. No direct browser access or public CDN is required.

| Configuration group | Example resource | Contents | Policy |
|---|---|---|---|
| Contracts | wk-contracts | Original and signed PDF versions | Durable. No age-based lifecycle |
| Evidence | wk-evidence | Documenso audit payloads | Durable and restricted |
| Temporary | wk-temporary | Temporary application material and private listing draft files after scanning | Application-controlled disposal. No blanket age rule that could bypass a hold |
| Recovery | wk-recovery | Independently readable encrypted copies of durable objects only | Separate credentials. Prefer a separate EU account or provider with versioning and protected backup retention |

Railway offers private S3-compatible storage. Its [current S3 compatibility list](https://docs.railway.com/storage-buckets) does not include S3 server-side encryption controls, versioning or object locks. WeKaza encrypts each file before upload with AES-256-GCM and verifies both durable copies. The API can write to both destinations. Two writable buckets in one account do not protect against account compromise, provider loss or a common deletion. Keep a separate protected backup of the database, objects and key material. For example, evaluate [S3 versioning](https://docs.aws.amazon.com/AmazonS3/latest/userguide/Versioning.html) and [Object Lock](https://docs.aws.amazon.com/AmazonS3/latest/userguide/object-lock.html) with retention approved by counsel.

Grant list, read and write for each configured bucket and delete for temporary objects only where the provider allows it. The API never requests deletion from a durable bucket. Railway read-only credentials cannot write. Production backups should use a separate administrative boundary. Restrict key access to backend runtime services and protected recovery operators.

## 4. Set API and worker variables

Set these on each instance that generates or reads documents. Keep credentials out of web, mobile, Backoffice, database settings, build arguments and Git. The reference example assumes the Railway resource is named wk-contracts. Use the actual resource name and the Credentials tab.

```dotenv
Storage__Provider=S3
Storage__KeyId=k202612
Storage__Keys__k202612=<base64 of exactly 32 random bytes>
Storage__Contracts__Bucket=${{wk-contracts.BUCKET}}
Storage__Contracts__Endpoint=${{wk-contracts.ENDPOINT}}
Storage__Contracts__Region=${{wk-contracts.REGION}}
Storage__Contracts__AccessKey=${{wk-contracts.ACCESS_KEY_ID}}
Storage__Contracts__SecretKey=${{wk-contracts.SECRET_ACCESS_KEY}}
Storage__Contracts__PathStyle=false
```

**Repeat all six bucket variables** under `Storage__Evidence__`, `Storage__Temporary__` and `Storage__Recovery__` using each bucket's own values. For external recovery, use its private credentials, HTTPS service endpoint, bucket, addressing mode and signing region. Use the generated BUCKET value including its suffix. Use the base endpoint without a bucket or path. Set PathStyle=true only when the provider specifies path-style requests. All four bucket names must differ. Recovery credentials must differ from each primary credential pair.

Generate the key in an approved secrets manager. Keep a separate encrypted recovery copy. Retain the existing application Encryption settings for legacy evidence and the signing provider's own keys. To rotate, add a new Storage__Keys__ identifier everywhere, verify readers can access old and new keys, then change Storage__KeyId for new writes. Never replace an old key under the same ID. Losing the key or the PostgreSQL metadata can make both copies unreadable.

For emergency legacy operation only, `Storage__Provider=Local` on Railway requires an absolute Storage__ContractPath on an existing [Railway volume](https://docs.railway.com/volumes) under RAILWAY_VOLUME_MOUNT_PATH. A bare absolute path is insufficient. New deployments with the default relative path will refuse to start on Railway. Local mode does not provide S3 backup or temporary-file jobs.

## 5. Deploy and reconcile

1. Confirm backups and the maintenance window. Use the existing .NET 8 image in /app with production settings and SeedSettings__RunDemoData=false. Stage variables together. Review all pending migrations for the deployment. The standard migration command runs normal initialisation for all contexts, including reference and admin seeders. The storage additions are Leasing migrations 20261219224524_PrivateDocumentArchive and 20261219225112_TemporaryDocumentAudience.
2. Run the existing pre-deploy migration process. Keep legacy file operations out of pre-deploy. [Railway mounts volumes at runtime](https://docs.railway.com/volumes).
3. Use an authorised runtime process with the same keys, buckets, PostgreSQL connection and mounted legacy source as the API. Stop API writers and background workers for migration. Run each storage command separately. CLI storage commands exit without starting HTTP, Hangfire or seeders. Never place --storage-migrate or --storage-restore in the regular start command.

```sh
dotnet TrustRent.Api.dll --migrate-only
dotnet TrustRent.Api.dll --storage-check
dotnet TrustRent.Api.dll --storage-inventory
dotnet TrustRent.Api.dll --storage-migrate
dotnet TrustRent.Api.dll --storage-inventory
dotnet TrustRent.Api.dll --storage-verify
```

| Command | Expected result and action if unsuccessful |
|---|---|
| --storage-check | Verifies current key format and listing connectivity for all four buckets. Test actual writes, reads and recovery separately. |
| --storage-inventory | Read-only check of lease references, original and final hashes and recorded signing audit evidence. Check each local or archived result and investigate every unresolved lease. Does not enumerate unreferenced objects or filesystem files. |
| --storage-migrate | Opt-in mutation. Copies recognised legacy sets, verifies recovery copies, then updates lease and signatory references in a transaction per lease. Leaves source files intact. Existing archived sets are checked and skipped. A failure on one lease does not roll back previously committed leases. Keep the report in restricted operations storage. |
| --storage-verify | Reads each ready durable record and its recovery copy. Records the last verification or failure in PostgreSQL. Exit status 1 means investigate. A zero count is meaningful only if no documents were expected. |
| --storage-restore=DOCUMENT_GUID | Explicitly rewrites one primary object from a verified recovery copy using its existing metadata. Back up the current primary first. Use the document ID from a verification failure, never a lease ID. Record approval and run --storage-verify again. |

Storage__ContractPath must resolve to the original root while migrating. Relative paths depend on the working directory. Expected layouts are ROOT/LEASE_GUID/file.pdf and ROOT/signed/LEASE_GUID/file.pdf with an optional .audit.enc sidecar. Manual review is required for missing hashes or evidence, alternative layouts, linked files, mixed references, audit decryption failures, documents larger than 64 MiB or missing files. Investigate abandoned writes and objects left by interrupted migrations separately. Never bulk-delete them on the basis of age.

## 6. Hosted acceptance and monitoring

- [ ] Verify /health/ready reports healthy S3 storage. Monitor this separately from /health/live. Finish a synthetic rental with Documenso in staging, including a co-tenant and guarantor. Compare the original and final hashes. Confirm the audit record, signed document, recovery copies and receipt. Confirm an unrelated user is denied. Ensure the management-only flow continues without a fabricated signed PDF.
- [ ] Replace the staging API container without relying on its old local files. Download the same signed document and receipt again as authorised parties. Re-run inventory and verification. Check Documenso persistence and backups independently using the [signing checklist](../Documenso/README.md).
- [ ] Test a recovery drill on synthetic staging data. Verify the recovery copy first. Simulate an unavailable primary in the isolated exercise. Restore one record and compare the bytes. Restore a database snapshot and keys in an isolated environment, then repeat access checks. Reconcile erasure and hold decisions before granting access to restored data.
- [ ] Check Backend Hangfire jobs. storage-integrity verifies both copies weekly on Sunday at 02:20 UTC. storage-temporary runs every 15 minutes. Follow up on retries, stale writes and failed jobs. Check API latency and egress before scaling. The current write path requires both durable destinations, so a recovery outage can delay signing completion. Do not mark the contract complete manually.
- [ ] In Backoffice → Definições da plataforma → Armazenamento inspect logical bytes, alerts, failures, legacy paths, overdue removals and holds. The figure excludes recovery overhead and untracked objects. Reconcile against provider usage. Settings readers see operational metadata. Editors must supply a reason to suspend or resume disposal. A hold cannot reopen access. Review failure IDs with authorised operations staff.
- [ ] For W05 apply Catalog migration `20261221180638_PrivateListingDrafts`. Keep the shared Data Protection key ring and document encryption key history available to API and worker instances. Listing fields can be saved without object storage. To save attached originals and photos configure the S3 provider, the temporary bucket, document keys, and a reachable ClamAV service with `Documents__ScannerHost` and `Documents__ScannerPort` (default 3310). Keep the scanner private, update its definitions and test the actual upload limits. Uploads fail closed when scanning is unavailable.
- [ ] In Backoffice check **Rascunhos privados de imóveis** separately from the shared document room. Default expiry is 30 Lisbon calendar days from the last changed save with a seven-day warning. Verify `listing-draft-maintenance` in Hangfire every 15 minutes. Check in-app warning delivery, loss of access at expiry, cleanup on conversion or removal and retry after a test storage outage. Include detached draft objects in capacity and deletion checks. Avoid bucket age deletion that would bypass an extended draft or an unrelated hold.
- [ ] In Confiança e documentos set the warning threshold, temporary file size and count, permitted categories and time windows. Defaults are 10 GB for the dashboard alert, 10 MiB per temporary PDF, six files, 30 days of inactivity, seven days from the last required signature or confirmation and 48 hours of notice. New temporary records capture their own limits. Temporary access ends on expiry or loss of eligibility even if physical deletion is delayed. No durable archive is subject to that job.
- [ ] Maintain separate alerts for failed jobs, missing archives and backup failures. The Backoffice threshold is a visual warning. Schedule and test [volume backups](https://docs.railway.com/volumes/backups) for each relevant volume. Volume backups do not cover the S3 archive.

**Rollback** · Pause writes and preserve all versions. Before reference changes, revert the release only if the legacy source is intact and mounted. After reference changes keep an archive-aware API and the complete key ring. Older code cannot read wk1 references. Reconcile writes since the snapshot before any coordinated database restore. There is no automatic conversion back to filesystem paths.

## 7. Evidence and limits

Local Docker tests used two MinIO servers, four buckets and a disposable PostgreSQL database. The test flow generated a PDF, used a simulated signing provider, read the final PDF for authorised parties and checked that no PDF appeared in the local working directory. Other checks detected corruption, recovered bytes, migrated a synthetic encrypted audit, and exercised temporary access, expiry, holds and retries. After restarting both containers a fresh process verified 36 synthetic archive records and four migrated lease references with zero failures. See [local setup](../../local-storage/README.md).

No real customer document or hosted environment was migrated. The application document room still requires a scanning and quarantine integration, upload and recipient UI, delivery receipts, replacement handling and energy-certificate controls. The storage service has no public upload route. Do not describe the room or legal delivery as live. The archive currently integrates generated agreements, signed PDFs and Documenso audit payloads. Other categories in the [inventory](../RentalRules/DocumentStorage.md) remain on their existing paths until separately integrated.

### Final local checks

The Release publish was run from a separate output directory. With additional synthetic runs, the published commands verified 50 ready document records and six migrated lease references with zero unresolved records. An invalid provider blocked startup before database migration and returned exit code 1. A simulated recovery outage left the version unavailable until a successful retry. These tests are separate from the hosted acceptance checklist.

Backend tests passed 1,004 cases. The external Stripe reconciliation test was skipped. Backoffice passed 60 tests, lint and the production build. Review the Backoffice bundle warning separately. Full end-to-end QA is deferred.

## Image processing

On 22 December 2026 SkiaSharp replaced ImageSharp. Keep the SkiaSharp and SkiaSharp.NativeAssets.Linux.NoDependencies versions aligned. The API container includes the native Linux library through NuGet. No Six Labors license variable is required.

- New listing photos, avatars and ticket images use the shared optimiser. It renders the first frame upright, limits display width to 1920 pixels without enlarging small images and encodes WebP at quality 80. The output excludes original EXIF and GPS metadata. Existing files, private draft originals and document uploads are unchanged.
- The optimiser allows up to 20 MiB per file, 12,000 pixels per side and 50 million input pixels. Stricter endpoint limits still apply. Listing creation and editing check headers before queuing uploads. Full decoding happens in the worker. One conversion runs at a time per process to limit peak memory.
- Verify a rotated JPEG, transparent PNG and existing WebP with synthetic files on staging. Check orientation, aspect ratio, deletion and the absence of source metadata. Check the property upload queue and memory during a batch upload. Confirm a rejected oversize photo leaves the listing unchanged.
- Local verification covered the API Release build, Linux container build and conversion of a 4032 × 3024 JPEG to a 1920 × 1440 WebP inside the published container. No hosted storage calls were made.

### Browser preparation

Deploy the API before the web client. The authenticated web client reads `GET /api/image-preparation` for each selection. If the policy cannot be retrieved, the user must select the photos again. The existing Admin platform settings table stores `web.image-preparation.v1`. No new migrations, environment variables or image service are needed.

Backoffice **Definições da plataforma → Fotografias** controls the original file size (default 50 MB), longest side (2560 px), WebP quality (90%) and parallel conversions (one, optionally two). The switch pauses resizing while keeping the original size check. Changes require settings edit permission and a reason, recorded as `images.settings`. Check with a read-only account as well.

The browser keeps files that fit both the longest side and upload limits. For larger photos it prepares a new file locally, with a PNG fallback if WebP encoding is unavailable. The prepared file is used for preview, draft and publication. Existing drafts and documents are unaffected. The browser caps inputs at 210 million pixels and 24,000 px per side. Devices may fail to decode smaller files too. Test a rotated phone photo on target devices before rollout. The web upload limits after preparation are 20 MB for listings, 5 MB for avatars and 10 MB per ticket image. Total request limits and independent server validation still apply.
