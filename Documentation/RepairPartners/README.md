# Professional portal pilot

The partner directory is optional. Existing tickets still work without invitations. Repairs use active managed leases and a single professional account and service base per partner. Legal requests also support expired and early-terminated rentals.

## Rollout

- Apply the Leasing migrations `20261222193336_RepairPartners`, `20261222223651_PartnerPortal`, `20261222230159_LawyerDirectory`, `20261223000536_PartnerContinuityAndFinance` and `20261223001646_ChargeProcessorCost` before serving the new API. Coordinate the API, frontend and backoffice releases. The native app uses the HTTPS ticket link supplied by the detail API. The web session may require a separate sign-in.
- Set `Frontend:BaseUrl` or `App:FrontendBaseUrl` to the environment's HTTPS web origin for email and app links. The existing email sender delivers individual notifications after database commits. Delivery is best effort. A failure is logged and the request remains visible in the portal.
- Keep the existing data encryption keys available for tax numbers and PDFs. Configure the existing ClamAV service with `Documents:ScannerHost` and `Documents:ScannerPort` (default 3310). A scanner outage blocks uploads. The maximum is 5 MiB per PDF. Retain the document headers and multipart request limit through the gateway.
- Photo previews use the configured Cloudinary account and ticket folder. The API checks the active invitation for each preview and sends a resized WebP. Other image origins are unsupported. Revocation prevents new requests and cannot recall previously viewed content.
- Staff need `tickets.maintenance.read` to see applications including the tax number and `tickets.maintenance.intervene` for decisions. Review the staff assignments before rollout. Suspension also blocks ongoing work until reactivation.

## Portal and communications

The footer links to `/parceiros`. Sign-in uses the normal OTP account. Each professional has a single approved identity and uses the account email for notifications. The business phone is a separate contact, independent of personal phone verification. Review identity changes with staff. Approved professionals can manage their logo, website, phone, location, services and conditions.

Seed the communications catalog for six editable templates in the `partners` group. Test individual email delivery and in-app navigation with a logged-out browser. The URL must return to the same invitation after OTP. An invitation link conveys no authority on its own. A counterproposal replaces the previous suggestion. Both participants receive the agreed time and the landlord receives the confirmation. Rescheduling keeps the agreed time in place until the other person accepts the new one.

## Private legal support

`Partners:LegalEnabled` is enabled in the base configuration. Apply Leasing migration `20261223000536_PartnerContinuityAndFinance` before using the workspace. Set `Partners__LegalEnabled=false` to disable legal enrolment and request access. Before a public rollout, review the directory, conflicts, third-party data, access duration and document retention with Portuguese counsel. No paid placement or automatic matching is used.

1. Register a professional under **Portal de parceiros → Advocacia**. The professional chooses whether to publish a profile, including professional email and phone. In **Avarias e parceiros → Parceiros e advogados**, staff verify their identity, email and current Ordem dos Advogados registration before approval. The checkbox records staff confirmation. No registry lookup runs automatically. Existing profiles need explicit publication consent. A lawyer can hide a listing without losing access to current requests.
2. The landlord or principal tenant selects **Apoio jurídico privado** in an active managed rental or under **Arrendamentos terminados** after expiry or early termination. Search by name, firm, registration or municipality, or filter by topic and district. The API checks the current listing revision and topic, excludes lease participants and hides lawyers who pause intake. Pausing preserves current requests. The shared ticket conversation never contains the private request.
3. Before conflict clearance, only party names and roles are available to the lawyer. After clearance, the requester separately authorizes sharing their brief, email, rent and lease dates. Full signed contract and rent payment history are independent opt-ins. The contract contains personal data and is downloadable. Payment history is limited to initial and monthly rent records registered in WeKaza.
4. After release, only the requester and selected lawyer can open **Mensagens, consultas e documentos**. Message content and PDF attachments are encrypted at rest. Each case accepts up to 30 scanned PDFs of 5 MiB each. Check that forwarding a file link to another account, or referencing a different request, cannot grant access. Notification messages contain no case content.
5. Either participant can propose or change an appointment. Only the other person can confirm the latest offer. A confirmed time stays in place until the replacement is accepted. The lawyer can update progress and quote a total for the described work. The requester must explicitly accept the exact proposal. Payment is arranged with the lawyer outside WeKaza.
6. Access initially lasts 30 days from invitation. During the final seven days of a shared request, the requester can explicitly extend the same scope by 30 days. Either side may close earlier. Verify loss of server access on closure, expiry, suspension and end of management. An ended rental requires a fresh invitation, conflict check and authorization. Existing grants and files never carry over. Previously downloaded files cannot be recalled. Access events and decisions are recorded. Expiry is separate from data deletion.

