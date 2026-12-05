using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using PikaNoteAPI.Domain.Contract;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

public sealed record NoteAskScopeNote(NoteAskSnapshot Snapshot, string Hash);
public sealed record NoteAskCoverage(bool Complete, int Inspected, int Excluded, int Failed,
    IReadOnlyList<NoteAskScopeNote>? Scope = null);

public sealed class NoteAskIndexCoordinator(INoteAskMetadata metadata, ICoreNoteReader core,
    INoteAskIndex index, INoteAskExtractor extractor, IOptions<NoteAskOptions> options)
{
    public static string Hash(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    public async Task<NoteAskCoverage> Refresh(string token, Guid bucketId, CancellationToken cancellationToken)
    {
        await core.Authorize(token, bucketId, cancellationToken);
        var encrypted = await core.Encryption(token, bucketId, cancellationToken);
        if (encrypted != false)
        {
            await index.Purge(bucketId, cancellationToken);
            return new(false, 0, 1, 0);
        }
        await index.CheckSchema(cancellationToken);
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
            var page = await metadata.Page(bucketId, cursor,
                1, cancellationToken);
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
        if (await core.Encryption(token, bucketId, cancellationToken) != false)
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
        if (snapshot.Note.ContentMutationState is not (null or "ready"))
        {
            await index.Invalidate(bucketId, noteId, ct);
            return null;
        }
        try
        {
            var before = await metadata.Read(snapshot.Note.Id, ct);
            if (before == null || !Same(snapshot, before)) return null;
            var content = await core.Content(token, bucketId, before.Note.MachineName, ct);
            var after = await metadata.Read(snapshot.Note.Id, ct);
            if (after == null || !Same(before, after)) return null;
            var extraction = extractor.Extract(content, after.Note.Type);
            if (!extraction.Complete)
            {
                await index.Invalidate(bucketId, noteId, ct);
                return null;
            }
            if (after.Note.ContentMutationState == null)
            {
                if (!await metadata.AdoptLegacy(after, Guid.NewGuid().ToString("D"), ct)) return null;
                // Adoption changed the scope ETag, so this sweep cannot claim unchanged coverage.
                return null;
            }
            if (string.IsNullOrEmpty(after.Note.ContentRevision) || string.IsNullOrEmpty(after.ETag)) return null;
            if (after.Note.HumanName.Length > 160) return null;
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
        var snapshot = await metadata.Read(candidate.NoteId.ToString("D"), cancellationToken);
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

    private static bool Same(NoteAskSnapshot left, NoteAskSnapshot right) =>
        left.Note.Id == right.Note.Id && left.Note.BucketId == right.Note.BucketId && left.ETag == right.ETag
        && left.Note.ContentRevision == right.Note.ContentRevision
        && left.Note.ContentMutationState == right.Note.ContentMutationState
        && left.Note.MachineName == right.Note.MachineName && left.Note.HumanName == right.Note.HumanName;
}
