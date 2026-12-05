extern alias noteapi;

using Microsoft.Azure.Cosmos;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PikaNoteAPI.Adapters.Database.Note.Repositories;
using Xunit;
using NoteDocument = noteapi::Pika.Domain.Notes.Data.Note;

namespace PikaNoteAPI.Tests;

public class NoteRepositoryTests
{
    [Fact]
    public async Task LiteralApostropheSearchUsesUnescapedParameterAndMandatoryBucketPredicate()
    {
        var container = new Mock<Container>();
        var iterator = new Mock<FeedIterator<NoteDocument>>();
        iterator.SetupGet(value => value.HasMoreResults).Returns(false);
        QueryDefinition? captured = null;
        container.Setup(value => value.GetItemQueryIterator<NoteDocument>(It.IsAny<QueryDefinition>(),
                It.IsAny<string>(), It.IsAny<QueryRequestOptions>()))
            .Callback<QueryDefinition, string, QueryRequestOptions>((definition, _, _) => captured = definition)
            .Returns(iterator.Object);
        var client = new Mock<CosmosClient>();
        client.Setup(value => value.GetContainer("database", "notes")).Returns(container.Object);
        var bucket = Guid.NewGuid().ToString();
        await new NoteRepository(client.Object, "database", "notes").SearchByNameAsync(bucket, "O'Brien", 20, 0, default);
        Assert.Contains("LOWER(c.bucketId) = @bucketId", captured!.QueryText);
        Assert.Equal("O'Brien", captured.GetQueryParameters().Single(value => value.Name == "@query").Value);
        Assert.Equal(bucket, captured.GetQueryParameters().Single(value => value.Name == "@bucketId").Value);
        Assert.DoesNotContain("O'Brien", captured.QueryText);
    }

    [Theory]
    [InlineData("note")]
    [InlineData("sheet")]
    public async Task NoteEditPersistsCurrentTimestampWithoutReplacingAttachments(string type)
    {
        var stored = JObject.Parse("""
            {
                "id": "note-id",
                "bucketId": "bucket-id",
                "timestamp": "2020-01-01T00:00:00Z",
                "attachments": [{ "id": "existing" }]
            }
            """);
        var attachments = stored["attachments"]!.DeepClone();
        var container = new Mock<Container>(MockBehavior.Strict);
        container.Setup(value => value.PatchItemAsync<NoteDocument>(
                "note-id", new PartitionKey("note-id"),
                It.IsAny<IReadOnlyList<PatchOperation>>(),
                It.Is<PatchItemRequestOptions>(options => options.FilterPredicate == "FROM c WHERE c.bucketId = \"bucket-id\""),
                It.IsAny<CancellationToken>()))
            .Callback<string, PartitionKey, IReadOnlyList<PatchOperation>, PatchItemRequestOptions, CancellationToken>(
                (_, _, operations, _, _) =>
                {
                    foreach (var operation in operations)
                    {
                        Assert.Equal(PatchOperationType.Set, operation.OperationType);
                        var serialized = JObject.Parse(JsonConvert.SerializeObject(operation));
                        stored[operation.Path.TrimStart('/')] = serialized["value"];
                    }
                })
            .ReturnsAsync(Mock.Of<ItemResponse<NoteDocument>>());
        var client = new Mock<CosmosClient>();
        client.Setup(value => value.GetContainer("database", "notes")).Returns(container.Object);
        var repository = new NoteRepository(client.Object, "database", "notes");
        var before = DateTime.UtcNow;

        await repository.UpdateNoteFieldsAsync("note-id", "bucket-id", "new-path", "Updated", type);

        var reloaded = stored.ToObject<NoteDocument>()!;
        Assert.InRange(reloaded.Timestamp, before, DateTime.UtcNow);
        Assert.Equal(DateTimeKind.Utc, reloaded.Timestamp.Kind);
        Assert.Equal("Updated", reloaded.HumanName);
        Assert.Equal("new-path", reloaded.MachineName);
        Assert.Equal(type, reloaded.Type);
        Assert.True(JToken.DeepEquals(attachments, stored["attachments"]));
        container.VerifyAll();
    }
}
