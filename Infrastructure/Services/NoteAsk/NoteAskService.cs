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

public sealed record NoteAskSource(string Title, Guid NoteId);
public sealed record NoteKnowledgePassage(string Source, Guid NoteId, string Title, string Text);
public sealed record NoteKnowledgeResult(IReadOnlyList<NoteKnowledgePassage> Evidence, bool RetrievalComplete);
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
                // Authorization and a known bucket encryption state precede every index lookup.
                using (NoteAskDiagnostics.Measure("authorization"))
                    await core.Authorize(token, bucketId, retrieval.Token);
                bool? encrypted;
                using (NoteAskDiagnostics.Measure("encryption"))
                    encrypted = await core.Encryption(token, bucketId, retrieval.Token);
                if (encrypted is null)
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
                    foreach (var item in ranked.OrderByDescending(item => NoteAskTerms.TitleMatchRank(question, item.Title)))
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
            if (await core.Encryption(token, bucketId, total.Token) is null)
            {
                await index.Purge(bucketId, total.Token);
                complete = false;
            }
            if (complete && scope != null)
                complete = await coordinator.VerifyCoverage(token, bucketId, scope, total.Token);
            await core.Authorize(token, bucketId, total.Token);
            if (await core.Encryption(token, bucketId, total.Token) is null)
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
        // A verified title establishes note discovery, not the answer to an analytical question.
        var discovery = NoteAskTerms.IsDiscoveryQuery(question);
        var strong = discovery
            ? candidates.Where(candidate => NoteAskTerms.TitleMatchRank(question, candidate.Title) > 0)
                .OrderByDescending(candidate => NoteAskTerms.TitleMatchRank(question, candidate.Title)).FirstOrDefault()
                ?? candidates.FirstOrDefault(candidate => NoteAskTerms.IsStrongMatch(question, candidate.Text))
            : null;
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
            if (await core.Encryption(token, bucketId, total.Token) is null)
            {
                await index.Purge(bucketId, total.Token);
                return new("uncertain", NoteAskAnswerRules.Uncertain(language), [], false, traceId);
            }
            // Budget the exact JSON representation, including escaping, IDs and array overhead.
            var bounded = NoteAskEvidenceBudget.Select(evidence, options.Value.MaximumEvidenceBytes,
                item => terms.Any(term => Matches(item.Title + "\n" + item.Text, term)));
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
        if (await core.Encryption(token, bucketId, total.Token) is null)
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
        var titles = candidates.Select((candidate, i) => new { Candidate = candidate, Source = evidence[i].Source })
            .Where(item => sourceIds.Contains(item.Source))
            .DistinctBy(item => item.Candidate.NoteId).Take(4)
            .Select(item => new NoteAskSource(item.Candidate.Title, item.Candidate.NoteId)).ToList();
        return new(status, answer, titles, complete, traceId);
    }

    // Recheck bucket access and current canonical note state after remote inference.
    public async Task ValidateAgentSources(string token, Guid bucketId, IReadOnlyList<NoteAskSource> sources, CancellationToken ct)
    {
        await core.Authorize(token, bucketId, ct);
        if (await core.Encryption(token, bucketId, ct) is null)
            throw new NoteAskException(409, "NOTE_ASK_SCOPE_CHANGED", "The note scope changed during inference.");
        // The provider independently verifies canonical content at retrieval. Here check
        // current bucket access again; note navigation also reauthorizes the individual note.
    }

    // The same index and canonical verification as NoteAsk; no model invocation.
    // Never return raw note HTML or credentials, and never trust index contents alone.
    public async Task AuthorizeDelegation(string token, Guid bucketId, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled || !options.Value.IndexEnabled ||
            !options.Value.SharedEvidenceEnabled || !options.Value.DelegationEnabled)
            throw new NoteAskException(503, "NOTE_EVIDENCE_DELEGATION_DISABLED", "Evidence delegation is disabled.");
        using var gate = NoteAskCapacity.Enter(capacity.Ask);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.RetrievalSeconds));
        await core.Authorize(token, bucketId, deadline.Token);
    }

    public async Task<NoteKnowledgeResult> RetrieveEvidence(string token, Guid bucketId, string question,
        CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled || !options.Value.IndexEnabled || !options.Value.SharedEvidenceEnabled)
            throw new NoteAskException(503, "NOTE_EVIDENCE_DISABLED", "Shared note retrieval is disabled.");
        using var gate = NoteAskCapacity.Enter(capacity.Ask);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.RetrievalSeconds));
        var ct = deadline.Token;
        var terms = NoteAskTerms.Extract(question);
        await core.Authorize(token, bucketId, ct);
        if (await core.Encryption(token, bucketId, ct) is null)
        {
            await index.Purge(bucketId, ct);
            return new([], false);
        }
        await index.CheckSchema(ct);
        var candidates = new List<NoteAskCandidate>();
        var complete = false;
        IReadOnlyList<NoteAskScopeNote>? scope = null;
        if (terms.Count > 0)
        {
            await Find();
            if (candidates.Count == 0)
            {
                var coverage = await coordinator.Refresh(token, bucketId, ct);
                complete = coverage.Complete;
                scope = coverage.Scope;
                await Find();
            }
        }
        await core.Authorize(token, bucketId, ct);
        if (await core.Encryption(token, bucketId, ct) is null)
        {
            await index.Purge(bucketId, ct);
            return new([], false);
        }
        foreach (var candidate in candidates)
        {
            if (!await coordinator.Verify(token, candidate, ct))
            {
                await index.Invalidate(bucketId, candidate.NoteId, ct);
                return new([], false);
            }
        }
        if (complete && scope != null)
            complete = await coordinator.VerifyCoverage(token, bucketId, scope, ct);
        var evidence = candidates.Select((candidate, i) => new NoteAskEvidence($"N{i + 1}", candidate.Title, candidate.Text)).ToList();
        var bounded = NoteAskEvidenceBudget.Select(evidence, options.Value.MaximumEvidenceBytes,
            item => terms.Any(term => Matches(item.Title + "\n" + item.Text, term)));
        return new(bounded.Select(item => new NoteKnowledgePassage(item.Source,
            candidates[evidence.FindIndex(x => x.Source == item.Source)].NoteId, item.Title, item.Text)).ToList(), complete);

        async Task Find()
        {
            var ranked = await index.Search(bucketId, string.Join(' ', terms), terms, 16, ct);
            if (ranked.Count > 16 || ranked.Any(item => item.BucketId != bucketId ||
                item.Title is not { Length: <= 160 } || item.Text is not { Length: <= 1200 }))
                throw new NoteAskException(502, "NOTE_ASK_INVALID_INDEX", "The index returned invalid evidence.");
            var lexical = options.Value.SharedEvidenceLexicalRankingEnabled;
            var ordered = lexical
                ? ranked.Select(candidate => (Candidate: candidate,
                         Rank: NoteAskTerms.EvidenceMatchRank(question, candidate.Title, candidate.Text)))
                     .Where(item => item.Rank > 0).OrderByDescending(item => item.Rank).Select(item => item.Candidate)
                : ranked.OrderByDescending(item => NoteAskTerms.TitleMatchRank(question, item.Title));
            foreach (var item in ordered)
            {
                if (candidates.Any(x => x.NoteId == item.NoteId) || (!lexical && !Relevant(item, terms))) continue;
                if (!await coordinator.Verify(token, item, ct))
                {
                    await index.Invalidate(bucketId, item.NoteId, ct);
                    complete = false;
                    continue;
                }
                candidates.Add(item);
                if (candidates.Count == 4) break;
            }
        }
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

}
