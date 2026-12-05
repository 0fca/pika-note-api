extern alias noteapi;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Moq;
using PikaNoteAPI.Adapters.Database.Note.Repositories;
using PikaNoteAPI.Domain;
using PikaNoteAPI.Infrastructure.Adapters.Http.Repositories;
using PikaNoteAPI.Infrastructure.Services.Security;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using Xunit;
using Note = noteapi::Pika.Domain.Notes.Data.Note;

namespace PikaNoteAPI.Tests;

public sealed class NoteSearchAuthorizationTests
{
    [Theory]
    [InlineData(false, 403)]
    [InlineData(null, 503)]
    public async Task SearchAndListingPreauthorizeBeforeAnyMetadataRead(bool? allowed, int status)
    {
        var bucket = Guid.NewGuid();
        var repository = new Mock<INoteRepository>(MockBehavior.Strict);
        var security = new Mock<ISecurityService>();
        security.Setup(value => value.HasNotesAccess("user", It.IsAny<Dictionary<Guid, Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(allowed.HasValue ? new() { [bucket] = allowed.Value } : new Dictionary<Guid, bool>());
        var notes = Create(repository, security);
        var search = await Assert.ThrowsAsync<NoteAskException>(() => notes.SearchNotes("user", bucket.ToString(), "*", 20, 1, default));
        var list = await Assert.ThrowsAsync<NoteAskException>(() => notes.GetNotesAsUser("user", bucket.ToString(), 0, 10, 0, default));
        Assert.Equal(status, search.Status);
        Assert.Equal(status, list.Status);
        Assert.Empty(repository.Invocations);
    }

    [Fact]
    public async Task MissingCandidateAuthorizationFailsClosedAfterSuccessfulPrecheck()
    {
        var bucket = Guid.NewGuid();
        var note = new Note();
        note.GenerateId();
        note.UpdateBucketId(bucket.ToString());
        var repository = new Mock<INoteRepository>();
        repository.Setup(value => value.SearchByNameAsync(bucket.ToString(), "*", 20, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { note });
        var security = new Mock<ISecurityService>();
        security.Setup(value => value.HasNotesAccess("user", It.IsAny<Dictionary<Guid, Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Dictionary<Guid, Guid> map, CancellationToken _) =>
                map.ContainsKey(bucket) ? new() { [bucket] = true } : new Dictionary<Guid, bool>());
        var error = await Assert.ThrowsAsync<NoteAskException>(() => Create(repository, security).SearchNotes(
            "user", bucket.ToString(), "*", 20, 1, default));
        Assert.Equal(503, error.Status);
    }

    [Fact]
    public async Task DateFilterNeverRequeriesGlobalMetadata()
    {
        var repository = new Mock<INoteRepository>(MockBehavior.Strict);
        var notes = Create(repository, new Mock<ISecurityService>());
        var note = new Note();
        Assert.Single(await notes.FindByDate(note.Timestamp, new[] { note }));
        Assert.Empty(repository.Invocations);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(101, 1)]
    [InlineData(20, 0)]
    [InlineData(100, int.MaxValue)]
    public async Task InvalidSearchBoundsNeverReachAuthorizationOrMetadata(int size, int page)
    {
        var repository = new Mock<INoteRepository>(MockBehavior.Strict);
        var security = new Mock<ISecurityService>(MockBehavior.Strict);
        var error = await Assert.ThrowsAsync<NoteAskException>(() => Create(repository, security).SearchNotes(
            "user", Guid.NewGuid().ToString(), "*", size, page, default));
        Assert.Equal(400, error.Status);
        Assert.Empty(repository.Invocations);
        Assert.Empty(security.Invocations);
    }

    private static Notes Create(Mock<INoteRepository> repository, Mock<ISecurityService> security)
    {
        var notes = new Notes(repository.Object, Mock.Of<INoteFileRepository>(), new EphemeralDataProtectionProvider(),
            new ConfigurationBuilder().Build());
        notes.ConfigureSecurityService(security.Object);
        return notes;
    }
}
