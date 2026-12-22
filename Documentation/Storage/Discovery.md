# Saved homes and search alerts · W09 rollout

These features use Catalog PostgreSQL, existing application keys, Hangfire and email. No new object storage or tracking provider is needed. The web and Backoffice changes are separate deployments.

## Before enabling traffic

1. Verify a Release build in the deployment environment. The image processing dependency was replaced with SkiaSharp on 22 December 2026. The API Release build and the published Linux container passed locally. Check a synthetic property photo upload using the [image processing checklist](Railway.md#image-processing).
2. Back up the database. Run the existing API migration step (`--migrate-only`) before running new API instances. Check Catalog migration `20261221200340_ListingDiscovery`. Existing public listings get an initial publication timestamp. Confirm current listing eligibility, hidden properties and cycle resets using synthetic records.
3. Keep the existing Data Protection key store and blind-index key stable across workers, deployments and restores. Check that a search saved before a restart can be read and deleted after it. Use the same HTTPS web origin for all workers via `Frontend__BaseUrl` or `App__FrontendBaseUrl`. Check the public property and authenticated Guardados links.
4. Review the privacy seed in `CommunicationCatalog`. The seeder skips existing document types. Publish the reviewed privacy revision separately for existing installations and check both the notice and user preferences. Resolve small-count and unsubscribe questions before enabling those parts.
5. The initial platform switches are enabled. Keep traffic isolated during setup. In **Definições da plataforma → Interesse e alertas**, disable features awaiting approval. Saved searches start with emails off. Visit measurement requires an affirmative account choice. Test with synthetic accounts and a mail sink before using a live provider.

## Operations and rollback

- Read with `settings.read`, change with `settings.edit` and a reason. Check audit action `discovery.settings`. The policy is stored under `catalog.discovery.v1`. Never insert sample counts into live listings. Shorter bookmark lifetimes can delete data on the next cleanup. Search validity applies when a search is created.
- Check Hangfire jobs `listing-discovery-cleanup` at minute 12 each hour and `saved-search-digests` at minute 05. Dispatch checks the configured Lisbon hour, by default 09:05. Test opt-in, overlap, pause, withdrawal, expiry, closed listings, email suppression and deletion. Check cleanup of unavailable references, 60-day visits and eight-day delivery claims.
- Compare aggregate counts of accounts with successful or failed sends in the last 24 hours with provider status. These counts do not measure opens or final delivery. A match is claimed before contacting the provider. A timeout may leave it unsent. Do not clear claims to force a retry. Investigate origin, provider and key access without copying recipients or criteria to support tickets.
- Pause summaries independently of mandatory communications. To remove public pressure, hide counts separately. Disabling new saves still allows removal. Pausing sends preserves user preferences and expiry. To roll back application versions, stop the new recurring jobs on all workers first and preserve Catalog data and keys.
