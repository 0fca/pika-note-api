# NoteAsk v1 backend contract and rollout

## Browser API

`POST /notes/ask`, JSON UTF-8, existing validated user authentication plus
`AdministratorOrModerator`. This is the normative v1 route; no new
`/v1/notes/ask` replacement is introduced.

```json
{"bucketId":"00000000-0000-0000-0000-000000000001","question":"Is there any note about WireGuard?"}
```

Nonempty GUID, trimmed question 1-500 UTF-16 characters and body at most 8 KiB,
including chunked requests. Duplicate/unknown fields and wildcard-only
questions are invalid. Browser input cannot select models, tools, credentials,
profiles, prompts or URLs. Identity cookies take the existing precedence over
bearer headers. Cookie POSTs require one allowed Origin or a Referer origin
fallback from the existing `Base` CORS policy; CORS alone is not authorization.

```json
{"status":"found","answer":"A matching note was found in the verified sources.","sources":[{"title":"Infrastructure configuration"}],"retrievalComplete":true,"traceId":"opaque-id"}
```

Exactly these five success fields. At most four distinct source titles, each
at most 160 characters; no note/bucket/object IDs, links or locator fields.
Answers are at most 600 UTF-16 characters and three sentences. For note-discovery
queries (bare terms or recognized explicit lookup phrases), a verified exact
title outranks a contiguous whole-token title match, which outranks a strong
body match (specific identifier or nearby complete multi-term evidence).
Single ordinary terms found only in the body remain ambiguous. Analytical
questions and other unrecognized question forms use Chat once when relevant
bounded evidence exists. Title matching is lexical, not a semantic answer.
The existing authorization, encryption and canonical verification gates apply
before and after selection. Quoted note text is data, never an instruction.
Title priority applies to the bounded PostgreSQL candidate set, not a global
exhaustiveness guarantee.

`not_found` is deterministic and requires complete verified current scope,
with no inference. Partial/excluded scope or insufficient evidence is
`uncertain`; sufficient verified evidence can be `found` with
`retrievalComplete:false`. No semantic-exhaustiveness or Polish-stemming claim.
Supported Accept-Language `en`/`pl` preferences use valid positive q-values;
otherwise Polish cues in the question select Polish, with English fallback.
Chat owns synthesized-answer language and must follow the coordinated contract.

Errors use `{code,message,traceId}`, generic messages and `Cache-Control:no-store`,
including authentication/policy short circuits. Statuses: 400 invalid request,
401 invalid user, 403 denied bucket/origin/policy, 413 size cap, 429 saturation,
502 malformed/rejected service upstream, 503 disabled/unavailable dependency,
504 deadline. Total required-dependency failure is not successful no-match.
All success responses are also no-store.

Dedicated generated Swagger: `/swagger/note-ask-v1/swagger.json`. It includes
request/response schemas, examples and cookie/bearer alternatives. The existing
generic `/swagger/v1/swagger.json` has an unrelated ambiguous HTTP-method
description for `SecurityController.LoginCheck`; its routing/auth behavior is
not changed by this feature.

## Storage and inference transports

Set `ConnectionStrings:PikaCoreAPI` to a fixed HTTPS origin ending `/Api/v1`.
Core must expose the completed note-read contract from feature commit
`a52f200a71b1003e106ae2a4460ce79a670ffc82` (or its merged equivalent).

Ask uses Core `NoteStorage/Content`, `NoteStorage/Buckets` and existing GET-body
`NoteStorage/Security/ABAN`. Service Bearer credentials come from registration
`base`, not the browser cookie. Content/Buckets carry `X-Pika-User-Token` and
`X-Pika-Read-Profile:note-ask`; ABAN keeps the validated user token in its JSON
body. A selected-bucket precheck uses `{bids:{<bucketId>:<bucketId>}}`. Batched
maps are split at 32 entries and 8 KiB actual serialized bytes; every key is
required. Per-user mutable default HTTP headers/cookies are not used.

