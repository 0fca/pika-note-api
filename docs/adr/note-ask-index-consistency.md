# ADR: NoteAsk lexical index and cross-store consistency

## Decision

Cosmos remains metadata authority and Core remains content authority. A
Note-owned PostgreSQL `note_ask` schema stores only a derived lexical index.
Npgsql 10.0.4 is the sole new package. No shared Pika.Domain project, Core,
Chat, frontend or deployment resources are modified.

Domain ports isolate Core reads, metadata snapshots, extraction, PostgreSQL
and internal inference. Fixed HTTPS typed clients use separately acquired
service credentials and per-request validated user credentials where required.
The dedicated Chat registration requests `note-ask:infer`; its actual
issuer/audience/service-account mapper must be provisioned externally.

## Data and authorization invariants

Before metadata/index access, validate the selected bucket through Core ABAN
using the approved bucket-ID correlation key. All authorization entries must
be present. Every PostgreSQL query has a bucket predicate and every candidate
must match current Cosmos existence, bucket, ETag, ready revision, title and
Core content hash. Source evidence is rechecked after inference.

The versioned SQL migration is explicit and idempotent; request identities
receive no schema modification privileges. Active complete versions and all
their chunks are replaced transactionally in PostgreSQL, with composite
constraints and a weighted `simple` search vector/GIN index. No untested RLS
connection-pool identity setting is used.

Cosmos gains additive `contentRevision`, `contentMutationId` and
`contentMutationState` fields. A conditional pending fence precedes a Core
mutation. Finalization matches the same operation, bucket and pending state,
and patches only note fields, retaining concurrent attachment additions.
PostgreSQL invalidation after the fence is best effort and time-bounded.

There is no atomic Cosmos/Core/PostgreSQL transaction. An ambiguous content
write or failed finalization stays pending/quarantined. Do not clear a fence
because a timer elapsed: an older remote write may still be in flight. A
delete retry can resume its existing authorized deletion fence.

## Coverage and confidentiality

Only authorized Ask calls refresh the index. One metadata item per refresh page
allows persisted cursor advancement before the next bounded item; a saved
cursor schedules work but never proves complete coverage. Legacy metadata
adoption changes ETag and makes that sweep incomplete. A subsequent full
bounded sweep can activate the new ready revision.

Complete coverage requires a full request-local sweep and final metadata/Core
hash revalidation of the entire inspected scope, not a cached completion flag.
Large scopes exceeding the per-request batch may remain incomplete indefinitely;
this is an intentional conservative baseline, not semantic completeness.
Known valid evidence may still produce `found` with incomplete coverage.

Masked/password-containing documents are wholly excluded. Encrypted or unknown
encryption metadata prevents use of derived plaintext; authorized Ask calls
purge the bucket's derived index. Runtime purge cannot erase old backups.
Plaintext retention, backup access and deletion must be provisioned explicitly.

## Alternatives and consequences

Vectors, a global service crawler, persisted user-token jobs and a refresh API
are deferred. Lexical `simple` configuration has no Polish morphology or
semantic-exhaustiveness guarantee. Technical identifiers use exact normalized
matching in addition to PostgreSQL tokenization.

Truthful incomplete/uncertain results and manual recovery of ambiguous writes
are preferred to stale evidence or unsafe automatic fence clearance. Read
budgets and extra final verification trade throughput for confidentiality and
freshness. Measure target-environment latency before adjusting any limits.

## Automatic historical indexing amendment

Authorized bucket synchronization and ordinary note reads now supplement mutation and Ask indexing. No detached jobs or persisted credentials; shared cursor sweeps are serialized with a separate nonblocking PostgreSQL advisory lease. Legacy adoption can activate in the same pass after conditional adoption and canonical reread. A saved cursor or maintenance completion still does not establish query-local exhaustive coverage. The administrative endpoint and Pika Core console integration are deferred; design must preserve explicit bucket authorization and auditability.
