# Mutual exit and exceptional cases · 2.06

## Preview

The rent billing tab in Backoffice selects one rule. Editing requires settings permission, a reason and the current revision. Leasing migration 20261220012550_MutualExitBillingPolicy defaults to Prorate. Both clients use POST /api/leases/{id}/mutual-exit/preview to read the server rule and the rental ledger. Only the landlord and named tenants of the active rental can see this preview. It creates no proposal and authorizes no transaction.

- Prorate includes the departure day and uses actual days between consecutive monthly anniversaries of the original start. Round once to cents. A 31 January start in a leap year has a second period from 29 February through 30 March. At €930, leaving on 14 March uses 15 of 31 days and costs €450.
- AgreedAmount accepts a specified final rent from zero through the period rent, in cents. A missing value is distinct from an explicitly agreed zero. It does not allow extra fees, damages or a new rent increase.
- PaidPeriodEnd requires the last day of an entirely paid period, including an allocated prepaid month. An unpaid month, a partial payment and an arbitrary earlier date fail the check.

Use the charge's stored rent allocation. Separate the last period paid, last period outstanding, excess paid for the last period, later collections and unused prepaid months. Exclude the deposit and platform discounts. Mismatched charges, unresolved transfers, ambiguous billing periods and refunds require reconciliation. A preview never changes a payment history or claims a receipt.

## Agreement and settlement

Apply Leasing migration 20261220131448_MutualExitAgreements. GET /api/leases/{id}/mutual-exit provides the current proposal, actor permissions, closed proposal history and applicable returns. POST to the same route with Propose and the preview hash, then Accept, Decline or Withdraw with the current version and document hash. The proposer must also accept. Once an envelope is issued use Documenso refusal or expiry and refresh the status. Pin and Sign open a sequential signing session. Only verified provider evidence completes the agreement. A stale signed agreement requires review.

The landlord and each named tenant participate. Notify the guarantor of agreement without asking for a signature, expanding liability or initiating a collection. The last occupied day is inclusive. The next daily boundary ends management of rent collections and starts the ordinary handover workflow. It does not confirm vacancy. Apply the agreed final rent to the final period only. Preserve previous arrears and earned activation discounts. Do not convert unused service discounts into cash.

Each POST to the refund subroute needs explicit confirmation by the landlord and references one original payment, agreed amount and current version. Return unused rent to its original payer without offsetting arrears. An unresolved provider result blocks a second attempt. Reconcile separate deposit and rent refunds on the same initial charge before authorizing another movement. Keep deposit, release and review eligibility checks independent. The return action uses the same eligibility checks as the authorization endpoint. During signing or support review, ordinary monthly returns are blocked. After agreement, the ordinary refund route remains available for identifiable earlier periods outside the settlement. The final and later periods stay protected.

### Validation checklist

Capture the exact approved policy revision, term end, full breakdown, participant identities and payment state in the agreement. A policy edit must not rewrite a proposal. A change to underlying facts must prevent accepting a stale version. Use a separate Documenso agreement for generated leases. Keep the original signed file and evidence intact. Management-only rentals require explicit acceptance by each party. Refusal, withdrawal and silence leave the existing lease and independent notice options intact.

## Exceptional cases for support

These are operational routes for individual review. A report, platform status, document upload or elapsed support deadline alone never establishes who has possession. Never disclose another participant's documents to someone claiming to represent them. Use a restricted case and record the actor, role, dates, evidence references, pending deadlines and any payment hold. Escalate unresolved authority or legal effects to Portuguese counsel before changing records.

| Situation | Route and record | Do not automate |
|---|---|---|
| Death or succession | Open a restricted support case. Verify authority and which party and lease are affected before changing contact or payment instructions. Record the reviewed succession outcome. | No automatic transfer of access, deposit or obligations. |
| Replacement occupant | Establish whether the request concerns a new rental or a change to an existing agreement. Use the normal application, document and activation flow for a new rental after release. Refer a requested substitution for agreement review. | Never overwrite participants or their previous scores and payments. |
| Landlord or family housing need | Use the existing housing-need notice route, retain the delivery record and refer eligibility and outstanding compensation issues for individual review. | Never turn a unilateral request into mutual consent. |
| Works or demolition | Record the notice, stated grounds, relevant dates, supporting document references and any proposed arrangements. Escalate to counsel for review of authority, deadlines and terms. | No automatic vacancy, relisting or transfer of money. |
| Court or enforcement proceedings | Restrict access. Record the case reference, issuing body, scope, effective date and authorized reviewer. Preserve potentially relevant records and check any existing hold before a change. | No automated interpretation of a ruling or removal of an occupant. |

Route disputed deductions to [deposit settlement](DepositSettlement.md). Review eligibility remains subject to the existing handover, dispute and duplicate-review safeguards. Opening a support case alone must not penalize a tenant or landlord.
