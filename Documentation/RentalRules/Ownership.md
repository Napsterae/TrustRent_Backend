# Ownership and document intake

## 3.04A · Matching an identity

Apply Catalog migration 20261220214858_OwnershipEvidence before the API update. Automatic legacy matches without a human reviewer return to Unverified. Existing manual approvals remain in place until the property evidence or address changes. Rollback cannot recover prior automatic approvals. Run synthetic tests before any hosted upgrade.

Authenticated extraction of the tax record or land register requests all visible holders, shares and rights. A four-hour Data Protection receipt binds the extraction to the uploader and document identifiers. No raw holder list in JSON, logs or public profiles. Do not persist the receipt on device. A document read is an AI suggestion. Compare a verified profile with the corresponding holder using a valid NIF and compatible name. Other parties' details are not copied into property fields. The count is provisional. Ambiguous results require confirmation. IdentityMatched does not confer authority, unlock a verified badge, establish beneficial ownership or replace consent.

The admin approval remains separate. Confirm evidence with the appropriate source in a restricted workflow. Do not rely on an AI output, a typed name or a checkbox as proof of representation. Current tests use fictitious documents. Validate the AI processor, retention, privacy notice and alternative identification path before using real third-party records.

## 3.04B · Optional document import

Web and mobile accept up to eight files per selection, one document per file, with a 25 MB file limit. Files are read individually while the editor remains available. Suggestions require an explicit action to apply, and failed reads can be retried individually. Check address and unit before applying each result. A new read can replace fields from an earlier one. Stored property fields populate subsequent edits. Changing an identifying field clears the previous match.

The automatic path recognises a tax record, land register, energy certificate, use licence or power of attorney. An indication of authority to let or collect is for review only. No power of attorney is approved or archived by this interface. The input file does not fulfil separate certificate delivery or formal evidence requirements. Rehearse camera images, incomplete documents, unsupported files and corrections on both platforms with the approved provider before enabling real data.

## 3.04D · Progressive setup

Apply Catalog 20261220215829_OwnershipReadSource and Leasing 20261220215813_ProgressiveSetup before the API and clients. Rollback loses the new policy and reminder history. Test both a fresh installation and an upgrade with existing policy values. A scheduler must run daily maintenance. No hosted migration or settings change was made during development.

- The default payout check is at management activation. The existing paid, credit and zero-price paths must pass the owner, charges and payouts check. A property account is tried first and then the owner's default. Existing collection checks continue. Backoffice can also require the check for publication, including moderation approval. Saving a private draft remains possible.
- In the rent billing settings, each housing regime can leave additional ownership checks off (default), require them at activation or also at publication. Existing energy, usage, declaration and tenant delivery checks stay in place. A fresh human decision prevails. Otherwise choose a tax record, land register, either or mandatory human review. Expiry is an internal review interval, default 180 days. A model's own confidence estimate is advisory. Zero disables the threshold. A positive threshold requires review when a score is missing or too low. This setting never grants legal authority.
- Settings take effect at the next applicable gate, including pending activations. Review pending cases before tightening policy. Accepted prices and signed documents are unchanged. Only the current read is used for automatic matching. A new read or edited identifying data may require new review.
- Incomplete setup reminders go only to the manager awaiting activation without an initiated payment. The default interval is seven days, configurable from zero (off) to 90 days. The job reserves a reminder before sending. A delivery failure waits until the next interval. No reminder sends a payment request to a tenant.
