# 2.01 · Trust score calculation

The same rule applies to tenants and landlords. The score starts at 50. It is an indicator, never a decision to accept or reject an application. Payment history is separate.

| Input | Effect |
|---|---|
| Verified identity with an unexpired validity date | +20 |
| Verified no-debt certificate with an unexpired validity date | +15 |
| Verified address | +10 |
| Valid published reviews received | Average rating minus 3, multiplied by 7.5, rounded to the nearest integer with ties to even. Range −15 to +15. |
| No eligible reviews | No adjustment |

The final range is 0–100. A document counts through its expiry date in UTC. A missing date gives no dated bonus. The address verification model has no expiry field. Recalculating does not unlock profile fields or change document verification flags.

Only published ratings from 1 to 5 from another account count. Within a review pair each reviewed person receives at most one rating. If duplicates exist, the latest publication wins and the review ID breaks exact ties. An unpaired legacy record uses its own ID. Separate reviews may have the same rating. Anonymised accounts are excluded from recalculation and comparison.

## Applying changes

Use `ITrustScoreService.SaveVerificationAsync` for verified profile changes and `SaveReviewsAsync` for review publication, moderation or deletion. The API uses the same PostgreSQL database for the identity and leasing schemas. A failed score write rolls back the associated change. The daily Hangfire job `trust-score-expiry` runs at 00:05 UTC for documents whose last valid day was the preceding UTC date. After an outage, replay `TrustScoreService.RefreshExpiredAsync` with each missed UTC run date. It evaluates current facts, including any subsequent renewal. The scheduled job does not rewrite the entire population.

## Before any historical correction

From the backend root, use the normal environment configuration for the intended database. Prefer a read-only database role. Keep credentials outside command history.

```powershell
dotnet run --project TrustRent.Api --no-launch-profile -- --compare-trust-scores
```

This command exits before migrations, demo seeding, web startup and scheduled jobs. It uses a read-only repeatable-read transaction for both schemas and emits an aggregate JSON result. It never writes scores or prints individual identifiers. The output shows the UTC date, number examined, how many calculated scores are higher or lower, existing out-of-range scores and the largest absolute difference. Unchanged equals examined minus higher minus lower.

Record the aggregate before deciding whether to repair historical records. Review old missing expiry dates, duplicate pairs and legacy demo scores. No historical update is bundled with this release. On staging, verify a repeat upload, expiry, replacement, pair publication, withdrawal from publication and deletion. Check the user and administrator views after a fresh request.

## Verification

Run `dotnet test TrustRent.Tests --filter "FullyQualifiedName~TrustScoreTests|FullyQualifiedName~ReviewServiceTests"`. By default this uses isolated in-memory databases. To exercise PostgreSQL transaction rollback and replay, point `WEKAZA_TRUST_TEST_POSTGRES` at a new disposable local database named with the prefix `wk201_`. The test migrates the database and writes synthetic profiles. It never calls a live document extraction service.
