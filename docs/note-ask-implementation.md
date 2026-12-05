# NoteAsk backend implementation handoff

Branch: `feature/note-ask`, based on master
`f9248eedf0b8cb65772789908db989c9bf480d82`.
Separate PDF baseline repair:
`1d97f5dfb007427c2a1fa1778f3184b72a49c5df`.
The subsequent feature commit contains this implementation report; inspect
`git log -2 --oneline` for its final SHA. Nothing was merged, pushed or deployed.

## Verification

| Check | Actual result |
| --- | --- |
| Repaired existing Note baseline | 206 passed, zero failed/skipped |
| Full Note suite with real isolated PostgreSQL 14.24 | 335 passed, zero failed/skipped, including all nine PG tests |
| Final default Note suite | 327 passed, zero failed, nine explicitly skipped PostgreSQL cases; 336 total |
| Core regression suite | 82 passed, zero failed/skipped |
| Note production build | Passed, zero errors |
| Changed source/test whitespace formatter | Passed verification |
| `git diff --check` | Passed |
| Dedicated generated Swagger contract | Passed HTTP-suite schema/security/body regression |

The configured real-PG run preceded the final development-error regression
and optional-PG test-discovery change. The final default run verified that new
regression and all other 327 unit/HTTP cases. PostgreSQL adapter/migration
behavior was unchanged; the nine real PG cases were genuinely executed, not
counted as skipped/mock success. Servers used session-owned synthetic data,
loopback-only ephemeral ports, and were stopped/removed after testing.

Commands:

```sh
env -u NOTE_ASK_TEST_POSTGRES dotnet test Tests/PikaNoteAPI.Tests.csproj --no-restore
# With NOTE_ASK_TEST_POSTGRES supplied securely for an isolated synthetic DB:
dotnet test Tests/PikaNoteAPI.Tests.csproj --no-restore
dotnet build PikaNoteAPI.csproj --no-restore
dotnet test ../pika-core/Tests/PikaCore.Tests.csproj --no-restore
```

Existing compiler/transitive dependency warnings remain. In particular,
Marten 8.37.1 and legacy Kestrel 2.2.0 audit warnings were already present in
the reproduced baseline. No unrelated dependency upgrade or shared-project
edit was attempted; dependency remediation is a separate production gate.

## Operational boundaries

See [configuration and rollout](note-ask.md) and
[consistency ADR](adr/note-ask-index-consistency.md).
Ask/indexing default disabled. Provision Core's completed read contract, real
user/service audience mappings, dedicated Chat inference scope, private PG
migration/application identities, TLS, GET-body forwarding and logging/retention
policies before enabling. Live Keycloak, Cosmos CAS, remote storage, deployed
Chat/PMR and frontend acceptance were not exercised locally.

Large scopes may remain incomplete under the default 16-item per-request
refresh batch. Pending ambiguous content writes intentionally stay quarantined
until verified operational reconciliation; automatic age-based clearance is
unsafe. Source and complete-scope hashes are reverified, and a candidate must
equal the actual current extracted chunk, not merely reference a matching
document hash. Encryption transitions purge derived bucket plaintext/progress.

No frontend, Core, Chat, PMR, external Pika.Domain or deployment resources were
modified. The unrelated existing Core `.vscode/launch.json` edit was preserved.

## Changed files

Paths are relative to pika-note-api, including the separate baseline repair
and this report:

```text
Application/Controllers/NoteAskController.cs
Application/Controllers/NoteController.cs
Application/Middlewares/NoteAskErrors.cs
Application/Services/NoteAskOpenApi.cs
Application/Services/PdfExportRequestAuthorization.cs
CHANGELOG.md
Domain/Contract/ICoreNoteReader.cs
Domain/Contract/IGroundedAnswerClient.cs
Domain/Contract/INoteAskExtractor.cs
Domain/Contract/INoteAskIndex.cs
Domain/Contract/INoteAskMetadata.cs
Domain/Contract/INotes.cs
Domain/Models/Note.cs
Domain/Notes.cs
Infrastructure/Adapters/Database/Note/Repositories/INoteRepository.cs
Infrastructure/Adapters/Database/Note/Repositories/NoteRepository.cs
Infrastructure/Adapters/Database/NoteAsk/PostgresNoteAskIndex.cs
Infrastructure/Adapters/Http/BoundedCoreContent.cs
Infrastructure/Adapters/Http/BoundedJson.cs
Infrastructure/Adapters/Http/CoreNoteReadClient.cs
Infrastructure/Adapters/Http/GroundedAnswerClient.cs
Infrastructure/Adapters/Http/NoteStorageHttpClient.cs
Infrastructure/Adapters/Http/Repositories/INoteFileRepository.cs
Infrastructure/Adapters/Http/Repositories/NoteFileRepository.cs
Infrastructure/Adapters/Http/ServiceAccessTokenProvider.cs
Infrastructure/Services/NoteAsk/DisabledNoteAskIndex.cs
Infrastructure/Services/NoteAsk/NoteAskAnswerRules.cs
Infrastructure/Services/NoteAsk/NoteAskCapacity.cs
Infrastructure/Services/NoteAsk/NoteAskException.cs
Infrastructure/Services/NoteAsk/NoteAskExtractor.cs
Infrastructure/Services/NoteAsk/NoteAskIndexCoordinator.cs
Infrastructure/Services/NoteAsk/NoteAskOptions.cs
Infrastructure/Services/NoteAsk/NoteAskService.cs
Infrastructure/Services/NoteAsk/NoteAskTerms.cs
Infrastructure/Services/Security/ISecurityService.cs
Infrastructure/Services/Security/SecurityService.cs
PikaNoteAPI.csproj
README.md
Startup.cs
Tests/AttachmentPersistenceTests.cs
Tests/NoteAskCoreClientTests.cs
Tests/NoteAskExtractionTests.cs
Tests/NoteAskHttpTests.cs
Tests/NoteAskInferenceTests.cs
Tests/NoteAskMutationTests.cs
Tests/NoteAskPostgresTests.cs
Tests/NoteAskServiceTests.cs
Tests/NoteRepositoryTests.cs
Tests/NoteSearchAuthorizationTests.cs
Tests/PdfCoreStorageTests.cs
Tests/UserTokenAuthenticationTests.cs
docs/adr/note-ask-index-consistency.md
docs/migrations/001-note-ask.sql
docs/note-ask-implementation.md
docs/note-ask.md
```
