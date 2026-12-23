using System.Linq;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.WebUtilities;
using OpenIddict.Client;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;
using PikaNoteAPI.Infrastructure.Services.Pdf;

namespace PikaNoteAPI.Infrastructure.Adapters.Http;

public class NoteStorageHttpClient : INoteStorageHttpClient
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<NoteStorageHttpClient> _logger;
    private readonly OpenIddictClientService _openIddictClientService;

    public NoteStorageHttpClient(
        IConfiguration configuration,
        OpenIddictClientService openIddictClientService,
        ILogger<NoteStorageHttpClient> logger
    )
    {
        this._configuration = configuration;
        this._logger = logger;
        this._openIddictClientService = openIddictClientService;
    }

    public Task<AddNoteResultDTO?> CreateNoteObject(
        string token,
        string objectName,
        string bucketId,
        string humanName,
        string content
        ) => CreateNoteObject(token, objectName, bucketId, humanName, content, CancellationToken.None);

    public async Task<AddNoteResultDTO?> CreateNoteObject(
        string token, string objectName, string bucketId, string humanName, string content, CancellationToken cancellationToken)
    {
        using var http = await this.CreateAuthenticatedClient(cancellationToken);
        using var httpRequest = new HttpRequestMessage
        {
            RequestUri = CreateUserStorageUri(http.BaseAddress!, "NoteStorage", token, bucketId, objectName),
            Method = HttpMethod.Post,
            Content = new StringContent(JsonSerializer.Serialize(new { name = humanName, content }), encoding: Encoding.UTF8, mediaType: "application/json")

        };
        using var response = await http.SendAsync(httpRequest, cancellationToken);
        try
        {
            var successResponse = response.EnsureSuccessStatusCode();
            await using var stringContent = await response.Content.ReadAsStreamAsync(cancellationToken);
            var result = await JsonSerializer.DeserializeAsync<AddNoteResultDTO>(
                stringContent, cancellationToken: cancellationToken
            );
            return result;
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Redirect)
        {
            throw new AuthenticationException("It appears that core system could not authenticate us");
        }
    }
    // Same Core route, query shape and AddNoteResultDTO. Opt in using headers,
    // with the original user credential kept out of the URI.
    public async Task<AddNoteResultDTO?> ConfirmedCreateNoteObject(
        string token, Guid objectId, Guid bucketId, string name, string canonicalHtml,
        bool reconcile, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(_configuration.GetConnectionString("PikaCoreAPI"), UriKind.Absolute, out var address) ||
            address.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length != 0 ||
            address.Query.Length != 0 || address.Fragment.Length != 0)
            throw new InvalidOperationException("Confirmed Note storage requires a configured HTTPS endpoint.");
        using var http = await CreateAuthenticatedClient(cancellationToken);
        using var request = new HttpRequestMessage(reconcile ? HttpMethod.Get : HttpMethod.Post,
            CreateReadStorageUri(http.BaseAddress!, reconcile ? "NoteStorage/Content" : "NoteStorage",
                bucketId.ToString("D"), objectId.ToString("D")));
        if (reconcile)
            request.Headers.Add("X-Pika-Confirmed-Title", Convert.ToBase64String(Encoding.UTF8.GetBytes(name)));
        else
            request.Content = new StringContent(JsonSerializer.Serialize(new { name, content = canonicalHtml }),
                Encoding.UTF8, "application/json");
        request.Headers.Add("X-Pika-User-Token", token);
        request.Headers.Add("X-Pika-Confirmed-Create", reconcile ? "reconcile" : "create");
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            return null;
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != (reconcile ? HttpStatusCode.OK : HttpStatusCode.Accepted) ||
            !response.Headers.TryGetValues("X-Pika-Confirmed-Create", out var profile) ||
            !profile.SequenceEqual(new[] { "verified" }, StringComparer.Ordinal))
            return null;
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        if (!reconcile)
            return await JsonSerializer.DeserializeAsync<AddNoteResultDTO>(body, cancellationToken: cancellationToken);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("content", out var actual) ||
            actual.ValueKind != JsonValueKind.String ||
            !string.Equals(actual.GetString(), canonicalHtml, StringComparison.Ordinal) ||
            !response.Headers.TryGetValues("X-Pika-Confirmed-Locator", out var locators))
            return null;
        var values = locators.ToArray();
        if (values.Length != 1 || string.IsNullOrWhiteSpace(values[0]))
            return null;
        return new AddNoteResultDTO { BucketId = bucketId.ToString("D"), MachineName = values[0] };
    }

    public Task<UpdateNoteResultDTO?> UpdateNoteObject(
        string token,
        string objectName,
        string bucketId,
        string humanName,
        string content
        ) => UpdateNoteObject(token, objectName, bucketId, humanName, content, CancellationToken.None);

    public async Task<UpdateNoteResultDTO?> UpdateNoteObject(
        string token, string objectName, string bucketId, string humanName, string content, CancellationToken cancellationToken)
    {
        using var http = await this.CreateAuthenticatedClient(cancellationToken);
        using var httpRequest = new HttpRequestMessage
        {
            RequestUri = CreateUserStorageUri(http.BaseAddress!, "NoteStorage", token, bucketId, objectName),
            Method = HttpMethod.Put,
            Content = new StringContent(JsonSerializer.Serialize(new { name = humanName, content }), encoding: Encoding.UTF8, mediaType: "application/json")

        };
        using var response = await http.SendAsync(httpRequest, cancellationToken);
        try
        {
            var successResponse = response.EnsureSuccessStatusCode();
            await using var stringContent = await response.Content.ReadAsStreamAsync(cancellationToken);
            var result = await JsonSerializer.DeserializeAsync<UpdateNoteResultDTO>(
                stringContent, cancellationToken: cancellationToken
            );
            return result;
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Redirect)
        {
            throw new AuthenticationException("It appears that core system could not authenticate us");
        }
    }

    public async Task<string?> GetNoteRawContentByIdAsUser(string token, string bucketId, string objectName)
    {
        using var http = await this.CreateAuthenticatedClient();

        using var request = new HttpRequestMessage
        {
            RequestUri = CreateReadStorageUri(http.BaseAddress!, "NoteStorage/Content", bucketId, objectName),
            Method = HttpMethod.Get
        };
        request.Headers.Add("X-Pika-User-Token", token);
        using var response = await http.SendAsync(request);
        try
        {
            var legibleResponse = response.EnsureSuccessStatusCode();
            return await legibleResponse.Content.ReadAsStringAsync();
        }
        catch (HttpRequestException httpRequestException)
        {
            return null;
        }
    }

    public async Task<StorageObjectInfoDTO?> GetObjectInfo(string token, string bucketId, string categoryId, string objectName)
    {
        using var http = await this.CreateAuthenticatedClient();
        var requestUri = $"{http.BaseAddress?.AbsoluteUri.TrimEnd('/')}/Storage/ObjectInfo/" +
                         $"{Uri.EscapeDataString(bucketId)}/{Uri.EscapeDataString(categoryId)}/{Uri.EscapeDataString(objectName)}" +
                         $"?token={Uri.EscapeDataString(token)}";
        var response = await http.GetAsync(requestUri);
        if (response.StatusCode == HttpStatusCode.BadRequest
            || response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning(
                "PikaCore rejected attachment object validation with {StatusCode}", (int)response.StatusCode);
            return null;
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized
            || response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new AuthenticationException(
                $"PikaCore rejected object metadata access ({(int)response.StatusCode} {response.StatusCode}).");
        }

        try
        {
            response.EnsureSuccessStatusCode();
            await using var content = await response.Content.ReadAsStreamAsync();
            return await JsonSerializer.DeserializeAsync<StorageObjectInfoDTO>(content);
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Redirect)
        {
            throw new AuthenticationException("It appears that core system could not authenticate us");
        }
    }

    public async Task<AttachmentStorageDownloadDTO?> InitializeAttachmentDownload(
        string token,
        string bucketId,
        string categoryId,
        string objectPath)
    {
        using var http = await this.CreateAuthenticatedClient();
        var requestUri = $"{http.BaseAddress?.AbsoluteUri.TrimEnd('/')}/AttachmentStorage/InitializeDownload" +
                         $"?bucketId={Uri.EscapeDataString(bucketId)}" +
                         $"&categoryId={Uri.EscapeDataString(categoryId)}" +
                         $"&objectPath={Uri.EscapeDataString(objectPath)}" +
                         $"&token={Uri.EscapeDataString(token)}" +
                         "&inline=false";
        var response = await http.GetAsync(requestUri);
        if (response.StatusCode == HttpStatusCode.BadRequest
            || response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning(
                "PikaCore rejected attachment download initialization with {StatusCode}", (int)response.StatusCode);
            return null;
        }
        if (response.StatusCode == HttpStatusCode.Unauthorized
            || response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new AuthenticationException(
                $"PikaCore rejected attachment access ({(int)response.StatusCode} {response.StatusCode}).");
        }

        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync();
        return await JsonSerializer.DeserializeAsync<AttachmentStorageDownloadDTO>(content);
    }

    public async Task<ResolvedAttachmentDTO> ResolveAttachment(
        string token, string bucketId, string categoryId, string objectPath, bool initializeDownload = false)
    {
        try
        {
            _logger.LogDebug("Attachment resolution started: InitializeDownload={InitializeDownload}", initializeDownload);
            using var http = await CreateAuthenticatedClient();
            using var body = new StringContent(JsonSerializer.Serialize(new
            {
                bucketId,
                categoryId,
                objectPath,
                userToken = token,
                initializeDownload
            }), Encoding.UTF8, "application/json");
            using var response = await http.PostAsync(
                $"{http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/AttachmentStorage/ResolveReference", body);
            if (!response.IsSuccessStatusCode)
            {
                string? code = null;
                try
                {
                    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    if (document.RootElement.ValueKind == JsonValueKind.Object
                        && document.RootElement.TryGetProperty("code", out var value)
                        && value.ValueKind == JsonValueKind.String)
                        code = value.GetString();
                }
                catch (JsonException) { }

                var safeCode = code is "invalid_user_token" or "user_bucket_denied" or "object_not_found"
                    or "identity_unavailable" or "identity_key_unavailable" or "public_api_unavailable" or "invalid_reference"
                    ? code : "unknown";
                var coreTrace = response.Headers.TryGetValues("X-Pika-Attachment-Trace", out var traceValues)
                    ? traceValues.FirstOrDefault() : null;
                if (coreTrace is not null && (coreTrace.Length > 80 || !coreTrace.All(c =>
                    char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_')))
                    coreTrace = null;
                _logger.LogWarning("PikaCore attachment resolution failed: Status={StatusCode}, Code={Code}, CoreTraceId={CoreTraceId}, InitializeDownload={InitializeDownload}",
                    (int)response.StatusCode, safeCode, coreTrace, initializeDownload);
                throw (response.StatusCode, code) switch
                {
                    (HttpStatusCode.Unauthorized, "invalid_user_token") =>
                        new AttachmentRequestException(401, code, "Your session is no longer valid."),
                    (HttpStatusCode.Forbidden, "user_bucket_denied") =>
                        new AttachmentRequestException(403, code, "You cannot access this bucket."),
                    (HttpStatusCode.BadRequest, "invalid_reference") =>
                        new AttachmentRequestException(400, code, "The attachment reference is invalid."),
                    (HttpStatusCode.NotFound, "object_not_found") =>
                        new AttachmentRequestException(404, code, "The referenced object was not found."),
                    (HttpStatusCode.ServiceUnavailable, "identity_unavailable" or "identity_key_unavailable" or "public_api_unavailable") =>
                        new AttachmentRequestException(503, code, "PikaCore attachment service is unavailable."),
                    _ => new AttachmentRequestException(502, "upstream_error", "PikaCore attachment service failed.")
                };
            }

            var result = await JsonSerializer.DeserializeAsync<ResolvedAttachmentDTO>(
                await response.Content.ReadAsStreamAsync());
            if (result == null || string.IsNullOrEmpty(result.ObjectId) || string.IsNullOrEmpty(result.IdentityVersion)
                || (initializeDownload && (string.IsNullOrEmpty(result.StatusUrl) || string.IsNullOrEmpty(result.DownloadUrl))))
                throw new AttachmentRequestException(502, "invalid_upstream_response", "PikaCore returned an invalid attachment response.");
            _logger.LogDebug("Attachment resolution completed: InitializeDownload={InitializeDownload}", initializeDownload);
            return result;
        }
        catch (TaskCanceledException)
        {
            throw new AttachmentRequestException(504, "upstream_timeout", "PikaCore attachment service timed out.");
        }
        catch (HttpRequestException)
        {
            throw new AttachmentRequestException(503, "upstream_unavailable", "PikaCore attachment service is unavailable.");
        }
        catch (JsonException)
        {
            throw new AttachmentRequestException(502, "invalid_upstream_response", "PikaCore returned an invalid attachment response.");
        }
        catch (OpenIddict.Abstractions.OpenIddictExceptions.ProtocolException)
        {
            throw new AttachmentRequestException(502, "service_authentication_failed", "PikaCore service authentication failed.");
        }
        catch (InvalidOperationException)
        {
            throw new AttachmentRequestException(502, "service_authentication_failed", "PikaCore service authentication failed.");
        }
    }

    public async Task<List<BucketDescriptorDTO>?> GetBuckets(string token)
    {
        using var http = await this.CreateAuthenticatedClient();

        using var request = new HttpRequestMessage
        {
            RequestUri = CreateReadStorageUri(http.BaseAddress!, "NoteStorage/Buckets"),
            Method = HttpMethod.Get
        };
        request.Headers.Add("X-Pika-User-Token", token);
        using var response = await http.SendAsync(request);
        try
        {
            var legibleResponse = response.EnsureSuccessStatusCode();
            var content = await legibleResponse.Content.ReadAsStringAsync();
            var buckets = JsonSerializer.Deserialize<List<BucketDescriptorDTO>>(content);
            return buckets;
        }
        catch (HttpRequestException httpRequestException)
        {
            return [];
        }
    }

    public async Task<PdfCoreReceipt> StorePdf(string token, PdfCoreUpload upload, CancellationToken cancellationToken)
    {
        using var http = await CreateAuthenticatedClient();
        using var body = new StringContent(JsonSerializer.Serialize(new
        {
            upload.BucketId,
            upload.NoteId,
            upload.ExportId,
            upload.FileName,
            upload.ContentSha256,
            upload.Content,
            userToken = token
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(
            $"{http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/NotePdfStorage/Store", body, cancellationToken);
        return await ReadPdfStorageResponse(response, cancellationToken);
    }

    internal async Task<PdfCoreReceipt> ReadPdfStorageResponse(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Accepted)
        {
            var code = await ReadPdfErrorCode(response, cancellationToken);
            var status = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized when code == "invalid_user_token" => 401,
                HttpStatusCode.Unauthorized => 502,
                HttpStatusCode.Forbidden => 403,
                HttpStatusCode.Conflict => 409,
                HttpStatusCode.RequestEntityTooLarge => 413,
                HttpStatusCode.NotFound => 404,
                HttpStatusCode.Accepted => 503,
                HttpStatusCode.ServiceUnavailable => 503,
                _ => 502
            };
            var trace = response.Headers.TryGetValues("X-Pika-Pdf-Trace", out var values) ? values.FirstOrDefault() : null;
            if (trace is not null && (trace.Length > 80 || !trace.All(character =>
                    char.IsAsciiLetterOrDigit(character) || character is ':' or '-' or '_')))
                trace = null;
            _logger.LogWarning("Pika Core PDF storage rejected request: StatusCode={StatusCode}, Code={Code}, CoreTraceId={CoreTraceId}",
                (int)response.StatusCode, code, trace);
            throw new PdfExportException(status, "core_storage_failed", "The PDF could not be stored in Pika Core.");
        }
        var result = await JsonSerializer.DeserializeAsync<PdfCoreReceipt>(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        if (result is not { Stored: true } || string.IsNullOrWhiteSpace(result.ObjectPath)
            || string.IsNullOrWhiteSpace(result.DisplayName)
            || result.ContentType != "application/pdf" || result.Size <= 0)
            throw new PdfExportException(502, "invalid_storage_receipt", "Pika Core did not confirm durable PDF storage.");
        return result;
    }

    private static async Task<string> ReadPdfErrorCode(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > 8192)
            return "unknown";
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var bytes = new byte[8193];
            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken);
            if (count > 8192)
                return "unknown";
            using var document = JsonDocument.Parse(bytes.AsMemory(0, count));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("code", out var code)
                || code.ValueKind != JsonValueKind.String)
                return "unknown";
            return code.GetString() switch
            {
                "invalid_service_token" or "service_role_required" or "invalid_request" or "pdf_too_large"
                    or "identity_unavailable" or "invalid_user_token" or "user_role_denied" or "bucket_not_found"
                    or "user_bucket_denied" or "invalid_pdf" or "pdf_not_permitted" or "receipt_unavailable"
                    or "storage_pending" or "storage_unavailable" or "storage_upload_rejected" or "export_not_found" or "export_conflict"
                    or "export_not_stored" => code.GetString()!,
                _ => "unknown"
            };
        }
        catch (Exception exception) when (exception is JsonException or System.IO.IOException or HttpRequestException)
        {
            return "unknown";
        }
    }

    internal static Uri CreateUserStorageUri(Uri baseAddress, string path, string token,
        string? bucketId = null, string? objectName = null)
    {
        var parameters = new Dictionary<string, string?> { ["token"] = token };
        if (bucketId is not null)
            parameters["bucketId"] = bucketId;
        if (objectName is not null)
            parameters["objectName"] = objectName;
        return new Uri(QueryHelpers.AddQueryString($"{baseAddress.AbsoluteUri.TrimEnd('/')}/{path}", parameters));
    }

    internal static Uri CreateReadStorageUri(Uri baseAddress, string path, string? bucketId = null, string? objectName = null)
    {
        var parameters = new Dictionary<string, string?>();
        if (bucketId != null) parameters["bucketId"] = bucketId;
        if (objectName != null) parameters["objectName"] = objectName;
        return new Uri(QueryHelpers.AddQueryString($"{baseAddress.AbsoluteUri.TrimEnd('/')}/{path}", parameters));
    }

    private async Task<HttpClient> CreateAuthenticatedClient(CancellationToken cancellationToken = default)
    {
        // TODO: Use cache to store a token.
        var serviceToken = await this._openIddictClientService.AuthenticateWithClientCredentialsAsync(
            new OpenIddictClientModels.ClientCredentialsAuthenticationRequest
            {
                RegistrationId = "base",
                CancellationToken = cancellationToken
            }
        );
        var baseAddress = new Uri(_configuration.GetConnectionString("PikaCoreAPI"));
        var cookieContainer = CreateServiceCookies(baseAddress, serviceToken.AccessToken);
        var handler = new HttpClientHandler
        {
            CookieContainer = cookieContainer,
            AllowAutoRedirect = false
        };
        var http = new HttpClient(handler);
        http.BaseAddress = baseAddress;
        return http;
    }

    internal static CookieContainer CreateServiceCookies(Uri baseAddress, string accessToken)
    {
        var cookies = new CookieContainer();
        cookies.Add(baseAddress, new Cookie(".AspNet.Identity", accessToken, "/"));
        return cookies;
    }
}
