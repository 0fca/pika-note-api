using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using PikaNoteAPI.Domain.Contract;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

/// <summary>Shared wire convention: System.Text.Json Web defaults, UTF-8 evidence array.</summary>
public static class NoteAskEvidenceBudget
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static int SerializedBytes(IReadOnlyList<NoteAskEvidence> evidence) =>
        JsonSerializer.SerializeToUtf8Bytes(evidence, JsonOptions).Length;

    public static byte[] SerializeRequest(string question, IReadOnlyList<NoteAskEvidence> evidence) =>
        JsonSerializer.SerializeToUtf8Bytes(new { profile = "note-ask", question, evidence }, JsonOptions);

    public static IReadOnlyList<NoteAskEvidence> Select(IEnumerable<NoteAskEvidence> ranked,
        int maximumBytes, Func<NoteAskEvidence, bool> relevant)
    {
        var selected = new List<NoteAskEvidence>();
        foreach (var item in ranked)
        {
            if (selected.Count == 4) break;
            if (string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.Text) ||
                item.Title.Length > 160 || item.Text.Length > 1200 ||
                selected.Any(x => x.Source == item.Source)) continue;

            // Work in Unicode scalar boundaries; a truncated surrogate pair is never emitted.
            var offsets = new List<int> { 0 };
            foreach (var rune in item.Text.EnumerateRunes())
                offsets.Add(offsets[^1] + rune.Utf16SequenceLength);
            // Find the longest fitting prefix for this passage, without rewriting content.
            var lo = 1;
            var hi = offsets.Count - 1;
            var best = 0;
            while (lo <= hi)
            {
                var mid = lo + (hi - lo) / 2;
                var candidate = item with { Text = item.Text[..offsets[mid]] };
                selected.Add(candidate);
                var fits = SerializedBytes(selected) <= maximumBytes;
                selected.RemoveAt(selected.Count - 1);
                if (fits) { best = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (best == 0) continue;
            var bounded = item with { Text = item.Text[..offsets[best]].TrimEnd() };
            if (string.IsNullOrWhiteSpace(bounded.Text) || !relevant(bounded))
            {
                // A relevant term can occur near the end of a chunk. Try a fitting
                // suffix as well instead of sending an unrelated truncated excerpt.
                lo = 1;
                hi = offsets.Count - 1;
                best = 0;
                while (lo <= hi)
                {
                    var mid = lo + (hi - lo) / 2;
                    var candidate = item with { Text = item.Text[offsets[offsets.Count - 1 - mid]..] };
                    selected.Add(candidate);
                    var fits = SerializedBytes(selected) <= maximumBytes;
                    selected.RemoveAt(selected.Count - 1);
                    if (fits) { best = mid; lo = mid + 1; }
                    else hi = mid - 1;
                }
                if (best == 0) continue;
                bounded = item with { Text = item.Text[offsets[offsets.Count - 1 - best]..].TrimStart() };
            }
            if (!string.IsNullOrWhiteSpace(bounded.Text) && relevant(bounded))
                selected.Add(bounded);
        }
        return selected;
    }
}
