# Listing moderation and republication

## 3.05 · Decision of 20 December 2026

A human rejection keeps the listing private until Backoffice explicitly approves a current publication request. Correcting an automatic text flag can release it on the next valid publication attempt. A later text flag cannot replace a human rejection.

| Owner action | Automatic flag only | Human rejection |
|---|---|---|
| Save privately | Remains private and withdraws a queued request. A clean edit clears the flag. | Remains rejected and private. The owner can edit and withdraw a queued request. |
| Ask to publish clean text | Normal publication checks apply. | Enters the review queue with the new declaration. |
| Ask to publish flagged text | Stays private for review. | Stays private with the human decision preserved. |
| Explain a false positive or appeal | Include a message with the publication request. | Include corrections or a message with the publication request. |

## Operations

1. The dashboard points the manager to the editor. The owner can read the automatic text warning or the notice explicitly written for them. Internal reasons from earlier decisions are private. The publication form accepts an optional note of up to 1,000 characters. Do not request identity documents, payment details or third-party evidence in a note.
2. In Backoffice open listing moderation. Review the current property details and declaration and check any owner message. Every rejection requires a reason visible to the owner. Approval of a flagged or rejected listing requires a reason for the audit. A rejected listing cannot be reset to pending to bypass approval.
3. Refresh before deciding when an edit or another moderator has changed the version. Approval checks the decision version, declaration reference, availability, account status, policy, documents and required authorisations. Blocked properties must be unblocked separately. Search, detail and application intake exclude flagged and rejected listings even if the visibility bit is stale. Existing participants retain their own access without the owner message.
4. The current review message is cleared after a decision or private edit. The audit records the previous state, review time, declaration, action, actor and decision reason. A review note is not a permanent evidence archive.

## Deployment and verification

Apply Catalog migration 20261220230819_ListingReapproval before deploying the updated API and clients together. Existing flagged or rejected listings become private. Legacy cases require a fresh publication request to join the queue. Do not infer consent to publish from an old declaration. Downgrading loses review metadata and cannot restore prior visibility. An outdated moderator client may receive a conflict or missing-notice error.

Test both lease modes and both editors. Check drafts without declarations, platform terms changes, automatic correction, rejection followed by flagged and clean edits, withdrawn requests, stale decisions, missing reasons, restricted accounts, ownership checks, blocked properties, expiring energy data and an active tenant. Rehearse the full production workflow in 3.07.

## Private complaints and lawful requests

Apply Admin migration 20261220232138_PrivateListingReports and Identity migration 20261220232713_SuspensionNotice before enabling these clients. Check Hangfire cleanup and transactional email in the target environment.

1. Open a public listing on the web or mobile. A signed-in reporter can send a short description of impersonation, disputed authority or discrimination. A guest first verifies their mailbox. The code is specific to the listing and email, expires in ten minutes, allows five attempts and can be replaced after a minute. A new code replaces the old one for that mailbox. Hangfire removes expired challenges every fifteen minutes. There is also an IP limit of twelve requests per ten minutes.
2. The support queue receives a high-priority case with a property reference. Neither the general reports API nor the agent integration has access. Mailbox verification only demonstrates access to email. No report changes visibility, ownership, applications, ratings, payment or rental state.
3. Assign the case. Staff with property access can inspect the listing. Check current evidence and authority through the restricted property review tools. Use an internal note for a short account of the facts checked, references to evidence, decision and follow-up date. Avoid copies of documents in tickets. Never disclose the reporter to the landlord. Escalate credible immediate risks to a moderator for a separate, reasoned block. A rejection and a block have independent release conditions.
4. Internal notes are selected by default on listing cases. External responses to verified guests are sent by email. Contact is encrypted and excluded from ticket JSON. Signed-in reporters can read and reply via the dashboard even after removal of the listing. Only share the outcome relevant to that person. Check email delivery before retrying after uncertain errors. Sending and writing the message are separate operations.
5. For a claimed official request, retain the reference and route it privately to authorised legal staff. Independently verify the authority, provenance, scope, deadline, preservation needs and permitted disclosure before taking action. Avoid uploading requests to diagnostics or putting protected material in user notices. Document approval and the minimum action taken. No automated disclosure or removal. Confirm evidence retention, legal holds and escalation contacts with counsel before launch.
6. Both Backoffice suspension forms label the reason as visible to the affected account. Keep it factual, without reporter details. Older internal reasons stay private. The affected user can request review from the dashboard. Review current evidence and record any reversal in Backoffice. A suspension pauses new business and keeps existing rental support available. Recheck restrictions and other blocks before republication.

Release checks include a second signed-in user attempting access, guest replay and expiry, resending after a delivery failure, private notes, external replies, suspended user appeals, authority disputes, and a lawful request drill using fictional records. Verify retention and deletion of resolved support cases separately from short-lived codes.
