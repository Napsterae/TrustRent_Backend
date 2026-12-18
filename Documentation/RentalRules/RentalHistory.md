# 2.02 · Rental history source review

Status on 18 December 2026 · Local fixture cleanup complete. [Provider and sharing checks](#provider-and-sharing-checks) remain open. No history is published and no payment or incident is included in the score.

[CompareRentalHistory.sql](CompareRentalHistory.sql) reports aggregate counts in a read-only transaction. Run it against each target database before interpreting data. It checks the availability of reconciliation and dispute fields and flags missing evidence in older data. Counts of recorded successes describe source rows only. A complete inventory does not establish that a payment has settled.

## Evidence required for the history calculation

| Fact | Source and handling |
|---|---|
| Relationship | Use lease and participant IDs. Confirm activation through `LeaseActivatedAfterPayment` and the underlying initial settlement. Include both Official and Informal paths. Never infer activity from a signature, acknowledgment or service fee. Keep older ambiguous records for reconciliation. |
| Observed duration | Use the agreed start and the period actually managed. Limit open terms to the observation date. Stop observing when management ends. Count a completed relationship only with a supported ending. A management exit, assumed handover or missed payment cannot establish termination. An early ending may have a completed request with a proposed termination date different from the original end date. |
| Rent | Check payment type, payer, lease, actual rent component and provider evidence. Count a shared month once per responsible payer. Separate initial rent from advances, deposits and service fees. Reconcile refunds, disputes and reversals. Exclude another participant's share and avoid counting an advance twice. |
| Period | Group by lease, payer and explicit period. Verify against `RentSchedule` and the applicable historical rent. Use the same due-day clamping and advance allocation as billing. Exclude ambiguous duplicate successes. Retries and technical failures are not separate obligations. |
| Timeliness | The payment service can set `PaidAt` when it handles a callback. Delayed processing can therefore look like a late payment. Do not assign a late incident from that timestamp alone. Preserve unknown timing separately from on-time and late. |
| Corrections | Exclude disputed and unresolved records. Rebuild from corrected evidence. Lease arrears are separate from personal timing. Ignore legacy attempt flags and another payer's unpaid share. |
| Access | Before exposing history, test access for the subject, an eligible applicant reviewer, unrelated users, former parties, guests and operators. Avoid disclosing counterparties, addresses, balances, provider references and individual disputes. Verify audience, retention and correction rules first. |

## Next tests

Use separate synthetic tenants, an initial collection with advances and deposit, a split month with one failed share, a delayed callback, replay, a provider reversal, a dispute with correction, an open term and closure without termination. Reconcile both official and management-only leases. Verify that uncertain data cannot lower a person's score or become an adverse claim.

## 2.02.1 · Payment allocation

New rent rows preserve the billing month, contractual due date and, for initial rent, the advance range. RentAmount is the expected rent component. AmountReceived is the gross amount Stripe reported, including any deposit and advances. Null means unverified. Only a matching historical key or matching lease, payer and period metadata can identify a missing month. Leave conflicting or incomplete evidence unresolved. Never allocate a payment using its creation date. Reconcile unresolved receipts before initiating another collection for a potentially covered month.

## 2.02.2 · Timing

InitiatedAt records submission for confirmation or, if absent, creation of the verified successful charge. It cannot be inferred from checkout creation. ProviderConfirmedAt records the signed Stripe success event creation time after checking the current intent. This is evidence of success by that time, not the bank settlement date. WebhookReceivedAt is the first valid delivery of that event. PaidAt on the entity records local success and is exposed as RecordedAt. Receipts and the payment DTO use the earlier known success observation. Retries and operator replays preserve the first evidence.

For a settled month, a late arrival, missing dates or processing that began within grace cannot establish lateness. A late finding requires both initiation and verified success after grace, in chronological order. Unknown timing stays unknown. A cure requires observed success by its deadline.

## 2.02.3 · Shared rent

Use RentEvidence.Evaluate for a billable, undisputed month after checking unassigned receipts. The expected shares use the applicable rent and billing rounding. Count one obligation per payer. A €1,000 rent split equally with only one €500 share paid leaves €500 open on the lease. Send the reminder only to the payer of that outstanding share. Each tenant can see their own payment attempts. The landlord retains the lease view.

- Outstanding means unpaid on the ledger. A failed payment alone cannot establish personal lateness.
- Review excludes an amount from automatic default and cure. Examples include processing, duplicate receipts, refunds, disputes and inconsistent amounts.
- Covered recognises a lease receipt without attributing personal credit, including an alternate payer on an unsplit lease.
- Verified requires the matching payer, provider reference, rent component, gross received amount and observed success. Timing can still be unknown, including after a timely failed attempt followed by a later successful retry.

The existing arrears calendar and lease-level reminders remain operational. The calculation does not publish history or change scores. Reconcile historical records separately before using the results for any customer-facing history.

## Local verification · 18 December 2026

On a fresh PostgreSQL database, two generated-contract and two management-only fixtures retained activation, initial amounts and timestamps after simulated Stripe delivery and replay. Monthly allocation, arrears and access use separate synthetic tests. The older local schema still has three monthly rows without an identifiable period in the inventory and two leases missing activation evidence. No historical records were changed. Stripe test-mode destination charges remain a separate opt-in check.

Deploy the Leasing migrations RentAllocationEvidence and RentTimingEvidence and the Admin migration VerifiedSuccessEventTime before starting the updated API.

## 2.02.4 Initial payment discrepancy

**Original observation · 18 December 2026 · local Docker database and Stripe test mode only.** Reconciliation paused before displaying history. No database or Stripe records were changed. No live or staging records were checked.

### Checks completed

Read the older local database in read-only transactions. Of seven rent payment rows recorded as successful, five matched the exact lease IDs and payment references in LeasingSeeder. These account for all three monthly rows without period evidence and both active leases missing the payment activation event. They span both contract paths. Exclude these fixtures from provider comparisons and personal history. Do not invent dates or activation events.

The two other rows were initial payments for active Official leases. Each had a LeaseActivatedAfterPayment entry and a processed payment_intent.succeeded webhook whose stored reference matched the payment. After confirming test mode, we retrieved each PaymentIntent by its exact ID with the latest charge, transfer and application fee expanded. Two independent reads gave the following results. Both intents matched the requested amount, currency, lease, payer and landlord metadata.

| Local evidence | Stripe test-mode observation | Disposition |
|---|---|---|
| One successful initial payment with activation | succeeded, full gross received, matching transfer and application fee, no observed refund, reversal or dispute | Amount corroborated. Exact success event time remains unverified. |
| One successful initial payment with activation | requires_payment_method, zero received, no payment method, latest charge, transfer or collected fee | Exclude the relationship and its payments from verified history pending investigation. Do not infer a tenant default or initiate a replacement charge. |

Stripe returned HTTP 404 for both stored event IDs. The original event contents and why the inconsistent row was activated remain unknown. The evidence describes one historical local discrepancy. It does not establish a defect in the current webhook handler. There was no non-seeded Informal payment available for a provider comparison. The earlier synthetic replay checks remain separate.

### Original investigation plan

1. In a restricted local session, match the two Official initial payments to their processed webhook references and activation entries. Recheck test mode and identify the zero-received intent. Keep provider IDs and personal details out of shared notes.
2. Trace the source of the local success, including any simulation or manual action, and check for a different successful intent for the same obligation before deciding whether a data correction is needed.
3. Reproduce the mismatch on a disposable database. Verify that a success notification for an unpaid intent cannot activate the lease or contribute to verified history, including after replay. Check both contract paths and a genuine success.
4. Record the outcome, repeat the comparison and finish the outstanding Informal and disputed-payment checks before enabling 2.02.5.

## Local fixture cleanup

18 December 2026. The owner identified the zero-received case as a failed test and requested its removal. Stripe test mode was rechecked immediately before cleanup. A dry run rolled back successfully. A single guarded transaction in local trustrent_db then removed exactly one test application, lease, payment and webhook plus nine application history entries, six lease history entries, two signatures and ten notifications. The listing is vacant and still private. No account, property, seed fixture or Stripe object was removed.

The same tenant had a separate successful test. The payment, webhook, lease, application and property for that case were compared before and after the transaction and were unchanged. A subsequent read found one non-seeded initial payment with a matching processed webhook and activation, plus the five expected demo payments. This resolves the local contamination. It does not establish how the original test generated the mismatch.

The full QA run is deferred until the delivery stages are complete. Add isolated scenarios for an unpaid intent with a simulated success callback, a genuine success with replay, a failed retry followed by recovery, and a shared tenant with independent leases. Run both contract choices and check the property, activation, balance and factual history before and after each case. Use disposable fixtures and verify cleanup by case ID.

## Provider and sharing checks

18 December 2026. Paused after cleanup. No additional checkout, refund, simulated webhook or customer history was created. Full QA remains deferred.

### 2.02.4 · Reconciliation

- The retained successful payment points to the same test Connect account cached by QA. On a read-only check, Stripe test mode reported charges_enabled and payouts_enabled both false with requirements.past_due. This is the account's current test state. The earlier confirmed transfer remains recorded. Three other test destinations reported enabled capabilities. No destination was changed or chosen for a new run.
- StripeTestModeTests explicitly sets the first lease to Informal. The second fixture inherits the same default from Lease. Give the second fixture an explicit Official path and check both paths, including an unpaid intent with a simulated success callback. Retain the dispute and recovery coverage. Before publishing evidence, verify the destination and reconcile a management-only payment in test mode.
- The older workspace check verify-payments.sql still estimates missing billing periods from creation dates. Do not rely on that estimate for history. Align it with RentSchedule before repeating reconciliation. Keep ambiguous periods unknown.

### 2.02.5 · Audience decision

The web application payload in PropertyApplication/index.jsx and the mobile payload in services/workflowService.js both set ShareProfile to true. SubmitApplicationDto accepts the flag, but ApplicationService sets it to true regardless of input. The mobile notice refers to sharing a profile. No separate applicant choice for payment history is recorded. Do not interpret existing profile flags as permission to disclose rental history. This is a design gap before release. No current disclosure of the new history was observed.

The [approved scope](TrustProfiles.md) uses private profiles and a separate, optional reciprocal exchange per application. Show each party their exact summary before sharing. Require both grants before either party can see the other profile. End access on withdrawal, rejection or closure. Never expose raw payments, counterparties, addresses or another person's share. Test opt-out and revocation, stale or purged applications, co-applicant independence and direct API requests. Do not change trust scores.

### Mobile application parity

ApplicationScreen calls submitApplication without a tenant NIF and workflowService omits TenantNif. ApplicationService rejects a missing NIF before saving. This is a source-level mismatch. Verify missing, invalid and valid submissions on mobile when updating the application flow. No live application was submitted.
