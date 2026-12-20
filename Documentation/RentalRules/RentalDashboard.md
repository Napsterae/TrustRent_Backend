# Rental dashboard · 2.07

GET /api/leases/dashboard/{role} reads the authenticated user's pending and active rentals. The accepted roles are landlord and tenant. A role selects the user's own relationships. A co-tenant can see the shared rental and their own rent share. A guarantor does not gain access through a guarantee. There is no public view or offline cache of this response. The existing ended-rentals panel provides the handover, deposit settlement, disputes and authorized returns after the term ends.

Both clients display the next actor and link to the application until the rental becomes active. After activation they open property management or the tenant's rented property. Dates use the rental calendar. A mutual exit displays the last included day. A regular collection date is a forecast that excludes initial and advance rents and dates blocked by a hold. Changes to the rental can change the forecast.

## Checks before rollout

- Compare both roles on generated contracts and management without a generated contract. Switch roles and accounts. Check access denial, co-tenants, invitation-only guarantors, counterproposals, certificate replacement and confirmation by every tenant. A dashboard read must never lock a file, count as an acknowledgement or authorize activation.
- Check landlord activation estimates against available replacement credits. Reserved credits must be counted only once. The monthly fee shown is the configured standard price before discount. Compare available discounts against the payment ledger. No fee information goes to a tenant.
- Compare rent due against the same ledger as arrears. Include settled, failed, unassigned, split, in-flight, held and reversed payments. Never label uncertain amounts paid or late. The initial payment belongs to the principal tenant and includes advance rent and deposit. The active deposit figure is the confirmed opening amount. After termination use the settlement panel for outstanding and returned amounts.
- Check renewal responses and dates by role, delivery of changes in rent, disputed notices, temporary extensions, mutual exits and support review. The dashboard is informational. Opening a card must never change a notice, sign an agreement or release money.
- Verify web and native navigation, narrow layouts, pull-to-refresh, errors and retries. Hosted provider, staging comparison, native device and end-to-end testing remain rollout checks.
