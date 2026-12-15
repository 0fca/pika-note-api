using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Infrastructure.Adapters.Http;

// Explicit deployment-selected application route. No service identity fallback,
// arbitrary browser-supplied agent ID, or fallback after an upstream failure.
public sealed class NoteAgentExecutionClient(HttpClient http, IOptions<NoteAskOptions> options,
    NoteAskService service, NoteAskCapacity capacity, ILogger<NoteAgentExecutionClient> logger)
{
    public async Task<NoteAskResponse> Ask(string token, Guid bucketId, string question, string traceId, CancellationToken ct)
    {
        var config = options.Value;
        if (!config.UseAgentExecution || config.ExecutionAgentId is not { } agent || agent == Guid.Empty ||
            !Uri.TryCreate(config.ChatBaseUrl, UriKind.Absolute, out var origin) || origin.Scheme != "https" ||
            origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 || origin.AbsolutePath != "/")
            throw new NoteAskException(503, "NOTE_ASK_AGENT_CONFIGURATION", "Note agent execution is not configured.");
        if (Encoding.UTF8.GetByteCount(question) > 500)
            throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "The question exceeds 500 UTF-8 bytes.");
        // Do not hold the retrieval gate across this call: PMR calls back into Note API.
        await service.AuthorizeDelegation(token, bucketId, ct);
        using var gate = NoteAskCapacity.Enter(capacity.Inference);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/AgentExecution/{agent:D}/NoteAsk"))
        { Content = JsonContent.Create(new { bucketId, question }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                logger.LogWarning("Note agent upstream rejected: AgentId={AgentId}, TraceId={TraceId}, UpstreamStatus={UpstreamStatus}", agent, traceId, status);
                throw new NoteAskException(status switch
                { 400 => 400, 401 => 401, 403 => 403, 409 => 409, 429 => 429, 503 => 503, 504 => 504, _ => 502 },
                    status == 404 ? "NOTE_ASK_AGENT_UNAVAILABLE" : "NOTE_ASK_AGENT_FAILED", "The configured Note agent could not complete the request.");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var json = await BoundedJson.Read(stream, 8192, ct);
            var result = Parse(json.RootElement, traceId);
            await service.ValidateAgentSources(token, bucketId, result.Sources, ct);
            return result;
        }
        catch (HttpRequestException)
        { throw new NoteAskException(503, "NOTE_ASK_AGENT_UNAVAILABLE", "The configured Note agent is unavailable."); }
        catch (JsonException)
        { throw Invalid(); }
        catch (NoteAskException ex) when (ex.Status == 413)
        { throw Invalid(); }
    }

    public static NoteAskResponse Parse(JsonElement root, string traceId)
    {
        if (!BoundedJson.HasExactProperties(root, "status", "answer", "sources", "retrievalComplete") ||
            root.GetProperty("status").ValueKind != JsonValueKind.String ||
            root.GetProperty("answer").ValueKind != JsonValueKind.String ||
            root.GetProperty("sources").ValueKind != JsonValueKind.Array ||
            root.GetProperty("sources").GetArrayLength() > 4 ||
            root.GetProperty("retrievalComplete").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Invalid();
        var status = root.GetProperty("status").GetString()!;
        var answer = root.GetProperty("answer").GetString()!;
        if (status is not ("found" or "uncertain") || !NoteAskAnswerRules.Valid(answer)) throw Invalid();
        var sources = new List<NoteAskSource>();
        foreach (var source in root.GetProperty("sources").EnumerateArray())
        {
            if (!BoundedJson.HasExactProperties(source, "title", "noteId") ||
                source.GetProperty("title").ValueKind != JsonValueKind.String ||
                source.GetProperty("title").GetString() is not { } title || string.IsNullOrWhiteSpace(title) || title.Length > 160 ||
                source.GetProperty("noteId").ValueKind != JsonValueKind.String ||
                !source.GetProperty("noteId").TryGetGuid(out var id) || id == Guid.Empty || sources.Any(s => s.NoteId == id))
                throw Invalid();
            sources.Add(new(title, id));
        }
        if (status == "found" && sources.Count == 0) throw Invalid();
        return new(status, answer, sources, root.GetProperty("retrievalComplete").GetBoolean(), traceId);
    }

    private static NoteAskException Invalid() =>
        new(502, "NOTE_ASK_INVALID_AGENT_RESPONSE", "The Note agent returned an invalid response.");
}
