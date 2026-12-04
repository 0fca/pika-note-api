# pika-note-api
Simple REST API written in ASp.NET Core 3.1 for [PikaNote SPA](https://github.com/Arkasian/pika-note). PikaNote API is a part of PikaCloud.

## Deployment
PikaNote API is deployed on Azure App Service container. Uses Azure Database for PostgreSQL service for persistence. 
There is CI&CD configured using Azure DevOps and GitHub. 

## Documentation

There will be Swagger documentation accessible under PikaDocs.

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
