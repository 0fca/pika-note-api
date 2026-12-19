using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using PikaNoteAPI.Domain.Contract;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

public sealed record NoteAskScopeNote(NoteAskSnapshot Snapshot, string Hash);
public sealed record NoteAskCoverage(bool Complete, int Inspected, int Excluded, int Failed,
    IReadOnlyList<NoteAskScopeNote>? Scope = null);

public sealed record NoteAskSyncResult(string Status, bool More, int Inspected, int Indexed, int Current,
    int Excluded, int Failed, int RetryAfterSeconds);

public sealed class NoteAskIndexCoordinator(INoteAskMetadata metadata, ICoreNoteReader core,
    INoteAskIndex index, INoteAskExtractor extractor, IOptions<NoteAskOptions> options,
    ILogger<NoteAskIndexCoordinator>? logger = null)
{
    private static readonly Meter BackfillMeter = new("PikaNote.NoteAsk.Indexing");
    private static readonly Counter<long> BackfillDocuments = BackfillMeter.CreateCounter<long>("note_ask.index.documents");
    private static readonly Counter<long> BackfillBatches = BackfillMeter.CreateCounter<long>("note_ask.index.batches");

    private static void Count(string outcome) =>
        BackfillDocuments.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    private async Task<bool> Current(Guid bucketId, NoteAskSnapshot snapshot, CancellationToken ct) =>
        index is INoteAskSweepIndex sweep && snapshot.Note.IndexingEnabled != false
        && snapshot.Note.ContentMutationState == "ready"
        && Guid.TryParse(snapshot.Note.Id, out var noteId) && noteId != Guid.Empty
        && Guid.TryParse(snapshot.Note.BucketId, out var actualBucket) && actualBucket == bucketId
        && !string.IsNullOrEmpty(snapshot.Note.ContentRevision) && !string.IsNullOrEmpty(snapshot.ETag)
        && await sweep.IsCurrent(bucketId, noteId, snapshot.Note.ContentRevision, snapshot.ETag, snapshot.Note.HumanName, ct);

    // Called after an authorized ordinary note read. Use the bounded canonical reader
    // rather than the legacy read result; failure must not break the editor.
    public async Task IndexOpenedNote(string token, string id, string bucket, CancellationToken cancellationToken)
    {
        if (!options.Value.IndexEnabled || !options.Value.IndexOnRead ||
            !Guid.TryParse(bucket, out var bucketId) || bucketId == Guid.Empty ||
            !Guid.TryParse(id, out var noteId) || noteId == Guid.Empty) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.MutationIndexSeconds));
        try
        {
            var ct = deadline.Token;
            await core.Authorize(token, bucketId, ct);
            if (await core.Encryption(token, bucketId, ct) is null)
            {
                await index.Purge(bucketId, ct);
                return;
            }
            var snapshot = await metadata.Read(id, ct);
            if (snapshot == null || snapshot.Note.Id != id ||
                !Guid.TryParse(snapshot.Note.BucketId, out var actualBucket) || actualBucket != bucketId) return;
            if (await Current(bucketId, snapshot, ct)) return;
            await RefreshOne(token, bucketId, snapshot, ct);
        }
        catch (Exception exception)
        {
            logger?.LogWarning("NoteAsk read indexing deferred. ExceptionType={ExceptionType} SqlState={SqlState}",
                exception.GetType().Name, NoteAskDiagnostics.SqlState(exception));
        }
    }

    // One bounded request, no retained user token or detached work. The existing
    // progress cursor is shared with query fallback and protected by a sweep lease.
    public async Task<NoteAskSyncResult> Synchronize(string token, Guid bucketId, NoteAskCapacity capacity,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        NoteAskSyncResult Result(string status, bool more, int inspected = 0, int indexed = 0,
            int current = 0, int excluded = 0, int failed = 0)
        {
            BackfillBatches.Add(1, new KeyValuePair<string, object?>("outcome", status));
            return new(status, more, inspected, indexed, current, excluded, failed, settings.AutoBackfillCooldownSeconds);
        }
        if (!settings.IndexEnabled || !settings.AutoBackfillEnabled) return Result("disabled", false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.AutoBackfillBatchTimeoutSeconds));
        var ct = deadline.Token;
        using var timing = NoteAskDiagnostics.Measure("auto_backfill");
        await core.Authorize(token, bucketId, ct);
        if (!capacity.Backfill.Wait(0)) return Result("busy", true);
        try
        {
            if (await core.Encryption(token, bucketId, ct) is null)
            {
                await index.Purge(bucketId, ct);
                return Result("excluded", false);
            }
            await index.CheckSchema(ct);
            // Production must provide distributed coordination; do not silently crawl without it.
            if (index is not INoteAskSweepIndex sweep)
                throw new NoteAskException(503, "NOTE_ASK_SYNC_UNAVAILABLE", "Index synchronization is unavailable.");
            await using var lease = await sweep.TryAcquireSweep(bucketId, ct);
            if (lease == null) return Result("busy", true);
            var cursor = (await index.GetProgress(bucketId, ct))?.Cursor;
            int inspected = 0, indexed = 0, current = 0, excluded = 0, failed = 0, pages = 0;
            do
            {
                var page = await metadata.Page(bucketId, cursor, 1, ct);
                pages++;
                if (page.Notes.Count > 1)
                    throw new NoteAskException(502, "NOTE_ASK_INVALID_METADATA", "The metadata page exceeds its bound.");
                foreach (var snapshot in page.Notes)
                {
                    if (!Guid.TryParse(snapshot.Note.BucketId, out var actualBucket) || actualBucket != bucketId ||
                        !Guid.TryParse(snapshot.Note.Id, out var noteId) || noteId == Guid.Empty)
                        throw new NoteAskException(502, "NOTE_ASK_INVALID_METADATA", "Note metadata is invalid.");
                    inspected++;
                    if (snapshot.Note.IndexingEnabled == false)
                    {
                        await index.Invalidate(bucketId, noteId, ct);
                        excluded++; Count("excluded");
                    }
                    else if (await Current(bucketId, snapshot, ct)) { current++; Count("current"); }
                    else
                    {
                        try
                        {
                            if (await RefreshOne(token, bucketId, snapshot, ct) != null)
                            { indexed++; Count("indexed"); }
                            else { excluded++; Count("excluded"); }
                        }
                        catch (NoteAskException exception) when (exception.Status is 503 or 504)
                        { failed++; Count("failed"); }
                    }
                }
                if (cursor != null && page.Cursor == cursor)
                    throw new NoteAskException(502, "NOTE_ASK_INVALID_METADATA", "Metadata paging did not advance.");
                cursor = page.Cursor;
                await index.SaveProgress(bucketId, new(cursor, inspected, excluded, failed), ct);
            } while (cursor != null && inspected < settings.AutoBackfillBatchSize && pages < settings.MaximumScanPages);
            await core.Authorize(token, bucketId, ct);
            if (await core.Encryption(token, bucketId, ct) is null)
            {
                await index.Purge(bucketId, ct);
                return Result("excluded", false);
            }
            return Result(cursor == null ? "complete" : "progress", cursor != null, inspected, indexed, current, excluded, failed);
        }
        finally { capacity.Backfill.Release(); }
    }

    public static string Hash(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    // The successful Core write and completed Cosmos revision identify the submitted content.
    // Ask still verifies the actual canonical content/hash/chunk before using this derived evidence.
    public async Task IndexConfirmedMutation(string token, string id, string bucket, string revision,
        string content, CancellationToken cancellationToken)
    {
        if (!options.Value.IndexEnabled || !Guid.TryParse(bucket, out var bucketId) || bucketId == Guid.Empty
            || !Guid.TryParse(id, out var noteId) || noteId == Guid.Empty) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.MutationIndexSeconds));
        var ct = deadline.Token;
        using var timing = NoteAskDiagnostics.Measure("mutation_index");
        try
        {
            await core.Authorize(token, bucketId, ct);
            if (await core.Encryption(token, bucketId, ct) is null)
            {
                await index.Purge(bucketId, ct);
                return;
            }
            var snapshot = await metadata.Read(id, ct);
            if (snapshot == null || snapshot.Note.IndexingEnabled == false || snapshot.Note.ContentMutationState != "ready"
                || snapshot.Note.ContentRevision != revision || snapshot.Note.Id != id
                || !Guid.TryParse(snapshot.Note.BucketId, out var actualBucket) || actualBucket != bucketId
                || string.IsNullOrEmpty(snapshot.ETag) || string.IsNullOrEmpty(snapshot.Note.MachineName)
                || snapshot.Note.HumanName.Length > 160) return;
            var extraction = extractor.Extract(content, snapshot.Note.Type);
            if (!extraction.Complete || extraction.Chunks.Count == 0) return;
            // Recheck the revision and encryption immediately before publishing.
            await core.Authorize(token, bucketId, ct);
            if (await core.Encryption(token, bucketId, ct) is null)
            {
                await index.Purge(bucketId, ct);
                return;
            }
            var current = await metadata.Read(id, ct);
            if (current == null || !Same(snapshot, current)) return;
            await index.Activate(new(bucketId, noteId, revision, snapshot.ETag, Hash(content),
                snapshot.Note.HumanName, extraction.Chunks), ct);
            // Cross-store atomicity is not assumed. A concurrent mutation may leave stale
            // derived rows; candidate verification rejects them and backfill repairs them.
        }
        catch (Exception exception)
        {
            logger?.LogWarning("NoteAsk mutation indexing deferred. ExceptionType={ExceptionType} InnerType={InnerType} SqlState={SqlState}",
                exception.GetType().Name, exception.InnerException?.GetType().Name, NoteAskDiagnostics.SqlState(exception));
        }
    }

    public async Task<NoteAskCoverage> Refresh(string token, Guid bucketId, CancellationToken cancellationToken)
    {
        using var timing = NoteAskDiagnostics.Measure("refresh");
        await core.Authorize(token, bucketId, cancellationToken);
        var encrypted = await core.Encryption(token, bucketId, cancellationToken);
        if (encrypted is null)
        {
            await index.Purge(bucketId, cancellationToken);
            return new(false, 0, 1, 0);
        }
        using (NoteAskDiagnostics.Measure("schema")) await index.CheckSchema(cancellationToken);
        // Coordinate the shared cursor with automatic backfill across API replicas.
        await using var lease = index is INoteAskSweepIndex sweep
            ? await sweep.TryAcquireSweep(bucketId, cancellationToken) : null;
        if (index is INoteAskSweepIndex && lease == null) return new(false, 0, 0, 0);
        var progress = await index.GetProgress(bucketId, cancellationToken);
        // A saved continuation schedules work only; it never establishes current coverage.
        var cursor = progress?.Cursor;
        var inspected = 0;
        var excluded = 0;
        var failed = 0;
        var snapshots = new List<NoteAskSnapshot>();
        var scope = new List<NoteAskScopeNote>();
        var complete = cursor == null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pages = 0;
        do
        {
            pages++;
            NoteAskPage page;
            using (NoteAskDiagnostics.Measure("metadata_page"))
                page = await metadata.Page(bucketId, cursor, 1, cancellationToken);
            if (page.Notes.Count > 1)
                throw new NoteAskException(502, "NOTE_ASK_INVALID_METADATA", "The metadata page exceeds its bound.");
            foreach (var snapshot in page.Notes)
            {
                if (!seen.Add(snapshot.Note.Id)) { complete = false; continue; }
                inspected++;
                NoteAskScopeNote? refreshed;
                var dependencyFailed = false;
                try { refreshed = await RefreshOne(token, bucketId, snapshot, cancellationToken); }
                catch (NoteAskException exception) when (exception.Status is 503 or 504)
                {
                    failed++;
                    dependencyFailed = true;
                    refreshed = null;
                }
                if (refreshed == null)
                {
                    if (!dependencyFailed) excluded++;
                    complete = false;
                }
                else scope.Add(refreshed);
                snapshots.Add(snapshot);
            }
            cursor = page.Cursor;
            if (page.Notes.Count == 0 && cursor != null) complete = false;
            await index.SaveProgress(bucketId, new(cursor, inspected, excluded, failed), cancellationToken);
        } while (cursor != null && inspected < options.Value.RefreshBatchSize && pages < options.Value.MaximumScanPages);
        complete &= cursor == null;
        if (failed > 0 && failed == inspected)
            throw new NoteAskException(503, "NOTE_ASK_CONTENT_UNAVAILABLE", "Note content is unavailable.");
        if (complete)
        {
            // Enumerate again to catch additions/deletions/metadata changes during the sweep.
            var page = await metadata.Page(bucketId, null, options.Value.RefreshBatchSize + 1, cancellationToken);
            complete = page.Cursor == null && page.Notes.Count == snapshots.Count
                && page.Notes.Select(item => item.Note.Id).Distinct(StringComparer.Ordinal).Count() == snapshots.Count
                && page.Notes.All(current => snapshots.Any(previous => Same(previous, current)));
        }
        await core.Authorize(token, bucketId, cancellationToken);
        if (await core.Encryption(token, bucketId, cancellationToken) is null)
        {
            await index.Purge(bucketId, cancellationToken);
            complete = false;
        }
        return new(complete, inspected, excluded, failed, complete ? scope : null);
    }

    private async Task<NoteAskScopeNote?> RefreshOne(string token, Guid bucketId, NoteAskSnapshot snapshot, CancellationToken ct)
    {
        if (!Guid.TryParse(snapshot.Note.Id, out var noteId) || noteId == Guid.Empty
            || !Guid.TryParse(snapshot.Note.BucketId, out var noteBucket) || noteBucket != bucketId)
            throw new NoteAskException(502, "NOTE_ASK_INVALID_METADATA", "Note metadata is invalid.");
        if (snapshot.Note.IndexingEnabled == false || snapshot.Note.ContentMutationState is not (null or "ready"))
        {
            await index.Invalidate(bucketId, noteId, ct);
            return null;
        }
        try
        {
            var before = await metadata.Read(snapshot.Note.Id, ct);
            if (before == null || !Same(snapshot, before)) return null;
            string content;
            using (NoteAskDiagnostics.Measure("content_read"))
                content = await core.Content(token, bucketId, before.Note.MachineName, ct);
            var after = await metadata.Read(snapshot.Note.Id, ct);
            if (after == null || !Same(before, after)) return null;
            var extraction = extractor.Extract(content, after.Note.Type);
            if (!extraction.Complete || extraction.Chunks.Count == 0)
            {
                await index.Invalidate(bucketId, noteId, ct);
                return null;
            }
            if (after.Note.ContentMutationState == null)
            {
                var revision = Guid.NewGuid().ToString("D");
                if (!await metadata.AdoptLegacy(after, revision, ct)) return null;
                var adopted = await metadata.Read(after.Note.Id, ct);
                if (adopted == null || adopted.Note.ContentMutationState != "ready" ||
                    adopted.Note.ContentRevision != revision || adopted.Note.Id != after.Note.Id ||
                    adopted.Note.BucketId != after.Note.BucketId || adopted.Note.MachineName != after.Note.MachineName ||
                    adopted.Note.HumanName != after.Note.HumanName || adopted.Note.Type != after.Note.Type) return null;
                // Confirm canonical bytes again after adoption. A changed ETag still
                // makes request-local exhaustive coverage conservative.
                var confirmed = await core.Content(token, bucketId, adopted.Note.MachineName, ct);
                var latest = await metadata.Read(adopted.Note.Id, ct);
                if (Hash(confirmed) != Hash(content) || latest == null || !Same(adopted, latest)) return null;
                after = latest;
            }
            if (string.IsNullOrEmpty(after.Note.ContentRevision) || string.IsNullOrEmpty(after.ETag)) return null;
            if (after.Note.HumanName.Length > 160) return null;
            await core.Authorize(token, bucketId, ct);
            if (await core.Encryption(token, bucketId, ct) is null)
            {
                await index.Purge(bucketId, ct);
                return null;
            }
            var latestBeforeActivation = await metadata.Read(after.Note.Id, ct);
            if (latestBeforeActivation == null || !Same(after, latestBeforeActivation)) return null;
            var hash = Hash(content);
            await index.Activate(new(bucketId, noteId, after.Note.ContentRevision, after.ETag,
                hash, after.Note.HumanName, extraction.Chunks), ct);
            return new(after, hash);
        }
        catch (NoteAskException exception) when (exception.Status is 404 or 413 or 415
            || exception.Code == "NOTE_ASK_ENCRYPTED")
        {
            if (exception.Code == "NOTE_ASK_ENCRYPTED") await index.Purge(bucketId, ct);
            else await index.Invalidate(bucketId, noteId, ct);
            return null;
        }
    }

    public async Task<bool> VerifyCoverage(string token, Guid bucketId, IReadOnlyList<NoteAskScopeNote> scope,
        CancellationToken cancellationToken)
    {
        var page = await metadata.Page(bucketId, null, scope.Count + 1, cancellationToken);
        if (page.Cursor != null || page.Notes.Count != scope.Count
            || page.Notes.Select(item => item.Note.Id).Distinct(StringComparer.Ordinal).Count() != scope.Count) return false;
        foreach (var current in page.Notes)
        {
            var previous = scope.SingleOrDefault(item => item.Snapshot.Note.Id == current.Note.Id);
            if (previous == null || !Same(previous.Snapshot, current)) return false;
            string content;
            try { content = await core.Content(token, bucketId, current.Note.MachineName, cancellationToken); }
            catch (NoteAskException exception) when (exception.Status is 404 or 413 or 415
                || exception.Code == "NOTE_ASK_ENCRYPTED")
            {
                if (exception.Code == "NOTE_ASK_ENCRYPTED") await index.Purge(bucketId, cancellationToken);
                return false;
            }
            if (Hash(content) != previous.Hash) return false;
            var after = await metadata.Read(current.Note.Id, cancellationToken);
            if (after == null || !Same(current, after)) return false;
        }
        return true;
    }

    public async Task<bool> Verify(string token, NoteAskCandidate candidate, CancellationToken cancellationToken)
    {
        using var timing = NoteAskDiagnostics.Measure("candidate_verify");
        var snapshot = await metadata.Read(candidate.NoteId.ToString("D"), cancellationToken);
        if (snapshot?.Note.IndexingEnabled == false) return false;
        if (snapshot == null || snapshot.Note.ContentMutationState != "ready"
            || snapshot.Note.ContentRevision != candidate.Revision || snapshot.ETag != candidate.ETag
            || snapshot.Note.HumanName != candidate.Title
            || !Guid.TryParse(snapshot.Note.BucketId, out var bucket) || bucket != candidate.BucketId)
            return false;
        try
        {
            var content = await core.Content(token, candidate.BucketId, snapshot.Note.MachineName, cancellationToken);
            var current = await metadata.Read(candidate.NoteId.ToString("D"), cancellationToken);
            if (Hash(content) != candidate.Hash || current == null || !Same(snapshot, current)) return false;
            var extraction = extractor.Extract(content, current.Note.Type);
            return extraction.Complete && candidate.ChunkIndex >= 0 && candidate.ChunkIndex < extraction.Chunks.Count
                && extraction.Chunks[candidate.ChunkIndex] == candidate.Text;
        }
        catch (NoteAskException exception) when (exception.Status is 404 or 413 or 415
            || exception.Code == "NOTE_ASK_ENCRYPTED")
        {
            if (exception.Code == "NOTE_ASK_ENCRYPTED") await index.Purge(candidate.BucketId, cancellationToken);
            return false;
        }
    }

    // Historical answer text is not current evidence. Nevertheless, its original
    // Note scope must still be readable before another model may see that text.
    public async Task AuthorizeHistory(string token, Guid bucketId, IReadOnlyList<Guid> noteIds, CancellationToken ct)
    {
        await core.Authorize(token, bucketId, ct);
        if (await core.Encryption(token, bucketId, ct) is null)
            throw new NoteAskException(403, "NOTE_HISTORY_DENIED", "Workspace history is unavailable.");
        foreach (var id in noteIds)
        {
            var snapshot = await metadata.Read(id.ToString("D"), ct);
            if (snapshot == null || snapshot.Note.IndexingEnabled == false ||
                snapshot.Note.ContentMutationState != "ready" ||
                !Guid.TryParse(snapshot.Note.Id, out var actualId) || actualId != id ||
                !Guid.TryParse(snapshot.Note.BucketId, out var bucket) || bucket != bucketId ||
                string.IsNullOrWhiteSpace(snapshot.Note.MachineName))
                throw new NoteAskException(403, "NOTE_HISTORY_DENIED", "Workspace history is unavailable.");
            // The canonical reader performs the current-user storage authorization.
            // Discard the body and never expose it to this endpoint's caller.
            _ = await core.Content(token, bucketId, snapshot.Note.MachineName, ct);
            var current = await metadata.Read(id.ToString("D"), ct);
            if (current == null || !Same(snapshot, current))
                throw new NoteAskException(403, "NOTE_HISTORY_DENIED", "Workspace history is unavailable.");
        }
        await core.Authorize(token, bucketId, ct);
        if (await core.Encryption(token, bucketId, ct) is null)
            throw new NoteAskException(403, "NOTE_HISTORY_DENIED", "Workspace history is unavailable.");
    }

    private static bool Same(NoteAskSnapshot left, NoteAskSnapshot right) =>
        left.Note.Id == right.Note.Id && left.Note.BucketId == right.Note.BucketId && left.ETag == right.ETag
        && left.Note.ContentRevision == right.Note.ContentRevision
        && left.Note.ContentMutationState == right.Note.ContentMutationState
        && left.Note.MachineName == right.Note.MachineName && left.Note.HumanName == right.Note.HumanName
        && left.Note.Type == right.Note.Type
        && left.Note.IndexingEnabled == right.Note.IndexingEnabled;
}
