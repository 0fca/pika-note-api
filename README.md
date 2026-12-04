# pika-note-api
Simple REST API written in ASp.NET Core 3.1 for [PikaNote SPA](https://github.com/Arkasian/pika-note). PikaNote API is a part of PikaCloud.

## Deployment
PikaNote API is deployed on Azure App Service container. Uses Azure Database for PostgreSQL service for persistence. 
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
delete bucket-level authorization and the Note API's user-dependent chat tool cache
are separate existing authorization concerns; authentication alone does not
resolve them.

Before deploying, verify introspection using real active, expired, revoked and
wrong-audience tokens, the roles returned by Keycloak, and a temporary identity
outage. Confirm note reads, search, attachments, bearer requests and refresh
with the actual PikaCore and frontend configuration.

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
