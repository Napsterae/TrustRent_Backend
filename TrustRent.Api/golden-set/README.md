# Gemini Golden-Set Evaluation Folder

This directory holds local golden-set documents and `manifest.json` used by `GeminiModelEvaluationService` to score candidate Gemini models and automatically promote the cheapest model that meets the quality gate.

> **Privacy notice:** Everything in this folder except this `README.md` is gitignored. Never commit real customer documents (PDFs/images with PII) or `manifest.json` containing personal data.

## `manifest.json` Schema

Place `manifest.json` at `./golden-set/manifest.json` (or whatever `Gemini:GoldenSet:FolderPath` points to):

- `cases` (`array`, required): list of evaluation cases.
  - `id` (`string`, optional): human-readable case identifier for scorecards and logs.
  - `docType` (`string`, required): must match a key accepted by `DocumentPrompts.GetPromptForDocType`:
    - `caderneta`
    - `certificado`
    - `modelo2`
    - `certidao`
    - `licenca`
    - `recibo`
    - `declaracao-empregador`
    - `declaracao-atividade`
    - `recibo-verde`
    - `comprovativo-morada`
    - `cartao-cidadao`
  - `files` (`string[]`, required — or `file` `string` for single-file cases): file path(s) relative to this golden-set folder.
  - `skipAuthenticityCheck` (`boolean`, optional, default `false`): when `true`, the case's `isAuthentic` result is ignored by the `AllAuthenticAndExtracted` pass gate (`allFieldsExtracted` and `schemaValid` are still required). Use this only for official specimen documents (such as EU PRADO specimens carrying "SPECIMEN" markings) where Gemini may legitimately report `isAuthentic: false`.
  - `expectedFields` (`object`, required): partial JSON object mapping DTO property names (case-insensitive) to expected values. May be `{}` when only schema validity and `allFieldsExtracted` should be checked.

## Cartão de Cidadão PRADO Specimen Cases

The local `manifest.json` includes two multi-file `cartao-cidadao` cases backed by official EU PRADO specimen images (front + back):

- `cc-2024-specimen` (`cc-2024/cc-2024-front.jpg`, `cc-2024/cc-2024-back.jpg`) with `skipAuthenticityCheck: true` and `expectedFields: {}`
- `cc-legacy-specimen` (`cc-legacy/cc-legacy-front.jpg`, `cc-legacy/cc-legacy-back.jpg`) with `skipAuthenticityCheck: true` and `expectedFields: {}`

## TODO: Document types not yet covered by the golden set

The manifest currently covers `recibo`, `recibo-verde`, `comprovativo-morada`, `modelo2`, and `cartao-cidadao`.
The following supported docTypes have **no golden-set case yet** — add samples + manifest entries when available:

- [ ] **`caderneta`** (Caderneta Predial Urbana) — source genuine zero-PII AT PDFs from public state/municipal property auctions (`estamo.pt`, `seg-social-patrimonio.pt`, municipal *hastas públicas* on `cm-*.pt`); owner will be a public entity, so no personal data. Transcribe fields (artigo matricial, fração, morada, tipologia, VPT, titular) into `expectedFields`.
- [ ] **`certificado`** (Certificado Energético / ADENE SCE) — source ADENE PDFs attached to public-building property tenders/auctions. Page 1 has the key fields; assert the **energy class** (colored arrow graphic) explicitly.
- [ ] **`certidao`** (Certidão Permanente Predial) — source IRN PDFs from state-owned property auction packets. Good test for extracting the *current* owner vs. historical cancelled inscriptions.
- [ ] **`licenca`** (Licença de Utilização / Alvará Municipal) — **no public sample exists** (each of the 308 municipalities has its own layout). Needs one redacted real scan (mask name/NIF) or an alvará from a municipal *hasta pública*; store privately, never commit.
- [ ] **`declaracao-empregador`** (Declaração da entidade empregadora) — no public sample; synthesize a realistic letter-style PDF (fictional employer/employee, signature + stamp required by the prompt) or redact a real one.
- [ ] **`declaracao-atividade`** (Declaração de início de atividade / CAE) — no public sample; AT-related declaration, synthesize or redact.

Sourcing notes: prefer official specimens and public-entity documents (zero PII); synthetic PDFs with hardcoded fictional data are equally valid and give exact ground truth. See the generator script pattern used for the existing synthetic cases.

## Example `manifest.json` (placeholders)

```json
{
  "cases": [
    {
      "id": "caderneta-sample-01",
      "docType": "caderneta",
      "files": ["samples/caderneta-placeholder.pdf"],
      "expectedFields": {
        "matrixArticle": "1234",
        "propertyFraction": "A",
        "parishConcelho": "Lisboa"
      }
    },
    {
      "id": "recibo-sample-01",
      "docType": "recibo",
      "files": ["samples/recibo-placeholder.pdf"],
      "expectedFields": {
        "employeeName": "João Silva",
        "employeeNif": "123456789",
        "currency": "EUR"
      }
    }
  ]
}
```
