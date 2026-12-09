using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using PikaNoteAPI.Domain.Contract;

namespace PikaNoteAPI.Infrastructure.Adapters.Database.NoteAsk;

public sealed class PostgresNoteAskIndex(NpgsqlDataSource dataSource) : INoteAskIndex, INoteAskSweepIndex
{
    public async Task<IAsyncDisposable?> TryAcquireSweep(Guid bucketId, CancellationToken ct)
    {
        RequireBucket(bucketId);
        var connection = await dataSource.OpenConnectionAsync(ct);
        NpgsqlTransaction? transaction = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(ct);
            // Separate lock namespace from document mutation locks. All refresh callers
            // share this lease; no session-level locks survive connection pooling.
            await using var command = Command(
                "SELECT pg_try_advisory_xact_lock(hashtextextended(@bucket::text, 610017002))",
                connection, transaction, bucketId);
            if ((bool)(await command.ExecuteScalarAsync(ct))!)
                return new SweepLease(connection, transaction);
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
            return null;
        }
        catch
        {
            try { if (transaction != null) await transaction.DisposeAsync(); }
            finally { await connection.DisposeAsync(); }
            throw;
        }
    }

    private sealed class SweepLease(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await transaction.DisposeAsync(); }
            finally { await connection.DisposeAsync(); }
        }
    }

    public async Task<bool> IsCurrent(Guid bucketId, Guid noteId, string revision, string etag, string title, CancellationToken ct)
    {
        RequireBucket(bucketId);
        await using var command = dataSource.CreateCommand("""
            SELECT EXISTS (
                SELECT 1 FROM note_ask.document d
                WHERE d.bucket_id = @bucket AND d.note_id = @note
                    AND d.content_revision = @revision AND d.metadata_etag = @etag AND d.title = @title
                    AND d.state = 'ready' AND d.index_version = 2 AND d.extraction_complete
                    AND d.chunk_count = (SELECT count(*) FROM note_ask.chunk c
                        WHERE c.bucket_id = d.bucket_id AND c.note_id = d.note_id
                          AND c.content_version = d.content_version))
            """);
        command.Parameters.AddWithValue("bucket", bucketId);
        command.Parameters.AddWithValue("note", noteId);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.AddWithValue("etag", etag);
        command.Parameters.AddWithValue("title", title);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task CheckSchema(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var exists = new NpgsqlCommand("SELECT to_regclass('note_ask.schema_version') IS NOT NULL", connection);
        if (!(bool)(await exists.ExecuteScalarAsync(cancellationToken))!)
            throw new InvalidOperationException("Apply the explicit note_ask version 2 migration before enabling the index.");
        await using var version = new NpgsqlCommand("""
            SELECT count(*) = 1 AND coalesce(bool_and(version = 2), false)
            FROM note_ask.schema_version
            """, connection);
        if (!(bool)(await version.ExecuteScalarAsync(cancellationToken))!)
            throw new InvalidOperationException("Unsupported note_ask schema version.");
        // Validate the columns used by the adapter without modifying the schema.
        await using var shape = new NpgsqlCommand("""
            SELECT d.bucket_id, d.note_id, d.content_revision, d.metadata_etag,
                   d.content_hash, d.content_version, d.title, d.state, d.indexed_at,
                   d.index_version, d.extraction_complete, d.chunk_count,
                   c.chunk_index, c.plain_text, c.search_vector,
                   p.cursor, p.inspected, p.excluded, p.failed
            FROM note_ask.document d
            LEFT JOIN note_ask.chunk c USING (bucket_id, note_id, content_version)
            LEFT JOIN note_ask.progress p USING (bucket_id)
            WHERE false
            """, connection);
        await shape.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task Activate(NoteAskDocument document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        RequireBucket(document.BucketId);
        if (document.NoteId == Guid.Empty || !Bounded(document.Revision, 256) ||
            !Bounded(document.ETag, 512) || !Bounded(document.Hash, 128) ||
            document.Title is null || document.Title.Length > 160 || document.Title.Contains('\0') ||
            document.Chunks is null || document.Chunks.Count is < 1 or > 2048 ||
            document.Chunks.Any(chunk => !Bounded(chunk, 1200)))
            throw new ArgumentException("The complete document exceeds the index bounds.", nameof(document));

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockBucket(connection, transaction, document.BucketId, cancellationToken);
        await using (var delete = Command("""
            DELETE FROM note_ask.document WHERE bucket_id = @bucket AND note_id = @note
            """, connection, transaction, document.BucketId))
        {
            delete.Parameters.AddWithValue("note", document.NoteId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        var contentVersion = Guid.NewGuid();
        await using (var insert = Command("""
            INSERT INTO note_ask.document
                (bucket_id, note_id, content_revision, metadata_etag, content_hash,
                 content_version, title, state, index_version, extraction_complete, chunk_count)
            VALUES (@bucket, @note, @revision, @etag, @hash, @version, @title, 'staged', 2, false, @count)
            """, connection, transaction, document.BucketId))
        {
            insert.Parameters.AddWithValue("note", document.NoteId);
            insert.Parameters.AddWithValue("revision", document.Revision);
            insert.Parameters.AddWithValue("etag", document.ETag);
            insert.Parameters.AddWithValue("hash", document.Hash);
            insert.Parameters.AddWithValue("version", contentVersion);
            insert.Parameters.AddWithValue("title", document.Title);
            insert.Parameters.AddWithValue("count", document.Chunks.Count);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var chunks = Command("""
            INSERT INTO note_ask.chunk
                (bucket_id, note_id, content_version, chunk_index, plain_text, search_vector)
            SELECT @bucket, @note, @version, (ordinality - 1)::integer, body,
                setweight(to_tsvector('simple', normalize(@title, NFC)), 'A') ||
                setweight(to_tsvector('simple', normalize(body, NFC)), 'B')
            FROM unnest(@chunks::text[]) WITH ORDINALITY AS input(body, ordinality)
            """, connection, transaction, document.BucketId))
        {
            chunks.Parameters.AddWithValue("note", document.NoteId);
            chunks.Parameters.AddWithValue("version", contentVersion);
            chunks.Parameters.AddWithValue("title", document.Title);
            chunks.Parameters.AddWithValue("chunks", NpgsqlDbType.Array | NpgsqlDbType.Text, document.Chunks.ToArray());
            await chunks.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var activate = Command("""
            UPDATE note_ask.document SET state = 'ready', extraction_complete = true, indexed_at = now()
            WHERE bucket_id = @bucket AND note_id = @note AND content_version = @version
            """, connection, transaction, document.BucketId))
        {
            activate.Parameters.AddWithValue("note", document.NoteId);
            activate.Parameters.AddWithValue("version", contentVersion);
            await activate.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public Task Invalidate(Guid bucketId, Guid noteId, CancellationToken cancellationToken) =>
        Delete(bucketId, noteId, cancellationToken);

    public Task Purge(Guid bucketId, CancellationToken cancellationToken) =>
        Delete(bucketId, null, cancellationToken);

    private async Task Delete(Guid bucketId, Guid? noteId, CancellationToken cancellationToken)
    {
        RequireBucket(bucketId);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockBucket(connection, transaction, bucketId, cancellationToken);
        await using var delete = Command(noteId.HasValue
            ? "DELETE FROM note_ask.document WHERE bucket_id = @bucket AND note_id = @note"
            : "DELETE FROM note_ask.document WHERE bucket_id = @bucket",
            connection, transaction, bucketId);
        if (noteId.HasValue) delete.Parameters.AddWithValue("note", noteId.Value);
        await delete.ExecuteNonQueryAsync(cancellationToken);
        if (!noteId.HasValue)
        {
            await using var progress = Command("DELETE FROM note_ask.progress WHERE bucket_id = @bucket",
                connection, transaction, bucketId);
            await progress.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<NoteAskCandidate>> Search(Guid bucketId, string query,
        IReadOnlyList<string> terms, int limit, CancellationToken cancellationToken)
    {
        RequireBucket(bucketId);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(terms);
        if (query.Length > 2000 || query.Contains('\0') || terms.Count > 32 ||
            terms.Any(term => !Bounded(term, 160)))
            throw new ArgumentException("The lexical query exceeds the index bounds.");
        if (limit <= 0 || (string.IsNullOrWhiteSpace(query) && terms.Count == 0))
            return Array.Empty<NoteAskCandidate>();

        await using var command = dataSource.CreateCommand("""
            WITH queries AS (
                SELECT websearch_to_tsquery('simple', @query) AS primary_query,
                    coalesce((SELECT string_agg('(' || plainto_tsquery('simple', term)::text || ')', ' | ')
                        FROM unnest(@terms::text[]) AS input(term)
                        WHERE numnode(plainto_tsquery('simple', term)) > 0), '')::tsquery AS fallback_query
            )
            SELECT d.bucket_id, d.note_id, d.content_revision, d.metadata_etag, d.content_hash,
                   d.title, c.plain_text, c.chunk_index,
                   (greatest(ts_rank_cd(c.search_vector, q.primary_query),
                             ts_rank_cd(c.search_vector, q.fallback_query)) + exact.matches * 0.2)::double precision AS rank
            FROM note_ask.document d
            JOIN note_ask.chunk c USING (bucket_id, note_id, content_version)
            CROSS JOIN queries q
            CROSS JOIN LATERAL (
                SELECT count(*) AS matches FROM unnest(@technical::text[]) AS input(term)
                WHERE EXISTS (
                    SELECT 1 FROM (VALUES (lower(normalize(d.title, NFC))),
                                          (lower(normalize(c.plain_text, NFC)))) AS fields(value)
                    CROSS JOIN LATERAL generate_series(1, char_length(fields.value)) AS positions(start)
                    WHERE strpos(fields.value, term) > 0
                      AND substring(fields.value FROM positions.start FOR char_length(term)) = term
                      AND (positions.start = 1 OR substring(fields.value FROM positions.start - 1 FOR 1) !~ '[[:alnum:]_+#-]')
                      AND (positions.start + char_length(term) > char_length(fields.value)
                           OR substring(fields.value FROM positions.start + char_length(term) FOR 1) !~ '[[:alnum:]_+#-]')
                )
            ) exact
            WHERE d.bucket_id = @bucket AND c.bucket_id = @bucket
              AND d.state = 'ready' AND d.extraction_complete AND d.index_version = 2
              AND d.chunk_count = (SELECT count(*) FROM note_ask.chunk complete
                    WHERE complete.bucket_id = @bucket AND complete.note_id = d.note_id
                      AND complete.content_version = d.content_version)
              AND ((cardinality(@technical::text[]) > 0 AND exact.matches > 0) OR
                  (cardinality(@technical::text[]) < cardinality(@terms::text[])
                   AND (c.search_vector @@ q.primary_query OR c.search_vector @@ q.fallback_query))
                  OR (cardinality(@technical::text[]) = 0 AND c.search_vector @@ q.primary_query))
            ORDER BY rank DESC, d.note_id, c.chunk_index
            LIMIT @limit
            """);
        var lexicalTerms = terms.Select(term => term.Normalize(NormalizationForm.FormC).ToLowerInvariant())
            .Distinct().ToArray();
        command.Parameters.AddWithValue("bucket", bucketId);
        command.Parameters.AddWithValue("query", query.Normalize(NormalizationForm.FormC));
        command.Parameters.AddWithValue("terms", NpgsqlDbType.Array | NpgsqlDbType.Text, lexicalTerms);
        command.Parameters.AddWithValue("technical", NpgsqlDbType.Array | NpgsqlDbType.Text,
            lexicalTerms.Where(term => term.Any(character => !char.IsLetterOrDigit(character))).ToArray());
        command.Parameters.AddWithValue("limit", Math.Min(limit, 16));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<NoteAskCandidate>(Math.Min(limit, 16));
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetInt32(7), reader.GetDouble(8)));
        return result;
    }

    public async Task<NoteAskProgress?> GetProgress(Guid bucketId, CancellationToken cancellationToken)
    {
        RequireBucket(bucketId);
        await using var command = dataSource.CreateCommand("""
            SELECT cursor, inspected, excluded, failed FROM note_ask.progress WHERE bucket_id = @bucket
            """);
        command.Parameters.AddWithValue("bucket", bucketId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new NoteAskProgress(reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3))
            : null;
    }

    public async Task SaveProgress(Guid bucketId, NoteAskProgress progress, CancellationToken cancellationToken)
    {
        RequireBucket(bucketId);
        ArgumentNullException.ThrowIfNull(progress);
        if (progress.Cursor?.Length > 16384 || progress.Cursor?.Contains('\0') == true ||
            progress.Inspected < 0 || progress.Excluded < 0 ||
            progress.Failed < 0 || (long)progress.Excluded + progress.Failed > progress.Inspected)
            throw new ArgumentException("Invalid refresh progress.", nameof(progress));
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockBucket(connection, transaction, bucketId, cancellationToken);
        await using var command = Command("""
            INSERT INTO note_ask.progress (bucket_id, cursor, inspected, excluded, failed)
            VALUES (@bucket, @cursor, @inspected, @excluded, @failed)
            ON CONFLICT (bucket_id) DO UPDATE SET cursor = excluded.cursor,
                inspected = excluded.inspected, excluded = excluded.excluded, failed = excluded.failed
            """, connection, transaction, bucketId);
        command.Parameters.AddWithValue("cursor", NpgsqlDbType.Text, (object?)progress.Cursor ?? DBNull.Value);
        command.Parameters.AddWithValue("inspected", progress.Inspected);
        command.Parameters.AddWithValue("excluded", progress.Excluded);
        command.Parameters.AddWithValue("failed", progress.Failed);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static bool Bounded(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && !value.Contains('\0');

    private static void RequireBucket(Guid bucketId)
    {
        if (bucketId == Guid.Empty) throw new ArgumentException("A bucket is required.", nameof(bucketId));
    }

    private static NpgsqlCommand Command(string sql, NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid bucketId)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("bucket", bucketId);
        return command;
    }

    private static async Task LockBucket(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid bucketId, CancellationToken cancellationToken)
    {
        // Serialize mutations within a bucket so purge/invalidation cannot interleave activation.
        await using var command = Command(
            "SELECT pg_advisory_xact_lock(hashtextextended(@bucket::text, 0))",
            connection, transaction, bucketId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
