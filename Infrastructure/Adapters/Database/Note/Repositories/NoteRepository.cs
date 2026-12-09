using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Newtonsoft.Json;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Adapters.Database.Note.Repositories
{
    public class NoteRepository : INoteRepository, INoteAskMetadata
    {
        private Container _container;

        public NoteRepository(
            CosmosClient dbClient,
            string databaseName,
            string containerName)
        {
            this._container = dbClient.GetContainer(databaseName, containerName);
        }

        public async Task<Pika.Domain.Notes.Data.Note> AddAsync(Pika.Domain.Notes.Data.Note item)
        {
            return (await this._container.CreateItemAsync(item)).Resource;
        }
        public async Task<Pika.Domain.Notes.Data.Note> AddAsync(Pika.Domain.Notes.Data.Note item, CancellationToken ct) =>
            (await _container.CreateItemAsync(item, cancellationToken: ct)).Resource;

        public async Task<bool> DeleteAsync(string id)
        {
            return (await this._container.DeleteItemAsync<Pika.Domain.Notes.Data.Note>(id, new PartitionKey(id))).StatusCode
                   == HttpStatusCode.NoContent;
        }

        public async Task<IEnumerable<Pika.Domain.Notes.Data.Note>> GetByDateAsync(DateTime timestamp, IList<Pika.Domain.Notes.Data.Note> notes = null)
        {
            if (notes != null)
            {
                return notes.ToList().FindAll(n => n.Timestamp == timestamp);
            }
            var results = new List<Pika.Domain.Notes.Data.Note>();
            var t = timestamp.ToString("O");
            var query = this._container.GetItemQueryIterator<Pika.Domain.Notes.Data.Note>(
                new QueryDefinition($"SELECT * FROM c WHERE DateTimePart('year', c.timestamp) = DateTimePart('year', '{t}') AND " +
                                    $"DateTimePart('month', c.timestamp) = DateTimePart('month', '{t}') AND " +
                                    $"DateTimePart('day', c.timestamp) = DateTimePart('day', '{t}')")
                );
            while (query.HasMoreResults)
            {
                var response = await query.ReadNextAsync();
                results.AddRange(response.ToList());
            }
            return results;
        }

        public async Task<Pika.Domain.Notes.Data.Note?> FindByIdAsync(string id)
        {
            try
            {
                var response = await this._container.ReadItemAsync<Pika.Domain.Notes.Data.Note>(id, new PartitionKey(id));
                return response.Resource;
            }
            catch (CosmosException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        public async Task UpdateAsync(string id, Pika.Domain.Notes.Data.Note item)
        {
            await this._container.UpsertItemAsync(item);
        }

        public async Task<(Pika.Domain.Notes.Data.Note Note, string ETag)?> FindVersionedAsync(string id)
        {
            try
            {
                var response = await _container.ReadItemAsync<Pika.Domain.Notes.Data.Note>(id, new PartitionKey(id));
                return (response.Resource, response.ETag);
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        public async Task<bool> TryAddAttachmentAsync(
            string id, string etag, Pika.Domain.Notes.Data.NoteAttachment attachment, bool hasArray)
        {
            try
            {
                await _container.PatchItemAsync<Pika.Domain.Notes.Data.Note>(
                    id, new PartitionKey(id),
                    new[]
                    {
                        hasArray
                            ? PatchOperation.Add("/attachments/-", attachment)
                            : PatchOperation.Set("/attachments", new[] { attachment })
                    },
                    new PatchItemRequestOptions { FilterPredicate = $"FROM c WHERE c._etag = {JsonConvert.ToString(etag)}" });
                return true;
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                return false;
            }
        }

        public async Task UpdateNoteFieldsAsync(
            string id, string bucketId, string machineName, string humanName, string type)
        {
            await _container.PatchItemAsync<Pika.Domain.Notes.Data.Note>(
                id, new PartitionKey(id),
                new[]
                {
                    PatchOperation.Set("/machineName", machineName),
                    PatchOperation.Set("/humanName", humanName),
                    PatchOperation.Set("/type", type),
                    PatchOperation.Set("/timestamp", DateTime.UtcNow)
                },
                new PatchItemRequestOptions
                {
                    FilterPredicate = $"FROM c WHERE c.bucketId = {JsonConvert.ToString(bucketId)}"
                });
        }

        public IEnumerable<Pika.Domain.Notes.Data.Note> GetRange(string bucketId, int offset = 0, int pageSize = 10, int order = 0)
        {
            var queryable = this._container
                .GetItemLinqQueryable<Pika.Domain.Notes.Data.Note>(true)
                .AsQueryable()
                .Where(n => n.BucketId.Equals(bucketId));

            if (order == 1)
            {
                queryable = queryable.OrderByDescending(n => n.Timestamp);
            }
            return queryable.Skip(offset).Take(pageSize).ToList();
        }

        public Task<IEnumerable<Pika.Domain.Notes.Data.Note>> SearchByNameAsync(string bucketId, string query, int maxResults = 20, int offset = 0) =>
            SearchByNameAsync(bucketId, query, maxResults, offset, CancellationToken.None);

        public async Task<IEnumerable<Pika.Domain.Notes.Data.Note>> SearchByNameAsync(string bucketId, string query,
            int maxResults, int offset, CancellationToken cancellationToken)
        {
            var results = new List<Pika.Domain.Notes.Data.Note>();
            QueryDefinition queryDefinition;
            if (query.Trim() == "*")
            {
                queryDefinition = new QueryDefinition(
                    "SELECT * FROM c WHERE LOWER(c.bucketId) = @bucketId OFFSET @offset LIMIT @limit")
                    .WithParameter("@bucketId", bucketId)
                    .WithParameter("@offset", offset)
                    .WithParameter("@limit", maxResults);
            }
            else
            {
                queryDefinition = new QueryDefinition(
                    "SELECT * FROM c WHERE LOWER(c.bucketId) = @bucketId AND CONTAINS(LOWER(c.humanName), LOWER(@query)) OFFSET @offset LIMIT @limit")
                    .WithParameter("@bucketId", bucketId)
                    .WithParameter("@query", query)
                    .WithParameter("@offset", offset)
                    .WithParameter("@limit", maxResults);
            }
            using var iterator = this._container.GetItemQueryIterator<Pika.Domain.Notes.Data.Note>(queryDefinition);
            while (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync(cancellationToken);
                results.AddRange(response.ToList());
            }
            return results;
        }

        public async Task<IEnumerable<Pika.Domain.Notes.Data.Note>> GetRangeAsync(string bucketId, int offset,
            int pageSize, int order, CancellationToken cancellationToken)
        {
            var definition = new QueryDefinition("SELECT * FROM c WHERE LOWER(c.bucketId) = @bucketId " +
                (order == 1 ? "ORDER BY c.timestamp DESC " : "") + "OFFSET @offset LIMIT @limit")
                .WithParameter("@bucketId", bucketId).WithParameter("@offset", offset).WithParameter("@limit", pageSize);
            using var iterator = _container.GetItemQueryIterator<Pika.Domain.Notes.Data.Note>(definition);
            var result = new List<Pika.Domain.Notes.Data.Note>();
            while (iterator.HasMoreResults)
                result.AddRange(await iterator.ReadNextAsync(cancellationToken));
            return result;
        }

        public async Task<NoteAskSnapshot?> Read(string id, CancellationToken cancellationToken)
        {
            try
            {
                var response = await _container.ReadItemAsync<Pika.Domain.Notes.Data.Note>(
                    id, new PartitionKey(id), cancellationToken: cancellationToken);
                return new(response.Resource, response.ETag);
            }
            catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            catch (CosmosException) { throw Unavailable(); }
        }

        public async Task<NoteAskPage> Page(Guid bucketId, string? cursor, int size, CancellationToken cancellationToken)
        {
            try
            {
                using var iterator = _container.GetItemQueryIterator<Pika.Domain.Notes.Data.Note>(
                    new QueryDefinition("SELECT * FROM c WHERE LOWER(c.bucketId) = @bucketId ORDER BY c.id")
                        .WithParameter("@bucketId", bucketId.ToString("D")),
                    cursor, new QueryRequestOptions { MaxItemCount = size });
                var response = await iterator.ReadNextAsync(cancellationToken);
                return new(response.Select(note => new NoteAskSnapshot(note, note.ETag ?? string.Empty)).ToList(),
                    response.ContinuationToken);
            }
            catch (CosmosException) { throw Unavailable(); }
        }

        public async Task<NoteAskSnapshot?> Begin(NoteAskSnapshot snapshot, string operation, bool deleting,
            CancellationToken cancellationToken)
        {
            try
            {
                var response = await _container.PatchItemAsync<Pika.Domain.Notes.Data.Note>(
                    snapshot.Note.Id, new PartitionKey(snapshot.Note.Id),
                    new[]
                    {
                        PatchOperation.Set("/contentRevision", operation),
                        PatchOperation.Set("/contentMutationId", operation),
                        PatchOperation.Set("/contentMutationState", deleting ? "delete_pending" : "pending")
                    },
                    new PatchItemRequestOptions
                    {
                        FilterPredicate = $"FROM c WHERE c._etag = {JsonConvert.ToString(snapshot.ETag)} " +
                            "AND (NOT IS_DEFINED(c.contentMutationState) OR IS_NULL(c.contentMutationState) OR c.contentMutationState = 'ready')"
                    }, cancellationToken);
                return new(response.Resource, response.ETag);
            }
            catch (CosmosException exception) when (exception.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
            {
                return null;
            }
            catch (CosmosException) { throw Unavailable(); }
        }

        public async Task<bool> Complete(string id, string bucketId, string operation, string locator, string title,
            string type, bool indexingEnabled, CancellationToken cancellationToken)
        {
            return await Patch(id, new[]
            {
                PatchOperation.Set("/machineName", locator),
                PatchOperation.Set("/humanName", title),
                PatchOperation.Set("/type", type),
                PatchOperation.Set("/indexingEnabled", indexingEnabled),
                PatchOperation.Set("/timestamp", DateTime.UtcNow),
                PatchOperation.Set("/contentMutationState", "ready")
            }, $"FROM c WHERE c.bucketId = {JsonConvert.ToString(bucketId)} " +
                $"AND c.contentMutationId = {JsonConvert.ToString(operation)} AND c.contentRevision = {JsonConvert.ToString(operation)} " +
                "AND c.contentMutationState = 'pending'", cancellationToken);
        }

        public Task<bool> AdoptLegacy(NoteAskSnapshot snapshot, string revision, CancellationToken cancellationToken) =>
            Patch(snapshot.Note.Id, new[]
            {
                PatchOperation.Set("/contentRevision", revision),
                PatchOperation.Set("/contentMutationState", "ready")
            }, $"FROM c WHERE c._etag = {JsonConvert.ToString(snapshot.ETag)} AND " +
                "(NOT IS_DEFINED(c.contentMutationState) OR IS_NULL(c.contentMutationState))", cancellationToken);

        public async Task<bool> Delete(NoteAskSnapshot snapshot, string operation, CancellationToken cancellationToken)
        {
            var current = await Read(snapshot.Note.Id, cancellationToken);
            if (current?.Note.ContentMutationId != operation || current.Note.ContentMutationState != "delete_pending")
                return false;
            try
            {
                await _container.DeleteItemAsync<Pika.Domain.Notes.Data.Note>(snapshot.Note.Id,
                    new PartitionKey(snapshot.Note.Id), new ItemRequestOptions { IfMatchEtag = current.ETag }, cancellationToken);
                return true;
            }
            catch (CosmosException exception) when (exception.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
            {
                return false;
            }
            catch (CosmosException) { throw Unavailable(); }
        }

        private async Task<bool> Patch(string id, IReadOnlyList<PatchOperation> operations, string filter,
            CancellationToken cancellationToken)
        {
            try
            {
                await _container.PatchItemAsync<Pika.Domain.Notes.Data.Note>(
                    id, new PartitionKey(id), operations,
                    new PatchItemRequestOptions { FilterPredicate = filter }, cancellationToken);
                return true;
            }
            catch (CosmosException exception) when (exception.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
            {
                return false;
            }
            catch (CosmosException) { throw Unavailable(); }
        }

        private static NoteAskException Unavailable() => new(503, "NOTE_METADATA_UNAVAILABLE", "Note metadata is unavailable.");
    }
}