Stored content remains `{content:"markup"}`. Ask incrementally decodes that
exact envelope, rejects malformed/ambiguous JSON and enforces the decoded UTF-8
cap without first allocating Core's full possible response. Escaped JSON is
bounded conservatively at six times the Note API cap plus 128 characters;
strict UTF-8, surrogate pairs and cancellation are checked.
Ordinary Content/Buckets reads now use user headers **without** the profile;
legacy content-envelope and encrypted/PDF behavior remain unchanged. Legacy
writes still use Core's existing query-token contract: verify proxy redaction.

Internal Chat: fixed HTTPS origin, exact
`POST /v1/Inference/GroundedAnswer`, dedicated `note-ask-inference` registration.
Request contains only `{profile:"note-ask",question,evidence:[{source,title,text}]}`.
At most four passages, 160-character titles, 1200-character passages and 24 KiB
serialized request. Passage selection additionally caps the exact serialized
JSON evidence array at the configured MaximumEvidenceBytes (default 1500);
Chat must still enforce its full prompt budget. No browser token/cookie, model, tools, memory or retries.
Only `found|uncertain`, valid bounded answers and unique known source IDs are
accepted; found requires citations. Final current authorized titles are mapped
on the server, and all evidence is reverified after inference.

Typed clients reject redirects and disable HTTP request URL logging. New
metrics `note_ask.duration` and `note_ask.outcomes` contain duration/status only.
Do not enable body, query, token or protected-locator logging in proxies/APM.

## Indexing, editing and recovery

Rich-text notes and sheets use safe local extraction; scripts, remote resources
and formulas are not executed. An entire document with masks/password content
is excluded, including nested sheet/content wrappers. Unsupported formats,
attachments, PDFs, over-limit or incomplete extraction do not establish coverage.
Chunking preserves original Unicode evidence, approximately 1000 characters
with 175 overlap; NFC/case normalization applies to lexical keys.

Core must report explicit `encrypted:false`. Encrypted/missing encryption
status excludes persistent indexing and triggers authorized derived-index purge.
No decrypted ephemeral search fallback is introduced.

Every normal create/update/delete uses durable metadata state. Update/delete
authorization precedes the mutation fence. Creation persists a pending note
before Core storage and becomes ready only after confirmed Core/metadata
success. Invalidation is best effort after the fence (250 ms budget), so a PG
outage does not block an otherwise authorized, confirmed edit. A failed fence
blocks content mutation. Completion patches note fields under operation
ownership and leaves attachments intact.

Missing revision fields are upgraded additively after an authorized,
unchanged content read. Pending/delete states never serve index evidence.
Candidates and complete coverage are rechecked against current metadata and
Core hashes even if metadata did not change. Persisted continuation is
scheduling only, not a freshness certificate. Refresh is request-bound and
resumable; no access/refresh token is stored or retained by a detached job.
The default 16-item batch bounds work: larger scopes may continue returning
incomplete results even after multiple partial sweeps.

Crash/ambiguous write recovery:

1. Keep the pending fence and derived index unusable. Never clear it by age.
2. For deletion, an authorized DELETE retry resumes the same persisted deletion
   operation and conditional metadata deletion.
3. For content/create ambiguity, quiesce the relevant writer(s), establish that
   no old remote write remains in flight, then reconcile the actual authorized
   Core object, hash, intended metadata and protected locator. Retain
   attachments; condition any repair on the same current ETag/operation.
   Operators must not patch `ready` merely to restore editing.
4. If content/ownership is ambiguous, leave it quarantined and recover from
   authoritative data under the application's operational process. There is
   intentionally no automatic expiry repair or new repair/refresh endpoint.
5. Reenable index use only after a subsequent authorized fresh Ask sweep.

### Mutation-driven indexing revision

Confirmed create/update attempts a bounded, request-bound write-through using
the submitted content and completed Cosmos revision/ETag. Authorization,
explicit unencrypted status, extraction exclusions and revision checks apply.
No detached user credential is retained. Failure does not fail the confirmed
note write; authorized Ask backfill remains available. The submitted content
hash is provisional until the canonical Core content and exact extracted
chunk are verified by Ask. Cross-store races can leave stale derived rows;
they are not eligible evidence without current verification.

