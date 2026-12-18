-- Aggregate source inventory for 2.02. Compatible with pre-reconciliation schemas.
-- Counts indicate records to investigate. They never represent a person's reliability.
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;

WITH required(table_name, column_name) AS (
    VALUES ('Leases', 'ManagementEndedAt'), ('Payments', 'RefundedAmount'),
           ('Payments', 'RequiresReconciliation'), ('Payments', 'DisputeStatus'),
           ('Payments', 'DisputedAmount'), ('LeaseDisputes', 'HoldFrom')
)
SELECT table_name, column_name AS missing_column
FROM required r
WHERE NOT EXISTS (
    SELECT 1 FROM information_schema.columns c
    WHERE c.table_schema = 'leasing' AND c.table_name = r.table_name AND c.column_name = r.column_name
)
ORDER BY 1, 2;

WITH activated AS (
    SELECT DISTINCT "LeaseId" FROM leasing."LeaseHistories" WHERE "Action" = 'LeaseActivatedAfterPayment'
)
SELECT l."ContractType" AS contract_type, count(*) AS leases,
       count(a."LeaseId") AS activation_events_present,
       count(*) FILTER (WHERE l."Status" IN ('Active','Expired','TerminatedEarly')
                        AND a."LeaseId" IS NULL) AS missing_activation_evidence
FROM leasing."Leases" l LEFT JOIN activated a ON a."LeaseId" = l."Id"
GROUP BY 1 ORDER BY 1;

WITH receipts AS (
    SELECT p.*, l."TenantId" AS principal, l."CoTenantId" AS other_payer,
           substring(p."IdempotencyKey" FROM '_([0-9]{4}-(?:0[1-9]|1[0-2]))(?:_|$)') AS period,
           count(*) OVER (PARTITION BY p."StripePaymentIntentId") AS copies
    FROM leasing."Payments" p
    LEFT JOIN leasing."Leases" l ON l."Id" = p."LeaseId"
    WHERE p."Type" IN ('InitialPayment','MonthlyRent') AND p."Status" = 'Succeeded'
), grouped AS (
    SELECT *, count(*) OVER (PARTITION BY "LeaseId", "TenantId", "Type",
        CASE WHEN "Type" = 'MonthlyRent' THEN period END) AS receipts_for_share
    FROM receipts
)
SELECT "Type" AS kind, count(*) AS recorded_successes,
       count(*) FILTER (WHERE "PaidAt" IS NULL) AS missing_paid_at,
       count(*) FILTER (WHERE coalesce(trim("StripePaymentIntentId"), '') = '') AS missing_intent,
       count(*) FILTER (WHERE copies > 1 AND coalesce(trim("StripePaymentIntentId"), '') <> '') AS repeated_intent_rows,
       count(*) FILTER (WHERE principal IS NULL OR "TenantId" IS NULL OR
           ("TenantId" <> principal AND "TenantId" IS DISTINCT FROM other_payer)) AS unattributed,
       count(*) FILTER (WHERE "Type" = 'MonthlyRent' AND period IS NULL) AS unknown_period,
       count(*) FILTER (WHERE receipts_for_share > 1 AND ("Type" = 'InitialPayment' OR period IS NOT NULL)) AS overlapping_rows
FROM grouped GROUP BY 1 ORDER BY 1;

ROLLBACK;
