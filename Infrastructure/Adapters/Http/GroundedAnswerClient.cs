using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Infrastructure.Adapters.Http;

public sealed class GroundedAnswerClient(HttpClient http, IServiceAccessTokenProvider tokens,
    IOptions<NoteAskOptions> options, NoteAskCapacity capacity, ILogger<GroundedAnswerClient>? logger = null) : IGroundedAnswerClient
{
    public async Task<GroundedAnswer> Answer(string question, IReadOnlyList<NoteAskEvidence> evidence,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(options.Value.ChatBaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new NoteAskException(503, "NOTE_ASK_INFERENCE_CONFIGURATION", "Grounded inference is not configured.");
        if (evidence.Count is < 1 or > 4 || evidence.Any(item => string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.Text)
                || item.Title.Length > 160 || item.Text.Length > 1200 || item.Source.Length is < 1 or > 32
                || item.Source.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_'))
            || evidence.Select(item => item.Source).Distinct().Count() != evidence.Count)
            throw Invalid();
        var evidenceBytes = NoteAskEvidenceBudget.SerializedBytes(evidence);
        if (evidenceBytes > options.Value.MaximumEvidenceBytes)
            throw new NoteAskException(503, "NOTE_ASK_EVIDENCE_BUDGET", "The evidence exceeds the inference budget.");
        var bytes = NoteAskEvidenceBudget.SerializeRequest(question, evidence);
        if (bytes.Length > 24 * 1024) throw Invalid();
        using var gate = NoteAskCapacity.Enter(capacity.Inference);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.InferenceSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(uri, "/v1/Inference/GroundedAnswer"))
        { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new("application/json");
        var started = Stopwatch.GetTimestamp();
        try
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.Get("note-ask-inference", deadline.Token));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if ((int)response.StatusCode != 200)
            {
                var code = await ReadSafeErrorCode(response, deadline.Token);
                logger?.LogWarning("Grounded inference rejected: ActivityTraceId={ActivityTraceId} UpstreamStatus={UpstreamStatus} UpstreamCode={UpstreamCode} EvidenceBytes={EvidenceBytes} Passages={Passages} ElapsedMs={ElapsedMs}",
                    Activity.Current?.TraceId.ToString(), (int)response.StatusCode, code, evidenceBytes, evidence.Count,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                throw new NoteAskException((int)response.StatusCode switch { 429 => 429, 503 => 503, 504 => 504, _ => 502 },
                    "NOTE_ASK_INFERENCE_FAILED", "Grounded inference could not complete the request.");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var json = await BoundedJson.Read(stream, 8192, deadline.Token);
            var root = json.RootElement;
            if (!BoundedJson.HasExactProperties(root, "status", "answer", "sourceIds")
                || root.GetProperty("status").ValueKind != JsonValueKind.String
                || root.GetProperty("answer").ValueKind != JsonValueKind.String
                || root.GetProperty("sourceIds").ValueKind != JsonValueKind.Array) throw Invalid();
            var status = root.GetProperty("status").GetString()!;
            var answer = root.GetProperty("answer").GetString()!;
            var sources = new List<string>();
            foreach (var source in root.GetProperty("sourceIds").EnumerateArray())
            {
                if (source.ValueKind != JsonValueKind.String || !evidence.Any(item => item.Source == source.GetString())
                    || sources.Contains(source.GetString()!)) throw Invalid();
                sources.Add(source.GetString()!);
            }
            if (status is not ("found" or "uncertain") || !NoteAskAnswerRules.Valid(answer)
                || (status == "found" && sources.Count == 0)) throw Invalid();
            logger?.LogInformation("Grounded inference completed: ActivityTraceId={ActivityTraceId} EvidenceBytes={EvidenceBytes} Passages={Passages} ElapsedMs={ElapsedMs}",
                Activity.Current?.TraceId.ToString(), evidenceBytes, evidence.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return new(status, answer, sources);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new NoteAskException(504, "NOTE_ASK_INFERENCE_TIMEOUT", "Grounded inference timed out.");
        }
        catch (HttpRequestException)
        {
            throw new NoteAskException(503, "NOTE_ASK_INFERENCE_UNAVAILABLE", "Grounded inference is unavailable.");
        }
    }

    private static async Task<string> ReadSafeErrorCode(HttpResponseMessage response, CancellationToken ct)
    {
        // Never log arbitrary provider bodies or values; only fixed contract codes.
        if (response.Content.Headers.ContentLength is > 8192) return "unknown";
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return "unknown";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMilliseconds(250));
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            using var json = await BoundedJson.Read(stream, 8192, limit.Token);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("code", out var field)
                || field.ValueKind != JsonValueKind.String) return "unknown";
            return field.GetString() switch
            {
                "NOTE_ASK_INVALID_REQUEST" => "NOTE_ASK_INVALID_REQUEST",
                "NOTE_ASK_REQUEST_TOO_LARGE" => "NOTE_ASK_REQUEST_TOO_LARGE",
                "NOTE_ASK_UNAUTHENTICATED" => "NOTE_ASK_UNAUTHENTICATED",
                "NOTE_ASK_FORBIDDEN" => "NOTE_ASK_FORBIDDEN",
                "NOTE_ASK_CAPACITY" => "NOTE_ASK_CAPACITY",
                "NOTE_ASK_INVALID_UPSTREAM" => "NOTE_ASK_INVALID_UPSTREAM",
                "NOTE_ASK_UNAVAILABLE" => "NOTE_ASK_UNAVAILABLE",
                "NOTE_ASK_TIMEOUT" => "NOTE_ASK_TIMEOUT",
                _ => "unknown"
            };
        }
        catch (Exception ex) when (ex is NoteAskException or JsonException or HttpRequestException or System.IO.IOException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return "unknown";
        }
    }

    private static NoteAskException Invalid() => new(502, "NOTE_ASK_INVALID_INFERENCE", "Grounded inference returned an invalid response.");
}
