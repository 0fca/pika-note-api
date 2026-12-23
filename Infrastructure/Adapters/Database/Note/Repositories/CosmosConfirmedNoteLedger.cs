using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Newtonsoft.Json;
using PikaNoteAPI.Domain.ConfirmedActions;

namespace PikaNoteAPI.Adapters.Database.Note.Repositories;

// Dedicated container, partition key /id. Do not mix with ordinary Note records:
// deleting a Note must never delete the immutable idempotency reservation.
public sealed class CosmosConfirmedNoteLedger(Container container) : IConfirmedNoteLedger
{
    public async Task<NoteCreateClaim> Reserve(NoteCreateReservation candidate, CancellationToken ct)
    {
        var document = LedgerDocument.From(candidate);
        try
        {
            await container.CreateItemAsync(document, new PartitionKey(candidate.Id), cancellationToken: ct);
            return new(candidate, true);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // Only a confirmed CreateItem success grants dispatch authority.
            // If even this read fails, propagate the error; don't claim a lease.
            return new(await Read(candidate.Id, ct), false);
        }
    }

    public async Task Complete(NoteCreateReservation reservation, CancellationToken ct)
    {
        var current = await Read(reservation.Id, ct);
        if (!SameIdentity(current, reservation))
            throw new InvalidOperationException("Confirmed action reservation mismatch.");
        if (current.Succeeded)
            return;
        try
        {
            await container.PatchItemAsync<LedgerDocument>(reservation.Id, new PartitionKey(reservation.Id),
                new[] { PatchOperation.Set("/succeeded", true) },
                new PatchItemRequestOptions
                {
                    FilterPredicate = "FROM c WHERE c.succeeded = false"
                }, cancellationToken: ct);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            // The original request and read-only reconciliation can both observe
            // the same completed Note. Accept only the same durable identity.
            var completed = await Read(reservation.Id, ct);
            if (!completed.Succeeded || !SameIdentity(completed, reservation))
                throw;
        }
    }

    private async Task<NoteCreateReservation> Read(string id, CancellationToken ct)
    {
        var response = await container.ReadItemAsync<LedgerDocument>(id, new PartitionKey(id), cancellationToken: ct);
        return response.Resource.ToReservation();
    }

    private static bool SameIdentity(NoteCreateReservation a, NoteCreateReservation b) =>
        a.Id == b.Id && a.Digest == b.Digest && a.BucketId == b.BucketId &&
        a.NoteId == b.NoteId && a.OperationId == b.OperationId;

    private sealed class LedgerDocument
    {
        [JsonProperty("id")] public string Id { get; set; } = "";
        [JsonProperty("digest")] public string Digest { get; set; } = "";
        [JsonProperty("bucketId")] public Guid BucketId { get; set; }
        [JsonProperty("noteId")] public Guid NoteId { get; set; }
        [JsonProperty("operationId")] public Guid OperationId { get; set; }
        [JsonProperty("succeeded")] public bool Succeeded { get; set; }
        [JsonProperty("ttl")] public int Ttl { get; set; } = -1;

        public static LedgerDocument From(NoteCreateReservation value) => new()
        {
            Id = value.Id, Digest = value.Digest, BucketId = value.BucketId,
            NoteId = value.NoteId, OperationId = value.OperationId, Succeeded = value.Succeeded
        };

        public NoteCreateReservation ToReservation() =>
            new(Id, Digest, BucketId, NoteId, OperationId, Succeeded);
    }
}
