# Trust Profiles · Phase 2 delivery criteria

Scope accepted on 18 December 2026. First implementation on 19 December 2026. Keep sharing disabled until the access and legal checks pass. The [payment evidence record](RentalHistory.md) tracks reconciliation separately.

## First implementation · 19 December 2026

| Area | Available in code | Still required before rollout |
|---|---|---|
| Tenant and landlord | Private dashboard on web and mobile. Role-specific verified relationships, completed tenancies, non-overlapping managed days and published lease review count and mean. Only the tenant can contribute attributable monthly collection statistics to their profile. | Review source and freshness labels, dated review history, evidence correction and support routes, then reconcile both payment paths. Account settings currently covers account corrections only. |
| Property | Public passport with title verification, declared tax and registry references, use licence or declared exemption, reported energy reference and expiry. The energy class remains visible independently. | Portal SCE, original delivery and structured property reviews. No former-occupant details or historical aggregates are released. |
| Exchange | Dashboard summaries stay private. Each eligible application has an optional exchange with the principal applicant and a separate one with a joined co-applicant. Both directions require approval. | Exercise owner and co-applicant changes, simultaneous actions against PostgreSQL, expiry, retention, access exports, audit access restrictions, suspension and sign-out on shared devices. |
| Backoffice | Settings → Confiança e documentos. Edit permission, reason, validated ranges and audit. Configure private views, each verification indicator, reviews, punctuality, minimum payment sample, property indicators, exchange availability and lifetime. | Storage policy applies to newly stored temporary files. File intake is independently gated and disabled by default. Historical property aggregates remain closed. See the [storage rollout](../Storage/Railway.md). |
| Application | Web and mobile have stopped sending the legacy ShareProfile flag. The API ignores legacy opt-in values. Mobile validates and sends the applicant NIF and accepts the current terms version separately. | Verify mobile production submission, updated terms, both invitation roles and the separate property publication terms gate. |

### Deployment and evidence

1. Deploy the Catalog migration `20261219002124_ReciprocalProfileExchange` before using the endpoints. Keep exchange off by default. Existing applications and old flags confer no permission. No user database was migrated in this step.
2. Authenticated `GET /api/trust/me/{role}` accepts tenant or landlord. Use `GET /api/trust/applications/{id}/{seat}` with tenant or coTenant. The statusOnly option checks panel availability without loading a profile. No shared summary is returned by GET. Responses use private, no-store. Clients drop summaries on hide, navigation away or timeout. Already viewed information cannot be recalled.
3. POST to the application endpoint to request, accept, view, decline or withdraw. Access is bound to the two parties, displayed facts and application. A request reserves one exchange for that pair. The initial lifetime defaults to 14 days. The configuration applies to new requests. A changed summary blocks access. Both directions close on refusal or withdrawal. Rejection, lease creation, expiry or purge prevent further reads. Pausing exchange blocks reads and still allows withdrawal.
4. Events record role, action, time and summary digests where applicable. Expiry is enforced from the deadline. Notifications are best effort. Rejected applicant retention removes events and grants. Define event disposal for other outcomes, a delivery retry policy, and export or correction handling before enablement. Existing published reputation and authorised operational contact data remain separate from this exchange.
5. The public listing and third-party profile and invitation paths previously indicated personal document checks. These indicators were removed or suppressed. Confirm all legacy clients handle missing checks neutrally. Verify neither the public score nor other published data discloses individual checks by inference.

## Energy certificate release issue