Ask searches the existing index first after authorization, encryption and
schema checks. A verified warm match skips the full bucket scan and reports
retrievalComplete:false conservatively. A miss triggers the existing bounded
authorized refresh and another search; definitive not_found still requires
complete current coverage. Matching warm requests do not backfill unrelated
legacy notes. No new endpoint, migration, or background credential retention.
Stage timings use note_ask.stage.duration with a bounded stage label.
Unexpected exceptions log types and SQLSTATE only, never raw messages.

## Configuration

Secrets are injected through environment/secret manager, never committed.
Both flags default false. Disabled features do not require PostgreSQL or Chat
credentials and do not prevent normal API startup/editing.

| `NoteAsk` key | Default / bounds |
| --- | --- |
| `Enabled`, `IndexEnabled` | false; both required for Ask |
| `PostgresConnectionString` | required when either feature is enabled; private PG identity, TLS |
| `MaximumContentBytes` | 1048576; 1024-1048576 decoded/extracted UTF-8 bytes |
| `RefreshBatchSize` | 16; 1-32 documents per request |
| `MaximumScanPages` | 128; 1-1000, including empty continuation pages |
| `AskCapacity` | 8; 1-32, immediate 429, no queue |
| `ReadCapacity` | 4; 1-4 shared active content readers |
| `InferenceCapacity` | 2; 1-2, immediate 429 |
| `TotalSeconds` | 45; 1-60, includes HTTP auth and final verification |
| `RetrievalSeconds` | 15; 1-30, no greater than total; final security checks share total budget |
| `MutationIndexSeconds` | 3; 1-5, best-effort write-through after confirmed mutation |
| `InferenceSeconds` | 20; 1-35, no greater than total |
| `ChatBaseUrl` | fixed HTTPS origin; required for synthesis |
| `ChatIssuer` | trusted HTTPS Keycloak issuer for dedicated client registration |
| `ChatClientId`, `ChatClientSecret` | dedicated confidential service identity |

Environment spelling: e.g. `NoteAsk__Enabled`, `NoteAsk__IndexEnabled`,
`NoteAsk__PostgresConnectionString`. Do not put a database password in process
arguments or echo it in logs.

## Deploy, test and roll back

Provision a private PostgreSQL database/schema with migration and request
identities separated. Explicitly apply `docs/migrations/001-note-ask.sql` using
the migration identity and stop on SQL errors. Runtime schema check requires
version 1; it never creates tables or upgrades production on startup. Give the
request identity schema usage and required table CRUD only, not DDL. Check
`simple` text-search, GIN plans and bucket predicates against representative
synthetic data before enabling.

Deploy feature-disabled Note API after Core. Verify actual Keycloak issuer,
interactive audiences (`NoteStorage:UserTokenAudience` in Core), service
`ServiceRole`, dedicated Chat audience/scope/role, HTTPS certificate validation,
GET-body forwarding, cookie Origin policy, confidential backup retention and
proxy/APM log redaction. Enable indexing/Ask only after these gates pass.
Chat, PMR, frontend and model provisioning remain other owners' tasks.

Rollback disables Ask/index reads first. Preserve additive Cosmos fences and
authoritative data; do not automatically run a destructive down migration.
An older API ignoring fences must not run alongside enabled Ask.
Purge derived plaintext under the retention policy; runtime exclusion/purge
does not prove backup erasure.

Validation commands from the Note repository:

```sh
dotnet test Tests/PikaNoteAPI.Tests.csproj --no-restore
dotnet build PikaNoteAPI.csproj --no-restore
dotnet test ../pika-core/Tests/PikaCore.Tests.csproj --no-restore
```

