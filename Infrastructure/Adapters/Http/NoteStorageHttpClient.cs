using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenIddict.Client;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;

namespace PikaNoteAPI.Infrastructure.Adapters.Http;

public class NoteStorageHttpClient : INoteStorageHttpClient
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<NoteStorageHttpClient> _logger;
    private readonly OpenIddictClientService _openIddictClientService;
    private readonly CookieContainer _cookieContainer;
    
    public NoteStorageHttpClient(
        IConfiguration configuration,
        OpenIddictClientService openIddictClientService,
        ILogger<NoteStorageHttpClient> logger
    )
    {
        this._configuration = configuration;
        this._logger = logger;
        this._cookieContainer = new CookieContainer();
        this._openIddictClientService = openIddictClientService;
    }

    public async Task<AddNoteResultDTO?> CreateNoteObject(
        string token, 
        string objectName, 
        string bucketId, 
        string humanName,
        string content
        )
    {
        var http = await this.CreateAuthenticatedClient();
        var httpRequest = new HttpRequestMessage
        {
            RequestUri = new Uri(http.BaseAddress?.AbsoluteUri
                                 + $"/NoteStorage?bucketId={bucketId}&objectName={objectName}&token={token}"),
            Method = HttpMethod.Post,
            Content = new StringContent( JsonSerializer.Serialize(new { name=humanName, content }), encoding: Encoding.UTF8, mediaType: "application/json" )

        };
        var response = await http.SendAsync(httpRequest);
        try
        {
            var successResponse = response.EnsureSuccessStatusCode();
            var stringContent = await response.Content.ReadAsStreamAsync();
            var result = await JsonSerializer.DeserializeAsync<AddNoteResultDTO>(
                stringContent
            );
            return result;
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Redirect)
        {
            throw new AuthenticationException("It appears that core system could not authenticate us");
        }
    }
    public async Task<UpdateNoteResultDTO?> UpdateNoteObject(
        string token,
        string objectName,
        string bucketId,
        string humanName,
        string content
        )
    {
        var http = await this.CreateAuthenticatedClient();
        var httpRequest = new HttpRequestMessage
        {
            RequestUri = new Uri(http.BaseAddress?.AbsoluteUri
                                 + $"/NoteStorage?bucketId={bucketId}&objectName={objectName}&token={token}"),
            Method = HttpMethod.Put,
            Content = new StringContent(JsonSerializer.Serialize(new { name = humanName, content }), encoding: Encoding.UTF8, mediaType: "application/json")

        };
        var response = await http.SendAsync(httpRequest);
        try
        {
            var successResponse = response.EnsureSuccessStatusCode();
            var stringContent = await response.Content.ReadAsStreamAsync();
            var result = await JsonSerializer.DeserializeAsync<UpdateNoteResultDTO>(
                stringContent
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
        var http = await this.CreateAuthenticatedClient();
        
        var response = await http.SendAsync(new HttpRequestMessage
        {
            RequestUri = new Uri(http.BaseAddress?.AbsoluteUri
                                 +$"/NoteStorage/Content?bucketId={bucketId}&objectName={objectName}&token={token}"),
            Method = HttpMethod.Get
        });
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
        var http = await this.CreateAuthenticatedClient();
        var requestUri = $"{http.BaseAddress?.AbsoluteUri.TrimEnd('/')}/Api/v1/Storage/ObjectInfo/" +
                         $"{Uri.EscapeDataString(bucketId)}/{Uri.EscapeDataString(categoryId)}/{Uri.EscapeDataString(objectName)}" +
                         $"?token={Uri.EscapeDataString(token)}";
        var response = await http.GetAsync(requestUri);
        if (response.StatusCode == HttpStatusCode.BadRequest
            || response.StatusCode == HttpStatusCode.NotFound)
        {
            var responseBody = await response.Content.ReadAsStringAsync();
            _logger.LogWarning(
                "PikaCore rejected attachment object validation with {StatusCode}. Bucket {BucketId}, category {CategoryId}, object path {ObjectPath}. Response: {ResponseBody}",
                (int)response.StatusCode,
                bucketId,
                categoryId,
                objectName,
                responseBody);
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
        var http = await this.CreateAuthenticatedClient();
        var requestUri = $"{http.BaseAddress?.AbsoluteUri.TrimEnd('/')}/Api/v1/AttachmentStorage/InitializeDownload" +
                         $"?bucketId={Uri.EscapeDataString(bucketId)}" +
                         $"&categoryId={Uri.EscapeDataString(categoryId)}" +
                         $"&objectPath={Uri.EscapeDataString(objectPath)}" +
                         $"&token={Uri.EscapeDataString(token)}" +
                         "&inline=false";
        var response = await http.GetAsync(requestUri);
        if (response.StatusCode == HttpStatusCode.BadRequest
            || response.StatusCode == HttpStatusCode.NotFound)
        {
            var responseBody = await response.Content.ReadAsStringAsync();
            _logger.LogWarning(
                "PikaCore rejected attachment download initialization with {StatusCode}. Bucket {BucketId}, category {CategoryId}, object path {ObjectPath}. Response: {ResponseBody}",
                (int)response.StatusCode,
                bucketId,
                categoryId,
                objectPath,
                responseBody);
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

    public async Task<List<BucketDescriptorDTO>?> GetBuckets(string token)
    {
        var http = await this.CreateAuthenticatedClient();

        var response = await http.SendAsync(new HttpRequestMessage
        {
            RequestUri = new Uri(http.BaseAddress?.AbsoluteUri
                                 + $"/NoteStorage/Buckets?token={token}"),
            Method = HttpMethod.Get
        });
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

    private async Task<HttpClient> CreateAuthenticatedClient()
    {
        // TODO: Use cache to store a token.
        var serviceToken = await this._openIddictClientService.AuthenticateWithClientCredentialsAsync(
            new OpenIddictClientModels.ClientCredentialsAuthenticationRequest
            {
                RegistrationId = "base"
            }
        );
        this._cookieContainer.Add(
            new Uri($"{_configuration.GetConnectionString("PikaCoreAPI")}/NoteStorage/Content"), 
            new Cookie(".AspNet.Identity", serviceToken.AccessToken)
        );
        var handler = new HttpClientHandler
        {
            CookieContainer = _cookieContainer,
            AllowAutoRedirect = false
        }; 
        var http = new HttpClient(handler);
        http.BaseAddress = new Uri(_configuration.GetConnectionString("PikaCoreAPI"));
        return http;
    }
}
