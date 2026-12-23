# Finance and future invoicing

## Release and checks

Apply the Leasing migrations through `20261223001646_ChargeProcessorCost` before serving the API. Apply Catalog through `20261223000532_PublicPriceHistory` for the listing changes in the same release. Keep the existing document encryption keys and scanner available. Validate with synthetic leases using `dotnet test TrustRent.Tests --filter "FullyQualifiedName~FinanceLedgerTests|FullyQualifiedName~RepairPartnersTests|FullyQualifiedName~MonthlyRentCollectionTests"`.

- Check the landlord and each tenant separately. Statements use Lisbon calendar dates. Cash receipts, deposits, repair credits, management advances, fees, projected rent and private expenses remain distinct. The estimate excludes deposits and unverified movements. Reconcile back to each original payment and refund. A failed or disputed row needs review.
- A manual expense and its scanned PDF belong to the author. External rent reports share the description with the other party. They never create provider receipts, cancel collections or settle arrears. An active lease report needs review before collection. After closure only the counterparty may confirm and only if there is no conflicting platform payment. Test a split lease, a completed notice and an existing receipt.
- A partner confirms the tenant's payment of the approved invoice outside WeKaza. A €90 credit on a €900 share can reduce a future automatic collection to €810. The receipt shows both components. The minimum cash amount is the higher of €0.50 and the remaining fee. Unused credit rolls forward for that payer and lease. Pending and unreconciled amounts stay reserved. Failed attempts release the reservation once resolved. Held rent paid voluntarily keeps the explicitly authorized cash amount. Any outstanding credit at exit still requires external settlement.
- In **Pagamentos** use a staff account with `payments.read`. Compare the annual and quarterly exports with independent Stripe data. Cost is populated on charge reconciliation only when an expanded EUR balance transaction matches the charge. Test a replay and missing data. The margin stays unknown when a charge cost is missing. This view does not reconcile bank payouts, other operating expenses or tax filings.

The daily Hangfire job `finance-review` emits a structured warning at 08:00 UTC when reconciliation flags, disputed amounts, stale payment attempts, open external reports, activation reviews or stale activation refunds remain. The stale threshold is 48 hours. Configure log routing and an owner in each environment. The job reports aggregate counts only and makes no payment decisions.

## Issuer integration boundary

`GET /api/admin/finance/overview?year=YYYY` returns the calculated review rows. **Rascunhos JSON** exports a version 1 envelope with period and drafts. The projection is read-only. Running it repeatedly does not issue, send or store a fiscal document.

| Field | Intended use |
|---|---|
| key | Stable idempotency key derived from the exact payment or refund ID. Keep it across retries and reporting periods. |
| kind | invoice for a confirmed positive service fee, credit_note for a confirmed fee reversal tied to an original charge |
| paymentId, leaseId | Resolve the account and accepted terms on the server. No customer PDF or tax identity is exported here. |
| amountCents, currency | Positive magnitude in EUR cents. The document kind gives the direction. No tax rate is inferred. |
| movementDate | Local date of the underlying movement. The certified issuer controls the issue date and fiscal numbering. |
| originalKey | Invoice key required for a credit note. A prior-year source remains linkable. |

A partial cash return with zero fee reversal creates no fee credit. An unmatched reversal or disputed source stays in review. Advances and their returns remain separate pending accounting classification. Missing cost data affects margin independently of the fee.

## When a provider is selected

1. Confirm with accounting which services and advances are billable, the tax treatment, required customer data and reporting scope including DAC7. Record the approved mapping and effective date.
2. Build the adapter on the server. Re-read and validate each source under authorization. Never trust an uploaded copy of the JSON. Persist a unique key, immutable authorized payload, provider ID, state, number and document reference. Reconcile an unknown outcome before retrying. Require the issued original for a credit note.
3. Exercise duplicate events, concurrent submissions, issuer downtime, a success with a lost response, cross-year credits, revisions, access control and downloads in the provider sandbox. Reconcile totals with accounting before enabling issuance. Keep the integration disabled until that point.