## Acceptance checks

1. Submit two applications with different base points via `/parceiros`. Request a correction and approve the revised application in **Avarias e parceiros → Parceiros e advogados**. Confirm that only approved partners appear, including distant partners.
2. As tenant, suggest a professional on a ticket. As landlord, review the shared description and explicitly select photos. Invite both partners. One batch accepts up to ten partners. Each partner has one invitation per ticket.
3. Check both partner inboxes with separate accounts. Each sees only the approved brief, photos and its own documents. Upload different quotes, request one revision and confirm the landlord can choose the higher quote. Verify the superseded quote cannot win and the other partner loses access.
4. Test partner and tenant time proposals on separate tickets, with and without contact sharing. Check that the person who proposed a time cannot accept it, and that a superseded time cannot be accepted. With consent, check that only the chosen partner sees the tenant email and intervention address. Confirm as tenant or have the partner report completion and the landlord verify it.
5. Submit an invoice within the approved total. Upload proof of direct payment as landlord and confirm receipt as partner. This path creates an expense on the landlord statement. Payment to the supplier is external.
6. On another ticket, offer the exact invoice to the tenant. Check withdrawal and refusal before accepting. A replaced invoice or stale decision must fail. After acceptance only the tenant can send proof. Only the partner can acknowledge receipt. The verified invoice creates one repair credit for the paying tenant. Check the [finance runbook](../Finance/README.md) for collection limits.
7. Mark a missed appointment after its start time. A replacement needs new agreement. Open a problem with a reason, check that work and contact sharing pause, then have the reporter record the resolution. Before completion is confirmed, the landlord can cancel the award and invite another partner. The cancelled professional loses access. Reinviting a previously unselected partner requires a fresh quote.
8. Check the partner's warranty date and the feedback after payment. Each principal participant may score a settled job once. The directory shows aggregate scores. The partner sees their own invitation, quotation, award, completion and missed-visit counts.
9. The hourly Hangfire job `repair-reminders` claims up to 100 requests waiting at least 48 hours. It sends a best-effort reminder to the person expected to act once per unchanged state. Check that running twice does not notify twice. A reminder never approves work or moves money.

## Directory QA

The browser regression in `TrustRent_QA/tests/mobile-web/lawyer-directory.spec.js` uses simulated API responses for deterministic profile, consent and revocation tests. Run it through the bounded QA wrapper. The backend HTTP test `HttpClientCanChooseAReviewedListingWithoutTypingCredentials` covers the actual request API and publication lifecycle. Use separate test accounts to verify sign-in, email routing and delivery in staging.

## Local verification

Run `dotnet test TrustRent.Tests --filter FullyQualifiedName~RepairPartnersTests`. The default tests use in-memory stores. For relational checks set `WK_REPAIRS_DB` to an already migrated disposable PostgreSQL database named `wk_repairs` on `127.0.0.1`. The tests write fixtures. Identity and catalog remain in memory. The test email sender and scanner are simulated. Verify delivery, Cloudinary and ClamAV with designated test accounts before rollout.
