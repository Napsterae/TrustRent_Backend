# 3.06 · Tax tasks and evidence

## What the platform records

The managing landlord can mark the initial communication complete without sending a document. This works for both active rental modes. The statement only affects reminders. It does not settle tax, change the rental, affect payment or enter a trust score.

| API evidence | Interpretation |
|---|---|
| No statement or document | No information from the manager. Do not infer a failure to file. |
| `taxDeclaredAt` | Time the manager marked the initial task complete in WeKaza. |
| `taxDocumentSubmitted` | Document analysed. The optional upload remains available after self-reporting. |
| `taxDocumentSimulated` | Test data. Display this label ahead of the other indicators. |

No value means AT confirmed delivery or payment. The document timestamp is the analysis time. The submission path processes the original transiently via the configured AI provider. It compares landlord name and NIF, tenant NIF and start date. A reference stays on the restricted record. These checks cannot establish authenticity or uniquely identify every property. Historic checks only matched landlord details. Review processor retention and synthetic samples of current forms before rollout.

## Deadlines and follow-up

- [Article 60 of the Stamp Duty Code](https://info.portaldasfinancas.gov.pt/pt/informacao_fiscal/codigos_tributarios/selo/Pages/selo60.aspx) covers the start, amendments and cessation. The normal deadline is the end of the month after the effective event. Keep the actual effective date distinct from the date of an application, signature, handover assumption or end of platform management.
- [AT guidance on urban leases](https://info.portaldasfinancas.gov.pt/pt/apoio_ao_contribuinte/Cidadaos/Casa_e_propriedades/Arrendamento/Contrato%20urbano/Paginas/default.aspx) describes the initial payment deadline and the ordinary estimate of 10% of one month's rent. Check the AT assessment, differentiated rents, exemptions and any extensions separately. For a negotiated increase, check the charge on the increase. Verify the treatment of coefficient updates before treating one as a contractual amendment.
- Initial milestones are 21 days, seven days and the deadline. Catch-up stays within a window. Later messages ask the landlord to check the portal. Management-only rentals retain a daily reminder until marked or documented. An increase, confirmed extension or end has its own guidance. There is no separate filing ledger for later events.
- Under [Portaria 106/2025/1](https://diariodarepublica.pt/dr/detalhe/portaria/106-2025-910702650), tenants may use CLS from the next day if the landlord missed the applicable deadline. The contract and supporting evidence are required. Refer cases without a written contract to AT. The tenant guidance remains visible independently of the landlord's platform statement.
- [AT receipt guidance](https://info.portaldasfinancas.gov.pt/pt/apoio_ao_contribuinte/Cidadaos/Casa_e_propriedades/Arrendamento/Recibos/Paginas/default.aspx) addresses amounts received including advance rent and deposits, electronic issuance and exceptions. The payment PDF identifies a platform movement. It does not issue the landlord's fiscal receipt or the platform's service invoice.

## Deployment and verification

Apply Leasing migration `20261220233212_TaxTaskEvidence`. Deploy the API, both clients and Backoffice together. The former registration field remains a database column for compatibility. It has been replaced on the wire. The earliest applied rent increase restores the original monthly rent when available. Check histories with missing amounts manually.

Exercise both modes, repeated declaration, concurrent upload, wrong landlord, different start date, wrong tenant, no document, simulations, month boundaries, co-tenants, late scheduler execution, early exit and refunds. Test that the generated movement PDF retains both identifiers and the fiscal disclaimer. Keep the original Modelo 2 and AT payment record outside the platform.
