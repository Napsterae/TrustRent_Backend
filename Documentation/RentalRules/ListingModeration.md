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

Separate follow-up work covers third-party disputes over ownership, impersonation, lawful requests and account restrictions. The landlord review note is for one listing and is not a public complaint channel.
