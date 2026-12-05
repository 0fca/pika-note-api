using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Newtonsoft.Json;

namespace PikaNoteAPI.Adapters.Database.Note.Repositories
{
    public class NoteRepository : INoteRepository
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

        public async Task<IEnumerable<Pika.Domain.Notes.Data.Note>> SearchByNameAsync(string bucketId, string query, int maxResults = 20, int offset = 0)
        {
            var sanitizedQuery = query.Replace("'", "''");
            var results = new List<Pika.Domain.Notes.Data.Note>();
            QueryDefinition queryDefinition;
            if (sanitizedQuery.Trim() == "*")
            {
                queryDefinition = new QueryDefinition(
                    "SELECT * FROM c WHERE c.bucketId = @bucketId OFFSET @offset LIMIT @limit")
                    .WithParameter("@bucketId", bucketId)
                    .WithParameter("@offset", offset)
                    .WithParameter("@limit", maxResults);
            }
            else
            {
                queryDefinition = new QueryDefinition(
                    "SELECT * FROM c WHERE c.bucketId = @bucketId AND CONTAINS(LOWER(c.humanName), LOWER(@query)) OFFSET @offset LIMIT @limit")
                    .WithParameter("@bucketId", bucketId)
                    .WithParameter("@query", sanitizedQuery)
                    .WithParameter("@offset", offset)
                    .WithParameter("@limit", maxResults);
            }
            var iterator = this._container.GetItemQueryIterator<Pika.Domain.Notes.Data.Note>(queryDefinition);
            while (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync();
                results.AddRange(response.ToList());
            }
            return results;
        }
    }
}