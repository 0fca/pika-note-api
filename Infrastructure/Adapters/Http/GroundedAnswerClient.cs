using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Infrastructure.Adapters.Http;

public sealed class GroundedAnswerClient(HttpClient http, IServiceAccessTokenProvider tokens,
    IOptions<NoteAskOptions> options, NoteAskCapacity capacity) : IGroundedAnswerClient
{
    public async Task<GroundedAnswer> Answer(string question, IReadOnlyList<NoteAskEvidence> evidence,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(options.Value.ChatBaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new NoteAskException(503, "NOTE_ASK_INFERENCE_CONFIGURATION", "Grounded inference is not configured.");
        if (evidence.Count is < 1 or > 4 || evidence.Any(item => item.Title.Length > 160 || item.Text.Length > 1200)
            || evidence.Select(item => item.Source).Distinct().Count() != evidence.Count)
            throw Invalid();
        // UTF-8 bytes bound evidence conservatively; Chat must still apply its model tokenizer.
        if (evidence.Sum(item => Encoding.UTF8.GetByteCount(item.Title) + Encoding.UTF8.GetByteCount(item.Text)) > 1500)
            throw new NoteAskException(503, "NOTE_ASK_EVIDENCE_BUDGET", "The evidence exceeds the inference budget.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { profile = "note-ask", question, evidence },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (bytes.Length > 24 * 1024) throw Invalid();
        using var gate = NoteAskCapacity.Enter(capacity.Inference);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.InferenceSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(uri, "/v1/Inference/GroundedAnswer"))
        { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.Get("note-ask-inference", deadline.Token));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if ((int)response.StatusCode != 200)
                throw new NoteAskException((int)response.StatusCode switch { 429 => 429, 503 => 503, 504 => 504, _ => 502 },
                    "NOTE_ASK_INFERENCE_FAILED", "Grounded inference could not complete the request.");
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

    private static NoteAskException Invalid() => new(502, "NOTE_ASK_INVALID_INFERENCE", "Grounded inference returned an invalid response.");
}
