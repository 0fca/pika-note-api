using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Infrastructure.Adapters.Http;

public sealed class CoreNoteReadClient(HttpClient http, IServiceAccessTokenProvider tokens,
    IConfiguration configuration, IOptions<NoteAskOptions> options, NoteAskCapacity capacity, ILogger<CoreNoteReadClient>? logger = null) : ICoreNoteReader
{
    private Uri Address(string path)
    {
        var value = configuration.GetConnectionString("PikaCoreAPI");
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new NoteAskException(503, "NOTE_ASK_CORE_CONFIGURATION", "Core storage is not configured.");
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/NoteStorage/" + path);
    }

    public async Task<Dictionary<Guid, bool>> Access(string token, Dictionary<Guid, Guid> buckets,
        bool profile, CancellationToken cancellationToken)
    {
        if (buckets.Keys.Any(id => id == Guid.Empty) || buckets.Values.Any(id => id == Guid.Empty))
            throw new NoteAskException(400, "NOTE_ASK_INVALID_BUCKET", "A valid selected bucket is required.");
        var result = new Dictionary<Guid, bool>();
        var batch = new Dictionary<Guid, Guid>();
        foreach (var item in buckets)
        {
            batch.Add(item.Key, item.Value);
            if (batch.Count > 32 || Serialize(batch).Length > 8192)
            {
                batch.Remove(item.Key);
                if (batch.Count == 0)
                    throw new NoteAskException(503, "NOTE_ASK_CREDENTIAL_SIZE", "The credential exceeds the authorization limit.");
                await SendBatch(batch);
                batch.Clear();
                batch.Add(item.Key, item.Value);
                if (Serialize(batch).Length > 8192)
                    throw new NoteAskException(503, "NOTE_ASK_CREDENTIAL_SIZE", "The credential exceeds the authorization limit.");
            }
        }
        if (batch.Count > 0) await SendBatch(batch);
        return result;

        byte[] Serialize(Dictionary<Guid, Guid> value) => JsonSerializer.SerializeToUtf8Bytes(new { token, bids = value });
        async Task SendBatch(Dictionary<Guid, Guid> value)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Address("Security/ABAN"))
            {
                Content = new ByteArrayContent(Serialize(value))
            };
            request.Content.Headers.ContentType = new("application/json");
            using var response = await Send(request, token, profile, false, cancellationToken);
            using var json = await Read(response, 8192, cancellationToken);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw Invalid();
            var seen = new HashSet<Guid>();
            foreach (var entry in json.RootElement.EnumerateObject())
            {
                if (!Guid.TryParse(entry.Name, out var id) || !value.ContainsKey(id) || !seen.Add(id)
                    || entry.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw Invalid();
                result.Add(id, entry.Value.GetBoolean());
            }
            if (seen.Count != value.Count) throw Invalid();
        }
    }

    public async Task Authorize(string token, Guid bucketId, CancellationToken cancellationToken)
    {
        if (!(await Access(token, new() { [bucketId] = bucketId }, true, cancellationToken))[bucketId])
            throw new NoteAskException(403, "NOTE_ASK_BUCKET_DENIED", "The selected bucket is not accessible.");
    }

    public async Task<bool?> Encryption(string token, Guid bucketId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Address("Buckets"));
        using var response = await Send(request, token, true, true, cancellationToken);
        using var json = await Read(response, 1024 * 1024, cancellationToken);
        if (json.RootElement.ValueKind != JsonValueKind.Array) throw Invalid();
        bool? encryption = null;
        var seen = new HashSet<Guid>();
        foreach (var item in json.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("bucketId", out var idValue)
                || idValue.ValueKind != JsonValueKind.String || !idValue.TryGetGuid(out var id) || !seen.Add(id))
                throw Invalid();
            if (item.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count()
                != item.EnumerateObject().Count()) throw Invalid();
            if (id != bucketId) continue;
            encryption = item.TryGetProperty("encrypted", out var flag)
                && flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean() : null;
        }
        return encryption;
    }

    public async Task<string> Content(string token, Guid bucketId, string locator, CancellationToken cancellationToken)
    {
        using var reader = NoteAskCapacity.Enter(capacity.Readers);
        var uri = QueryHelpers.AddQueryString(Address("Content").AbsoluteUri,
            new Dictionary<string, string?> { ["bucketId"] = bucketId.ToString("D"), ["objectName"] = locator });
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await Send(request, token, true, true, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await BoundedCoreContent.Read(stream, options.Value.MaximumContentBytes, cancellationToken);
    }

    private async Task<HttpResponseMessage> Send(HttpRequestMessage request, string token, bool profile,
        bool userHeader, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.Get("base", cancellationToken));
        if (profile) request.Headers.Add("X-Pika-Read-Profile", "note-ask");
        if (userHeader) request.Headers.Add("X-Pika-User-Token", token);
        try
        {
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                string? code = null;
                try
                {
                    using var error = await Read(response, 8192, cancellationToken);
                    if (error.RootElement.ValueKind == JsonValueKind.Object
                        && error.RootElement.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count()
                            == error.RootElement.EnumerateObject().Count()
                        && error.RootElement.TryGetProperty("code", out var field) && field.ValueKind == JsonValueKind.String)
                        code = field.GetString();
                }
                catch (NoteAskException) { }
                var operation = request.RequestUri!.AbsolutePath.EndsWith("/Security/ABAN", StringComparison.Ordinal)
                    ? "ABAN" : request.RequestUri.AbsolutePath.EndsWith("/Content", StringComparison.Ordinal)
                        ? "Content" : "Buckets";
                logger?.LogWarning("Core note request rejected: Operation={Operation}, Status={Status}, NoteAskProfile={Profile}, TraceId={TraceId}",
                    operation, (int)response.StatusCode, profile, System.Diagnostics.Activity.Current?.TraceId.ToString());
                var contentRoute = request.RequestUri!.AbsolutePath.EndsWith("/Content", StringComparison.Ordinal);
                var status = (int)response.StatusCode switch
                {
                    401 when code == "invalid_user_token" => 401,
                    401 => 502,
                    403 when code is "user_bucket_denied" or "encrypted_bucket_not_indexable" => 403,
                    403 => 502,
                    404 when contentRoute => 404,
                    413 when contentRoute => 413,
                    415 when contentRoute => 415,
                    429 => 429,
                    503 => 503,
                    504 => 504,
                    _ => 502
                };
                throw new NoteAskException(status,
                    code == "encrypted_bucket_not_indexable" ? "NOTE_ASK_ENCRYPTED" : "NOTE_ASK_CORE_FAILED",
                    "Core storage could not complete the request.");
            }
        }
        catch (HttpRequestException)
        {
            throw new NoteAskException(503, "NOTE_ASK_CORE_UNAVAILABLE", "Core storage is unavailable.");
        }
    }

    private static async Task<JsonDocument> Read(HttpResponseMessage response, int maximum, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await BoundedJson.Read(stream, maximum, ct);
    }

    private static NoteAskException Invalid() => new(502, "NOTE_ASK_INVALID_CORE", "Core returned an invalid response.");
}
