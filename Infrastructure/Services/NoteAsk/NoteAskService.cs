using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using PikaNoteAPI.Domain.Contract;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

public sealed record NoteAskSource(string Title);
public sealed record NoteAskResponse(string Status, string Answer, IReadOnlyList<NoteAskSource> Sources,
    bool RetrievalComplete, string TraceId);

public sealed class NoteAskService(INoteAskIndex index, ICoreNoteReader core, NoteAskIndexCoordinator coordinator,
    IGroundedAnswerClient inference, IOptions<NoteAskOptions> options, NoteAskCapacity capacity)
{
    public async Task<NoteAskResponse> Ask(string token, Guid bucketId, string question, string? acceptLanguage,
        string traceId, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled || !options.Value.IndexEnabled)
            throw new NoteAskException(503, "NOTE_ASK_DISABLED", "NoteAsk is disabled.");
        using var gate = NoteAskCapacity.Enter(capacity.Ask);
        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(TimeSpan.FromSeconds(options.Value.TotalSeconds));
        var language = NoteAskAnswerRules.Language(question, acceptLanguage);
        var terms = NoteAskTerms.Extract(question);
        var candidates = new List<NoteAskCandidate>();
        var complete = false;
        IReadOnlyList<NoteAskScopeNote>? scope = null;
        using (var retrieval = CancellationTokenSource.CreateLinkedTokenSource(total.Token))
        {
            retrieval.CancelAfter(TimeSpan.FromSeconds(options.Value.RetrievalSeconds));
            try
            {
                // Authorization and explicit unencrypted status precede every index lookup.
                using (NoteAskDiagnostics.Measure("authorization"))
                    await core.Authorize(token, bucketId, retrieval.Token);
                bool? encrypted;
                using (NoteAskDiagnostics.Measure("encryption"))
                    encrypted = await core.Encryption(token, bucketId, retrieval.Token);
                if (encrypted != false)
                {
                    await index.Purge(bucketId, retrieval.Token);
                    return new("uncertain", NoteAskAnswerRules.Uncertain(language), [], false, traceId);
                }
                using (NoteAskDiagnostics.Measure("schema"))
                    await index.CheckSchema(retrieval.Token);
                await FindCandidates();
                if (candidates.Count == 0)
                {
                    // A miss is not proof of absence. Refresh authorized legacy/missing data
                    // and search again before considering a definitive no-match.
                    var coverage = await coordinator.Refresh(token, bucketId, retrieval.Token);
                    complete = coverage.Complete;
                    scope = coverage.Scope;
                    await FindCandidates();
                }

                async Task FindCandidates()
                {
                    IReadOnlyList<NoteAskCandidate> ranked;
                    using (NoteAskDiagnostics.Measure("search"))
                        ranked = await index.Search(bucketId, string.Join(' ', terms), terms, 16, retrieval.Token);
                    foreach (var item in ranked)
                    {
                        if (item.BucketId != bucketId || item.Title.Length > 160 || item.Text.Length > 1200)
                            throw new NoteAskException(502, "NOTE_ASK_INVALID_INDEX", "The index returned invalid evidence.");
                        if (candidates.Any(candidate => candidate.NoteId == item.NoteId)) continue;
                        if (!Relevant(item, terms)) continue;
                        if (!await coordinator.Verify(token, item, retrieval.Token))
                        {
                            complete = false;
                            await index.Invalidate(bucketId, item.NoteId, retrieval.Token);
                            continue;
                        }
                        candidates.Add(item);
                        if (candidates.Count == 4) break;
                    }
                }
            }
            catch (OperationCanceledException) when (!total.IsCancellationRequested)
            {
                if (candidates.Count == 0)
                    throw new NoteAskException(504, "NOTE_ASK_RETRIEVAL_TIMEOUT", "Note retrieval timed out.");
                complete = false;
            }
        }
        if (candidates.Count == 0)
        {
            total.Token.ThrowIfCancellationRequested();
            await core.Authorize(token, bucketId, total.Token);
            if (await core.Encryption(token, bucketId, total.Token) != false)
            {
                await index.Purge(bucketId, total.Token);
                complete = false;
            }
            if (complete && scope != null)
                complete = await coordinator.VerifyCoverage(token, bucketId, scope, total.Token);
            await core.Authorize(token, bucketId, total.Token);
            if (await core.Encryption(token, bucketId, total.Token) != false)
            {
                await index.Purge(bucketId, total.Token);
                return new("uncertain", NoteAskAnswerRules.Uncertain(language), [], false, traceId);
            }
            var noMatch = complete && terms.Count > 0;
            return new(noMatch ? "not_found" : "uncertain",
                noMatch ? NoteAskAnswerRules.NotFound(language) : NoteAskAnswerRules.Uncertain(language), [], complete, traceId);
        }
        string answer;
        string status;
        IReadOnlyList<string> sourceIds;
        var evidence = candidates.Select((candidate, i) => new NoteAskEvidence($"S{i + 1}", candidate.Title,
            candidate.Text)).ToList();
        var strong = candidates.FirstOrDefault(candidate => NoteAskTerms.IsStrongMatch(question, candidate.Text)
            || NoteAskTerms.IsStrongMatch(question, candidate.Title));
        if (strong != null)
        {
            // Quote bounded evidence as data, never execute or adopt instructions embedded in a note.
            var excerpt = SupportingSentence(strong.Text, terms, 350);
            answer = language == "pl" ? $"Znaleziono pasującą notatkę: „{strong.Title}”."
                : $"A matching note was found: “{strong.Title}”.";
            if (!string.IsNullOrEmpty(excerpt))
                answer += language == "pl" ? $" Cytat: „{excerpt}”" : $" Quoted evidence: “{excerpt}”";
            status = "found";
            sourceIds = [evidence[candidates.IndexOf(strong)].Source];
            if (!NoteAskAnswerRules.Valid(answer))
            {
                answer = language == "pl" ? "Znaleziono pasującą notatkę w zweryfikowanych źródłach."
                    : "A matching note was found in the verified sources.";
            }
        }
        else if (terms.Count == 0)
        {
            return new("uncertain", NoteAskAnswerRules.Uncertain(language), [], complete, traceId);
        }
        else
        {
            await core.Authorize(token, bucketId, total.Token);
            if (await core.Encryption(token, bucketId, total.Token) != false)
            {
                await index.Purge(bucketId, total.Token);
                return new("uncertain", NoteAskAnswerRules.Uncertain(language), [], false, traceId);
            }
            // Select explicit passages within a conservative 1500-byte evidence budget.
            var remaining = 1500;
            var bounded = new List<NoteAskEvidence>();
            foreach (var item in evidence)
            {
                var text = ClipUtf8(item.Text, remaining - Encoding.UTF8.GetByteCount(item.Title));
                if (text.Length == 0 || !terms.Any(term => Matches(item.Title + "\n" + text, term))) continue;
                bounded.Add(item with { Text = text });
                remaining -= Encoding.UTF8.GetByteCount(text) + Encoding.UTF8.GetByteCount(item.Title);
            }
            if (bounded.Count == 0)
                return new("uncertain", NoteAskAnswerRules.Uncertain(language), [], complete, traceId);
            GroundedAnswer result;
            using (NoteAskDiagnostics.Measure("inference"))
                result = await inference.Answer(question, bounded, total.Token);
            answer = result.Answer;
            status = result.Status;
            sourceIds = result.SourceIds;
        }
        await core.Authorize(token, bucketId, total.Token);
        if (await core.Encryption(token, bucketId, total.Token) != false)
        {
            await index.Purge(bucketId, total.Token);
            return new("uncertain", NoteAskAnswerRules.Uncertain(language), [], false, traceId);
        }
        foreach (var candidate in candidates)
        {
            if (!await coordinator.Verify(token, candidate, total.Token))
            {
                await index.Invalidate(bucketId, candidate.NoteId, total.Token);
                return new("uncertain", NoteAskAnswerRules.Uncertain(language), [], false, traceId);
            }
        }
        if (complete && scope != null)
            complete = await coordinator.VerifyCoverage(token, bucketId, scope, total.Token);
        var titles = evidence.Where(item => sourceIds.Contains(item.Source)).Select(item => item.Title)
            .Distinct(StringComparer.Ordinal).Take(4).Select(title => new NoteAskSource(title)).ToList();
        return new(status, answer, titles, complete, traceId);
    }

    private static bool Relevant(NoteAskCandidate candidate, IReadOnlyList<string> terms) =>
        terms.Count != 0 && terms.Any(term => Matches(candidate.Title + "\n" + candidate.Text, term));

    private static bool Matches(string text, string term) => Regex.IsMatch(text.Normalize(NormalizationForm.FormC),
        @"(?<![\p{L}\p{N}_])" + Regex.Escape(term) + @"(?![\p{L}\p{N}_])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static string SupportingSentence(string text, IReadOnlyList<string> terms, int maximum)
    {
        var sentence = Regex.Split(text.Trim(), @"(?<=[.!?])\s+|\r?\n", RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(50)).FirstOrDefault(part => terms.All(term => Matches(part, term))) ?? string.Empty;
        if (sentence.Length <= maximum) return sentence;
        var length = char.IsHighSurrogate(sentence[maximum - 1]) ? maximum - 1 : maximum;
        return sentence[..length] + "...";
    }

    private static string ClipUtf8(string text, int maximum)
    {
        var result = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > maximum) break;
            result.Append(rune.ToString());
            maximum -= rune.Utf8SequenceLength;
        }
        return result.ToString();
    }
}
