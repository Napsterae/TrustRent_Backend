# 2.02 · Rental history source review

Status on 18 December 2026 · initial inventory. No history is published and no payment or incident is included in the score.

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
