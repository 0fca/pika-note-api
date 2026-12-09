using Npgsql;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Infrastructure.Adapters.Database.NoteAsk;
using Xunit;

namespace PikaNoteAPI.Tests;

// Requires a disposable synthetic PostgreSQL cluster, not a shared service.
// NOTE_ASK_TEST_POSTGRES must select a note_ask_test_* bootstrap database and
// a test identity with CREATEDB. Every test owns and drops its own database.
// Without configuration these integration cases are explicitly skipped.
[Trait("Category", "PostgreSQL")]
public sealed class NoteAskPostgresTests : IAsyncLifetime
{
    private readonly string database = "note_ask_test_" + Guid.NewGuid().ToString("N");
    private NpgsqlDataSource bootstrap = null!;
    private NpgsqlDataSource source = null!;
    private PostgresNoteAskIndex index = null!;
    private readonly Guid bucket = Guid.NewGuid();
    private static CancellationToken Ct => CancellationToken.None;

    public async Task InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("NOTE_ASK_TEST_POSTGRES");
        Assert.False(string.IsNullOrWhiteSpace(connectionString),
            "NOTE_ASK_TEST_POSTGRES must remain configured throughout the real PostgreSQL test run.");
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        Assert.StartsWith("note_ask_test_", settings.Database);
        bootstrap = NpgsqlDataSource.Create(settings.ConnectionString);
        await using (var create = bootstrap.CreateCommand($"CREATE DATABASE \"{database}\""))
            await create.ExecuteNonQueryAsync();
        settings.Database = database;
        source = NpgsqlDataSource.Create(settings.ConnectionString);
        index = new PostgresNoteAskIndex(source);
        await Assert.ThrowsAsync<InvalidOperationException>(() => index.CheckSchema(Ct));
        await Migrate();
    }

    public async Task DisposeAsync()
    {
        if (source is not null) await source.DisposeAsync();
        if (bootstrap is not null)
        {
            await using var drop = bootstrap.CreateCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
            await bootstrap.DisposeAsync();
        }
    }

    [NoteAskPostgresFact]
    public async Task MigrationIsIdempotentAndUnknownVersionsAreRejected()
    {
        await ApplyV2();
        await index.CheckSchema(Ct);
        await Execute("UPDATE note_ask.schema_version SET version = 3");
        await Assert.ThrowsAsync<InvalidOperationException>(() => index.CheckSchema(Ct));
        await Assert.ThrowsAsync<PostgresException>(ApplyV2);
        await Execute("UPDATE note_ask.schema_version SET version = 2");
        await Execute("DELETE FROM note_ask.schema_version");
        await Assert.ThrowsAsync<InvalidOperationException>(() => index.CheckSchema(Ct));
        await Assert.ThrowsAsync<PostgresException>(ApplyV2);
    }

    [NoteAskPostgresFact]
    public async Task SearchIsBucketScopedBoundedWeightedAndSupportsOrFallback()
    {
        var titleMatch = Document(bucket, "WireGuard", "network configuration");
        await index.Activate(titleMatch, Ct);
        await index.Activate(Document(bucket, "network", "WireGuard configuration"), Ct);
        await index.Activate(Document(Guid.NewGuid(), "WireGuard", "secret outside bucket"), Ct);
        for (var number = 0; number < 18; number++)
            await index.Activate(Document(bucket, "network", "WireGuard routing"), Ct);
        var results = await index.Search(bucket, "WireGuard", ["WireGuard"], 100, Ct);
        Assert.Equal(16, results.Count);
        Assert.All(results, candidate => Assert.Equal(bucket, candidate.BucketId));
        Assert.Equal(titleMatch.NoteId, results[0].NoteId);
        Assert.True(results[0].Rank > results[1].Rank);
        var fallback = await index.Search(bucket, "WireGuard impossibletoken", ["WireGuard", "impossibletoken"], 3, Ct);
        Assert.Equal(3, fallback.Count);
        Assert.Empty(await index.Search(bucket, "'; DROP TABLE note_ask.document; --",
            ["impossibletoken' OR 1=1 --"], 16, Ct));
        await index.CheckSchema(Ct);
        await using (var corpus = source.CreateCommand("""
            INSERT INTO note_ask.document
                (bucket_id, note_id, content_revision, metadata_etag, content_hash, content_version,
                 title, state, index_version, extraction_complete, chunk_count)
            SELECT @bucket, gen_random_uuid(), '1', 'synthetic', 'synthetic', gen_random_uuid(),
                   'synthetic index corpus', 'ready', 2, true, 1
            FROM generate_series(1, 4096);
            INSERT INTO note_ask.chunk
                (bucket_id, note_id, content_version, chunk_index, plain_text, search_vector)
            SELECT bucket_id, note_id, content_version, 0, 'unrelated gardening corpus',
                   to_tsvector('simple', 'unrelated gardening corpus')
            FROM note_ask.document WHERE bucket_id = @bucket AND title = 'synthetic index corpus';
            """))
        {
            corpus.Parameters.AddWithValue("bucket", bucket);
            await corpus.ExecuteNonQueryAsync();
        }
        await Execute("VACUUM (ANALYZE) note_ask.chunk");
        await using var connection = await source.OpenConnectionAsync();
        await using var explain = new NpgsqlCommand("""
            EXPLAIN SELECT * FROM note_ask.chunk
            WHERE bucket_id = @bucket AND search_vector @@ websearch_to_tsquery('simple', @query)
            """, connection);
        explain.Parameters.AddWithValue("bucket", bucket);
        explain.Parameters.AddWithValue("query", "WireGuard");
        await using var reader = await explain.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
        Assert.Contains(lines, line => line.Contains("chunk_search_vector_gin"));
    }

    [NoteAskPostgresFact]
    public async Task LexicalKeysNormalizeUnicodeWithoutChangingEvidence()
    {
        const string original = "Zaz\u0307o\u0301łc\u0301";
        await index.Activate(Document(bucket, "Polish", original), Ct);
        var candidate = Assert.Single(await index.Search(bucket, "Zażółć", ["Zażółć"], 16, Ct));
        Assert.Equal(original, candidate.Text);
    }

    [NoteAskPostgresFact]
    public Task TechnicalTermsPreserveCppPunctuationAndBoundaries() =>
        VerifyTechnicalTerm("C++", "C programming C+++ XC++");

    [NoteAskPostgresFact]
    public Task TechnicalTermsPreserveDotNetPunctuationAndBoundaries() =>
        VerifyTechnicalTerm(".NET", "NET network X.NET");

    [NoteAskPostgresFact]
    public Task TechnicalTermsPreserveHyphenatedPunctuationAndBoundaries() =>
        VerifyTechnicalTerm("alpha-beta", "alpha beta alpha-betas");

    private async Task VerifyTechnicalTerm(string term, string unrelated)
    {
        var correct = Document(bucket, "technical notes", $"X{term} is unrelated; use {term} for this project.");
        await index.Activate(correct, Ct);
        await index.Activate(Document(bucket, "unrelated", unrelated), Ct);
        var results = await index.Search(bucket, term, [term, term.ToUpperInvariant()], 16, Ct);
        Assert.Equal(correct.NoteId, Assert.Single(results).NoteId);
    }

    [NoteAskPostgresFact]
    public async Task ReplacementRollbackAndConcurrentActivationNeverExposePartialVersions()
    {
        var original = Document(bucket, "original", "WireGuard old");
        await index.Activate(original, Ct);
        await Execute("""
            CREATE FUNCTION note_ask.reject_test_chunk() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.plain_text = 'reject synthetic chunk' THEN RAISE EXCEPTION 'synthetic failure'; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER reject_test_chunk BEFORE INSERT ON note_ask.chunk
            FOR EACH ROW EXECUTE FUNCTION note_ask.reject_test_chunk()
            """);
        var failed = original with { Revision = "2", Chunks = ["WireGuard new", "reject synthetic chunk"] };
        await Assert.ThrowsAsync<PostgresException>(() => index.Activate(failed, Ct));
        Assert.Equal("1", Assert.Single(await index.Search(bucket, "WireGuard", ["WireGuard"], 16, Ct)).Revision);
        var second = original with { Revision = "2", Title = "replacement", Chunks = ["WireGuard second", "WireGuard other"] };
        var third = original with { Revision = "3", Chunks = ["WireGuard third"] };
        async Task Observe()
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var snapshot = await index.Search(bucket, "WireGuard", ["WireGuard"], 16, Ct);
                var revision = Assert.Single(snapshot.Select(candidate => candidate.Revision).Distinct());
                Assert.Equal(revision == "2" ? 2 : 1, snapshot.Count);
            }
        }
        await Task.WhenAll(index.Activate(second, Ct), index.Activate(third, Ct), Observe());
        var active = await index.Search(bucket, "WireGuard", ["WireGuard"], 16, Ct);
        Assert.Single(active.Select(candidate => candidate.Revision).Distinct());
        Assert.True(active.Count == (active[0].Revision == "2" ? 2 : 1));
        await Execute("UPDATE note_ask.document SET state = 'pending'");
        Assert.Empty(await index.Search(bucket, "WireGuard", ["WireGuard"], 16, Ct));
        await Execute("UPDATE note_ask.document SET state = 'ready'; DELETE FROM note_ask.chunk WHERE chunk_index = 0");
        Assert.Empty(await index.Search(bucket, "WireGuard", ["WireGuard"], 16, Ct));
    }

    [NoteAskPostgresFact]
    public async Task DatabaseConstraintsEnforceBoundsVersionsAndCompositeForeignKeys()
    {
        var document = Document(bucket, "valid", "WireGuard valid");
        await index.Activate(document, Ct);
        foreach (var mutation in new[]
        {
            "UPDATE note_ask.document SET title = repeat('x', 161)",
            "UPDATE note_ask.chunk SET plain_text = repeat('x', 1201)",
            "UPDATE note_ask.document SET extraction_complete = false",
            "UPDATE note_ask.document SET state = 'unknown'",
            "UPDATE note_ask.document SET index_version = 1",
            "UPDATE note_ask.chunk SET bucket_id = gen_random_uuid()",
            "UPDATE note_ask.chunk SET content_version = gen_random_uuid()",
            "UPDATE note_ask.chunk SET chunk_index = -1",
            "INSERT INTO note_ask.chunk SELECT * FROM note_ask.chunk"
        })
            await Assert.ThrowsAsync<PostgresException>(() => Execute(mutation));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            index.Activate(document with { Chunks = ["valid", new string('x', 1201)] }, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => index.Search(Guid.Empty, "x", ["x"], 1, Ct));
        Assert.Single(await index.Search(bucket, "WireGuard", ["WireGuard"], 16, Ct));
    }

    [NoteAskPostgresFact]
    public async Task InvalidateAndPurgeDeleteOnlyTheirScopeAndProgressRoundTrips()
    {
        var otherBucket = Guid.NewGuid();
        var first = Document(bucket, "WireGuard", "routing");
        await index.Activate(first, Ct);
        await index.Activate(Document(bucket, "WireGuard", "configuration"), Ct);
        await index.Activate(Document(otherBucket, "WireGuard", "other bucket"), Ct);
        var progress = new NoteAskProgress("synthetic-cursor", 8, 2, 1);
        await index.SaveProgress(bucket, progress, Ct);
        Assert.Equal(progress, await index.GetProgress(bucket, Ct));
        await index.SaveProgress(bucket, progress with { Cursor = null }, Ct);
        Assert.Null((await index.GetProgress(bucket, Ct))!.Cursor);
        await index.SaveProgress(otherBucket, progress, Ct);
        await index.Invalidate(bucket, first.NoteId, Ct);
        Assert.Single(await index.Search(bucket, "WireGuard", ["WireGuard"], 16, Ct));
        await index.Purge(bucket, Ct);
        Assert.Empty(await index.Search(bucket, "WireGuard", ["WireGuard"], 16, Ct));
        Assert.Null(await index.GetProgress(bucket, Ct));
        Assert.Single(await index.Search(otherBucket, "WireGuard", ["WireGuard"], 16, Ct));
        Assert.Equal(progress, await index.GetProgress(otherBucket, Ct));
    }

    public sealed class NoteAskPostgresFactAttribute : FactAttribute
    {
        public NoteAskPostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NOTE_ASK_TEST_POSTGRES")))
                Skip = "Set NOTE_ASK_TEST_POSTGRES to an isolated synthetic PostgreSQL database to run this integration test.";
        }
    }

    private static NoteAskDocument Document(Guid bucketId, string title, params string[] chunks) =>
        new(bucketId, Guid.NewGuid(), "1", "\"synthetic-etag\"", "synthetic-hash", title, chunks);

    private async Task Migrate()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PikaNoteAPI.csproj")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var sql = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "docs", "migrations", "001-note-ask.sql"));
        await Execute(sql);
        await ApplyV2();
    }

    private async Task ApplyV2()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PikaNoteAPI.csproj")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        await Execute(await File.ReadAllTextAsync(Path.Combine(directory.FullName, "docs", "migrations", "002-note-ask-sanitized.sql")));
    }

    private async Task Execute(string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