For covered Portuguese rentals, distinguish the obligations in [Decree-Law 101-D/2020, consolidated text](https://diariodarepublica.pt/dr/legislacao-consolidada/decreto-lei/2020-150571263).

| Stage | Rule and delivery criterion |
|---|---|
| Scope | Check article 18 exceptions and regional requirements. A short non-permanent tenancy alone does not establish an exemption. |
| Public listing | Articles 22 and 33 address energy class display and advertising platforms. Display the class consistently. Confirm the Portal SCE interoperability process with ADENE, including mismatches, replacement, expiry, unavailability and republication. Keep the original file private. |
| Prospective tenant | Offer authenticated access early. Under article 29(1)(c), provide a copy or digital access to the contents before any preliminary agreement. Never equate the rating alone with the contents. |
| Final agreement | The owner must deliver the original before conclusion. Prefer the [official digital PDF](https://www.sce.pt/certificacao-energetica-de-edificios/consumidores/) without rewriting it. Give every contracting tenant a way to retain it. Confirm the evidence required with counsel. See [SCE delivery guidance](https://www.sce.pt/comunicacoes/transacao-sem-certificado-2/). |
| Management without drafting | Identify when parties become bound, including off-platform. Offer delivery before that point. A later platform acknowledgment cannot establish an earlier delivery. |

PropertyPublicationValidator checks the presence of the number and class and the expiry date. The earlier web and mobile passports treated supplied numbers as proof. Both now show supplied references separately from title verification. A class or reference cannot establish current registration. The application room now supports private original delivery. Portal SCE integration remains open. ContractGenerationService, ManagementAcknowledgment and DocumentsTab present fields. Record the source, timestamp, property match and result of any real verification. Use neutral labels until verified.

Proposed acceptance checks include authorised download, denied access for unrelated accounts, correct unit and version, replacement before signing and an exception path for documented exemptions. Track availability, notice, access and receipt separately. Keep the certificate separate from personal profile consent. Determine whether external delivery is supported, what evidence it needs and when stored files must be removed. Verify renewal obligations with counsel in light of [Directive (EU) 2024/1275, article 20](https://eur-lex.europa.eu/legal-content/EN/TXT/?uri=CELEX:32024L1275).

## Viewer and exchange

- Provide a private preview from the dashboard. Show source, last validation, expiry, limitations and a correction route. Separate completeness prompts, identity checks, measured rental facts and published reputation. New users see insufficient data without a penalty.
- Either side may request one exchange per active application. Each sees the exact information they will share. Require two active grants for each landlord and applicant pair, independently for co-applicants. No old ShareProfile flag grants access. No automatic rejection or score change after refusal. Withdrawal ends both directions. Close access on rejection, withdrawal, completion or purge. Never expand the shared scope silently.
- Enforce access on the server for every request. Avoid cached personal summaries on shared devices. Notify the affected parties. Record grant version, request, authorisation, access, expiry and revocation without copying sensitive content into the audit log. Restrict operator access. Test former parties, guests, unrelated owners and direct requests.
- Tenant view includes appropriate verification indicators, completed relationships, observed duration, attributable confirmed rent periods and timely payments with a clear denominator. Keep unknown, reversed and disputed cases out of adverse metrics. Show only published tenant reviews. Exclude financial documents, earnings, payment amounts, transaction details, previous addresses, counterparties and individual disputes. Keep income validation separate.
- Landlord view includes personal verification, verified experience and landlord reviews. Add response times, maintenance resolution rates and deposit outcomes only after defining the observation windows, responsibilities, dispute exclusions and settlement evidence. Property checks apply only to the listing in question.
- Public property indicators distinguish supplied, extracted, checked and expired evidence. Show appropriate status for title, tax record, land registry, use licence or exemption and energy certification. Do not expose source records, personal identifiers or previous leases.

## Property reputation

Collect structured ratings separately from reviews of people. Cover condition, listing accuracy, sound insulation, thermal comfort, damp and ventilation, equipment and value. Limit submissions to verified rental relationships and prevent duplicate ratings. Provide correction and moderation. Do not publish free text for the property in the first version.

Use a verified unit identity across relisting, recheck title on transfer and never transfer a previous owner's reputation. Record major renovations to contextualise older ratings. Keep aggregates disabled until counsel and a re-identification assessment approve publication. Evaluate completed rentals, typical duration and property ratings using at least five independent completed relationships as a proposed test threshold only. Test small groups, linked occupants and changes between successive releases. Never publish per-tenancy timelines, former occupants, rents, disputes or deposit outcomes for a unit.

Full QA is deferred until the delivery stages are complete. Add coverage for all three profiles, mobile NIF submission, both rental modes, document access and the complete exchange lifecycle.

## 2.02.7.1 · Temporary application documents

The [storage inventory and delivery criteria](DocumentStorage.md) cover the temporary room, durable annexes, separate receipt evidence, notification and deletion schedules, and Backoffice controls. A manual download is optional. When enabled, opening the current certificate and confirming receipt are required separately for each contracting tenant before signing or management confirmation. Keep the delivery mechanism independent of personal profile exchange.

## Verification checkpoint

On 19 December 2026 the full .NET suite passed 996 tests with one optional external test skipped. The Catalog model matched its migration. Web passed 122 tests, Backoffice 58 and mobile 388 across Android and iOS. Lint passed in all three clients. Web and Backoffice production builds passed, with a large bundle warning on Backoffice. These checks do not cover a deployment, live provider, storage recovery or end-to-end QA.

## 2.03 · Sources, validity and correction requests

The authenticated owner view shows dated evidence when available and a fresh calculation using the account score policy. The score starts at 50, includes eligible verification bonuses and an adjustment for qualifying published ratings across roles, including maintenance. The role-specific rental summary uses published lease reviews for the selected role only, with one rating per pair. Neither rent punctuality nor phone confirmation scores points. An empty history is neutral. The catalog does not reject applications based on this score.

Verification dates, certificate expiry dates and the score calculation remain outside the reciprocal exchange. Each exchange displays the history cutoff and the time current verification was checked separately. Grace days are returned with visible monthly evidence and participate in the preview digest. Existing grants with a changed summary require renewed consent. Missing document dates do not count as current. An expiry date is inclusive through the UTC day used by the score policy.

On web and mobile, open the private profile to submit a correction under the authenticated support account, inspect prior cases or reply to support. Only the text supplied by the user, role-specific category and subject are sent. Support must correct the source record. A ticket does not directly edit a score or constitute a moderation decision. Review reports and appeals are handled under 2.04.

Local checks on 20 December 2026 passed 1,027 backend tests, 133 web tests and 400 mobile tests. One optional Stripe test was skipped. Web and mobile lint and the web production build passed. Full QA remains deferred.

## 2.04 · Blind reviews and reversible moderation

A valid pair links reciprocal reviewers for the same lease or maintenance ticket. PostgreSQL serialises submissions and expiry by locking both rows in a stable order. A valid second submission can publish both ratings. A missed deadline closes only the due invitation. A submitted review stays private while the other invitation remains open or a linked lease dispute blocks publication. Invalid ratings are excluded from public reads. A mismatched pair is withheld for investigation.

The administration list redacts comments and ratings during the blind period. Operators cannot publish, reopen or remove an unpublished review. Operators with reviews.moderate can hide published reviews or restore hidden reviews. The legacy reviews.delete route can only hide a published review. Both actions require a reason and preserve the original publication time. The audit entry records the transition and reason without copying the full review. The hidden rating is excluded from public reviews, profile summaries and score calculations. Restoration brings it back. Deploy the updated Backoffice and backend together.

### Case workflow

- GET /api/reviews/mine returns only the caller's published and moderated threads, with private decisions on their own content. POST /api/reviews/{id}/actions accepts Reply, Report and Appeal. Only the recipient may reply to or report a published review. Only the original author may report the reply. Each can report the other person's content once. A report neither removes content nor changes the score. Public review readers receive only visible content. Other viewers can contact support.
- Backoffice prioritises cases waiting for a decision. A moderator may dismiss a report, hide content, use urgent hiding for personal data or abuse, uphold an appealed decision or restore content. Moderating a response alone leaves the rating intact. Write reasons suitable for the content author. Never include a reporter's identity or private evidence.
- A content author may submit one appeal per removal. The original moderator can decide the appeal. The API rejects repeated and stale actions. Each accepted command appends a private, ordered action with actor, target, reason and UTC time in the same transaction as the decision. Generic admin audit is secondary. Cases and outcomes are visible in the reviews screens. There are no separate email alerts.
- Deploy Leasing migration 20261220004820_ReviewCaseHistory before the API and update all clients together. The schema preserves existing published dates. It cannot recover reviews physically deleted by previous releases. Verify the moderation inbox, user isolation and dispute scenarios again in full QA.
