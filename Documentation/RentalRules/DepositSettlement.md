# Deposit settlement · 2.05

## Release and scope

Apply Leasing migration 20261220011203_DepositSettlements before updating the API, web, mobile and Backoffice. A rollback must preserve accepted versions, attempts and reconciliation timestamps. Old clients cannot submit a stale authorization for a revised settlement. Existing refunds are never resubmitted by this migration.

The user dashboard lists ended rentals separately for each role even after the property has been released. Only the landlord and named tenants can see the settlement. The opening amount comes from the original paid deposit. An ambiguous charge, incorrect payer or owner, inconsistent capture, previous reversal or unresolved provider dispute blocks new money movement. The main tenant paid the original charge. Co-tenant acceptance never changes the refund destination.

## Workflow

1. An ended rental can have a landlord inspection record with zero or more itemised deductions. Record what was inspected, the amount per item and a reference to each supporting document shared with tenants. Keep the originals. The current service stores statements and references only. File uploads require a private case archive under [the storage inventory](DocumentStorage.md).
2. A replacement proposal supersedes the earlier one. A positive deduction needs a separate acceptance of that version by every named tenant. Nobody can accept by silence. Disagree through the deposit issue flow. An open issue blocks the entire refund and pauses the applicable handover timer. Only the reporter can close their issue. All holds must clear. Revising a proposal is possible during a dispute and does not resolve it.
3. Full return without deductions needs explicit landlord authorization. A partial return needs all acceptances and the same separate authorization. After all tenants accept retaining the whole deposit, the landlord must explicitly confirm retention. This creates no payment. Handover, proposal acceptance, dispute closure and reconciliation never authorize transfers.
4. The status shows opening amount, proposed refund, paid amount, remaining balance, decisions and transfer attempts. A pending transfer is never counted as returned. Case history links lifecycle actions, issues, proposals and authorizations within the lease.
5. The backend reserves the exact amount before contacting Stripe. Each attempt has its own idempotency key and unique local reservation. A second request with a stale lifecycle version or stale retry identifier fails. Only one successful refund is supported. A prior partial refund without an agreed allocation needs support review.

## Operational recovery

Open the deposit attempt in Backoffice and follow the link to the original collection. With the Stripe viewing permission, reconcile the original charge. This reads the latest charge, transfer, disputes and refunds. A pending, missing, mismatched or uncertain response stays blocked. Never mark the original paid again or remove a failed attempt manually.

Only a matching failed or cancelled refund with the local attempt identifier and consistent zero returned funds releases the reservation. The failed record, provider refund ID and verification timestamp remain in history. A new authorization from the landlord is required. The same guard against open disputes applies on retry.

## Verification

Automated cases cover active rentals, invalid source data, revision replacement, missing co-tenant acceptance, stale versions, complete retention, disputes, full and partial returns, a confirmed failed attempt, explicit retry, duplicate prevention, access controls and client confirmation. Rehearse provider failures, concurrent callbacks and end-to-end flows with QA before release. Local provider responses are simulated.
