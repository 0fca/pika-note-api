# pika-note-api
REST API written in ASP.NET Core 10 for [PikaNote SPA](https://github.com/Arkasian/pika-note). PikaNote API is a part of PikaCloud.

## Deployment
PikaNote API is deployed on Azure App Service container. Cosmos stores authoritative note metadata; Core stores note content. NoteAsk uses a separately configured PostgreSQL lexical index.
There is CI&CD configured using Azure DevOps and GitHub. 

## Documentation

There will be Swagger documentation accessible under PikaDocs.

## User authentication

Protected Note API requests require an access token that Keycloak introspection
reports as active. Configure the same issuer and user-token audience used by
PikaCore; `Authentication:Audience` must match PikaCore's
`AttachmentStorage:UserTokenAudience` and the token's audience. For example:

```json
{
  "Authority": "https://keycloak.example/realms/example",
  "Authentication": {
    "Audience": "pika-core",
    "ClientId": "note-introspection-client",
    "ClientSecret": "<provided securely at deployment>"
  }
}
```

`Authentication:ClientId` and `Authentication:ClientSecret` default to the
existing `ClientId` and `ClientSecret` service settings if omitted. Provision a
confidential Keycloak client authorized to call the realm's introspection
endpoint and inject the secret through a secret store or environment variable,
not source control. Configure Keycloak to include `iss`, `exp`, `aud` and
realm roles such as `realm_access.roles` or `realm_roles` in the
**introspection response**; roles present only in the raw JWT are not used.
The client must be permitted to introspect the user tokens issued by the realm.
Use the same configured audience for PikaCore's validation if it validates
these user tokens.

The note storage service obtains a separate client-credentials token. When
neither top-level `ClientId` nor `ClientSecret` is configured, it uses
`Authentication:ClientId` and `Authentication:ClientSecret`. Configure both
top-level settings to use a separate service client; a partial pair is not
combined with the `Authentication` settings. For the shared client, remove
the top-level values from all configuration sources, including any
`appsettings` files copied into the container. Its Keycloak client must
have service accounts enabled and the service account must have PikaCore's
`ServiceRole`. If the Keycloak token endpoint responds with 401, verify the
selected client ID and secret against that client; successful user-token
introspection does not verify the storage service credentials. The Note API
returns 503 for this service-authentication failure and logs a trace ID and
sanitized error code without the credentials or provider description.

The `.AspNet.Identity` cookie takes precedence over a bearer header; a
bearer-only request is also supported. Each protected request is independently
introspected; there is no user-token result cache. Missing, invalid, expired,
inactive or wrong-audience credentials return 401; missing required roles
return 403. Missing configuration, Keycloak discovery/introspection outages,
or rejected introspection client credentials return 503. Login, refresh,
health and CORS preflight do not require a valid access token. Authentication
and attachment failures retain safe diagnostics and trace IDs; avoid enabling
sensitive OpenIddict payload logging or logging legacy PikaCore URLs containing
tokens.

PikaCore's refresh gateway currently responds with 401 for both invalid refresh
tokens and some identity-provider protocol failures, so Note API cannot
distinguish those cases from that response alone. Note API does preserve
cookies for gateway/network failures reported as unavailable. Search and
delete now require authoritative bucket authorization; the Note API's
user-dependent chat tool cache remains a separate concern.

Before deploying, verify introspection using real active, expired, revoked and
wrong-audience tokens, the roles returned by Keycloak, and a temporary identity
outage. Confirm note reads, search, attachments, bearer requests and refresh
with the actual PikaCore and frontend configuration.

## NoteAsk v1

`POST /notes/ask` accepts `{bucketId,question}` using the existing validated
cookie/bearer identity and `AdministratorOrModerator` policy. Cookie POSTs
require an allowed Origin or Referer. Responses contain a grounded short answer,
`found|not_found|uncertain`, at most four source titles, `retrievalComplete`
and `traceId`; no protected IDs or links.

Ask and indexing default **disabled**. Deploy Core's validated note-read contract
first, explicitly apply [the PostgreSQL migration](docs/migrations/001-note-ask.sql),
then provision storage/inference service identities before enabling.
Rich-text notes and sheets are supported; an entire masked/password-containing,
unsupported, oversized or encrypted document is excluded and prevents complete
coverage. No attachments, PDFs, embeddings, refresh endpoint or credential-bearing
index background jobs are used.

Normal edits use an additive Cosmos revision/pending fence before Core writes.
PostgreSQL failure does not block editing after that fence is durable. An
unconfirmed write remains quarantined rather than serving old chunks; pending
write recovery requires verified operational reconciliation, not expiry.
Legacy documents are reconciled during authorized Ask calls. Large scopes may
remain incomplete under the fixed work budgets.

See [contracts, configuration and rollout](docs/note-ask.md) and
[the consistency ADR](docs/adr/note-ask-index-consistency.md).
[Implementation verification and changed files](docs/note-ask-implementation.md)
record the actual local checks and external rollout gates.
Dedicated Swagger: `/swagger/note-ask-v1/swagger.json`.

## Attachments

The PikaCore attachment contract must be deployed and configured before the
Note API. Configure `AttachmentStorage:BrowserBaseUrl` with the public PikaCore
browser base URL, and ensure the `PikaCoreAPI` connection string ends in
`/Api/v1`. The Note service credential must have PikaCore's `ServiceRole`.
The browser link opens the note's bucket and category; it does not select an
individual object.

Deploy the updated Note API before the updated frontend. New clients use
`metadataOnly=true` for add/list and request actions at click time. The
unqualified add/list routes retain their existing action fields for older
clients. Attachment references and stable identities are stored in Cosmos;
generated action URLs are not.

Keep Pika Note's Data Protection key ring available to all instances and
across deployments. Older references wrapped by Pika Note cannot be recovered
without the keys that created them. Changes also require the existing PikaCore
Data Protection keys, because stored PikaCore references are protected.

Before rollout, verify conditional attachment patches and concurrent writes
against the target Cosmos account, then exercise attachment authentication,
buffering, and navigation with the real identity provider, storage, and browser
origins. The focused tests use controlled substitutes for these services.

## PDF exports

Deploy Core's `NotePdfStorage/Store` contract and encrypted bucket metadata
before deploying this API and the frontend. PDF creation, direct download and
Core storage require `AdministratorOrModerator` and current note/bucket access.
The API reads saved note content; masked values require a short-lived,
user/content-bound plaintext-export confirmation. The renderer is local,
browserless PDFsharp/MigraDoc 6.2.4 with bundled font license notices.

Configure `PdfExport:Directory` (or `PdfExport__Directory`) to a private writable
directory outside the web root. The default is `App_Data/pdf-exports`.
`Lifetime` defaults to `00:15:00`; `SweepInterval` defaults to `00:01:00`.
`MaxContentBytes`, `MaxPdfBytes`, `MaxConcurrentGeneration` and
`GenerationTimeout` bound resources.
Never serve, log, back up as public content, or include this directory in a
deployment artifact. Persist Data Protection keys across API restarts.

This implementation intentionally supports a **single API instance with local
artifact storage**. An exclusive directory lock rejects another instance
sharing that directory. Do not load-balance exports across independent local
directories; shared/distributed artifact storage and leases must be implemented
before enabling multiple API instances.

The temporary PDF is removed after successful response copy/flush (not proof
that a browser saved it), or immediately after a durable Core storage receipt,
before optional attachment creation. Failed or abandoned attempts are expired
by startup/periodic cleanup. A failed transfer can be retried while available;
an ambiguous Core upload must be reconciled, not re-uploaded blindly. Store
retries can finish an attachment without recreating the PDF. Filesystem deletion
failures are logged safely and retried by cleanup rather than reported as
successful deletion.

## Container logging

The API uses the built-in .NET console provider only. Error and critical
records go to stderr; other enabled records go to stdout. Configure the
existing `Logging:LogLevel` category settings (for example,
`Logging__LogLevel__Default=Information`). OpenIddict redaction and warning
filters remain in place. Docker's existing json-file configuration controls
retention; no application log volume is required. Inspect with
`docker service logs --tail 100 -f <service>` or `docker logs <container>`.
