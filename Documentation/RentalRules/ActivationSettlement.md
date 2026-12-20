# Activation credit and refund policy

20 December 2026 · Local implementation. Hosted deployment and provider QA are deferred.

## Configuration

Backoffice → Settings → Rendas e entrega → Ativação sem acordo concluído. A settings editor chooses separate actions and deadlines for a cancellation by the landlord and by another participant. Both default to automatic credit for 30 calendar days. Edits require a reason and the current revision. The API captures both policies when the rental process starts. The landlord sees the terms and applicable credit in the versioned offer and emailed acceptance. Previous leases have no new settlement policy. Do not assign new terms to them silently.

| Setting | At eligible cancellation | No replacement activation by expiry |
|---|---|---|
| Credit | Keep credit for the same landlord and property. The landlord can request an earlier refund while it remains available. | Queue a refund. |
| Ask | Ask the landlord to choose credit or request a refund. An unanswered choice blocks a new paid checkout. | Queue a refund, including unanswered choices. |
| Refund | Queue the refund automatically. | No waiting period. |

The window can be 1–90 calendar days in Lisbon time. The clock starts on cancellation. A reservation, accepted offer or open checkout does not consume credit. Successful replacement activation does. A day-29 activation stays funded through day 30 even if signatures are pending. A later eligible cancellation releases the old portion on its original deadline. Already expired portions go to refund. The new cancellation policy applies to the actual new payment and any remaining unexpired credit. An expired credit cannot be revived by starting another process.

## Financial treatment

- The gross price determines normal monthly discounts. Credit reduces the activation amount due. A fully funded activation needs no new Stripe payment. An extra payment only covers the difference. A cheaper replacement triggers a refund of the surplus to the original payment method.
- Each portion retains its original lease and payment source. The quote binds credit versions and amounts. Reservation and application use optimistic concurrency. Each successful charge can be split into several tracked portions. Their total must reconcile to the amount originally paid.
- Application selection alone does not collect money. A cancellation before payment releases any reservation. A confirmed rental or one awaiting initial rent payment must follow its own workflow. Incomplete or ambiguous signing sessions need closure or verification before cancellation. Tenant nonpayment does not create an activation refund. Statutory withdrawal and settlement review remain separate.
- The five-minute Hangfire job `activation-credit-refunds` processes explicit refund requests and expired balances. It closes unpaid replacement checkouts before returning funds. A payment already in progress or other inconsistent evidence requires reconciliation. An expired accepted quote cannot silently be charged at a higher price.
- Before a refund, verify the original charge, amount, currency, metadata and previous refunds. The provider request has a per-portion idempotency key and reconciliation metadata. Confirm success only on Stripe confirmation. The landlord sees pending and confirmed states separately. Consult the Backoffice lease detail for the original deadline, amount, current state and refund reference. A review state requires manual investigation. Check Stripe before any manual action. A declaration of withdrawal, dispute or mismatched charge must not create another refund.
- Provider references include [refund creation](https://docs.stripe.com/api/refunds/create), [refund lifecycle](https://docs.stripe.com/refunds) and [idempotency](https://docs.stripe.com/api/idempotent_requests).

## Release checklist

1. Apply Leasing migrations `20261220001516_ActivationSettlement` and `20261220002413_LandlordActivationPolicy` in order. Check backoffice permissions and both default values.
2. Run provider test mode against a disposable environment. Verify full credit, top-ups, partial refunds, repeated callbacks, insufficient balance, stale checkout cancellation, disputed charges, interrupted refund responses and concurrent choices. Simulate a lost response after Stripe has already returned money. Reconcile both the platform and Stripe balances.
3. Exercise both rental modes, both cancellation actors, shorter terms, the deadline with a daylight-saving transition and a replacement cancelled twice. Verify the app, Backoffice and notifications. Review cancellation and withdrawal wording with Portuguese counsel before launch.
