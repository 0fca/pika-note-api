# Changelog

## Unreleased

- Explicitly use the .NET console provider only, routing errors to stderr
  and leaving log persistence/rotation to Docker.

- Repair committed PDF regression conflicts against the current Core storage
  facade, retaining collision, digest and safe failure coverage.
- Add disabled-by-default, backend-only NoteAsk v1 with selected-bucket lexical
  retrieval, safe rich-text/sheet extraction, bounded authorized refresh,
  grounded responses and dedicated internal inference transport.
- Add explicit PostgreSQL migration and additive Cosmos content revision/pending
  fences. Reject unconfirmed/conflicting writes rather than serving stale evidence.
- Authorize legacy keyword search/list before metadata access, fail closed on
  incomplete authorization maps, validate paging and preserve literal apostrophes.
- Authorize deletion and keep date filtering within the authorized list.
- Move ordinary Core Content/Buckets reads to user-token headers without changing
  their legacy JSON content envelope or encrypted/PDF behavior.