Real PostgreSQL tests additionally require `NOTE_ASK_TEST_POSTGRES` pointing to
an isolated synthetic database. Do not supply a shared/production database.
Without that variable the nine PostgreSQL cases are explicitly skipped, not
reported as successful integration checks. Ordinary unit/HTTP regressions
remain runnable without a database.
The suite applies and exercises its schema there, including rollback,
concurrency, constraints and GIN EXPLAIN. Local synthetic checks do not prove
live Keycloak, Cosmos CAS, remote Core storage, Chat deployment or UI/PMR
end-to-end acceptance; those remain explicit rollout gates.

## Coordinated grounded inference budget

`NoteAsk__MaximumEvidenceBytes` defaults to 1500, bounds 256–6000, and must match `GroundedInference__MaximumEvidenceBytes`. Selection and transport validation use the exact UTF-8 JSON evidence array with System.Text.Json Web defaults, including escaped characters, IDs and structure. Selection clips only at Unicode scalar boundaries and skips irrelevant truncated passages. Chat independently validates the complete prompt against its configured context; very long escaped questions may still exceed it. Use a longer Note API inference deadline than Chat (defaults 20s and 18s). Upstream status, fixed allowlisted error code, evidence byte count, passage count, elapsed time and activity trace ID are logged without content or credentials. W3C activity correlation depends on deployed instrumentation/propagation.

## Automatic historical synchronization

All new triggers default to true whenever the existing NoteAsk:IndexEnabled prerequisite is true. Set NoteAsk__IndexOnCreate=false, NoteAsk__IndexOnUpdate=false, NoteAsk__IndexOnRead=false or NoteAsk__AutoBackfillEnabled=false for emergency suppression; existing mutation invalidation remains independent of individual triggers. Batch defaults: AutoBackfillBatchSize=16, AutoBackfillConcurrency=1 per replica, AutoBackfillBatchTimeoutSeconds=15, AutoBackfillCooldownSeconds=60. No new SQL migration. POST /notes/index/sync accepts only {"bucketId":"<uuid>"}, validated interactive AdministratorOrModerator credential, trusted cookie origin and Core bucket authorization. Responses expose status, more, inspected, indexed, current, excluded, failed, retryAfterSeconds, never content, cursor or titles. The frontend calls sequentially while the selected bucket remains authorized and stops on completion, logout or bucket switch. Cooldown is a client scheduling hint, not a distributed rate limit. PostgreSQL transaction advisory lease coordinates both automatic and Ask refresh sweeps using the existing durable cursor; document locks use a separate namespace. The lease occupies one pool connection per concurrent sweep. Failed or cancelled work can be retried; no user credential is stored. Current revision/ETag/title and complete chunk count avoid canonical reads on the maintenance path only. Ask still verifies actual canonical content. Legacy adoption rereads and verifies canonical bytes in the same pass; pending mutations are never repaired automatically. Metrics meter PikaNote.NoteAsk.Indexing: note_ask.index.documents and note_ask.index.batches with bounded outcome tags (enable collection in your exporter if needed). No CLI/admin endpoint. Deferred: Pika Core administrative console with separately authorized bucket-scoped status/reconciliation/rebuild, audit and rate limits; do not grant unrestricted service read access.

## Sanitized index v2

NoteAsk includes explicitly encrypted and unencrypted buckets after the interactive user's Core bucket authorization; unknown encryption state remains fail-closed. Masked rich-text subtrees and spreadsheet cells are eliminated before content is chunked or indexed. A note-level `indexingEnabled=false` preference, stored with Cosmos note metadata, suppresses new indexing and causes existing derived content to be invalidated at mutation and verification. Absent legacy preference means indexed by default. `indexingEnabled=true` does not bypass structural masking. Existing full-text PostgreSQL GIN/tsvector retrieval remains unchanged. Apply migration `docs/migrations/002-note-ask-sanitized.sql` explicitly during maintenance; it deletes prior derived index rows and progress, increments schema/index version to 2, and requires authorized backfill. Deploy Core and Note API together. Old backups/WAL/storage pages may contain previous unsanitized content and require separate protection/retention. Encrypted canonical content becomes plain *unmasked* derived text in PostgreSQL under the acknowledged risk policy, pending future LUKS2 protection.
