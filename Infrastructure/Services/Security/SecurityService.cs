using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Mime;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenIddict.Client;

namespace PikaNoteAPI.Infrastructure.Services.Security;

public class SecurityService : ISecurityService
{
    private readonly HttpClient _http;
    private readonly IConfiguration _configuration;
    private readonly CookieContainer _cookieContainer;
    private readonly ILogger<SecurityService> _logger;
    private readonly OpenIddictClientService _openIddictClientService;
    
    public SecurityService(
        IConfiguration configuration,
        ILogger<SecurityService> logger,
        OpenIddictClientService openIddictClientService
        )
    {
        this._configuration = configuration;
        this._logger = logger;
        this._openIddictClientService = openIddictClientService;
        this._cookieContainer = new CookieContainer();
        var handler = new HttpClientHandler() { CookieContainer = this._cookieContainer };
        this._http = new HttpClient(handler)
        {
            BaseAddress = new Uri(_configuration.GetConnectionString("PikaCoreAPI")) 
        };
    }

    public async Task ConfigureAccessToken(string token, IEnumerable<Claim> claims)
    {
        
        this._cookieContainer.Add(this._http.BaseAddress, new Cookie(".AspNet.Identity", token));
    }
    
    public async Task<Dictionary<Guid, bool>?> HasNotesAccess(string token, Dictionary<Guid, Guid> bids)
    {
        var content = JsonSerializer.Serialize(new
        { 
            token,
            bids
        });
        var serviceToken = await _openIddictClientService.AuthenticateWithClientCredentialsAsync(
            new OpenIddictClientModels.ClientCredentialsAuthenticationRequest { RegistrationId = "base" });
        var cookies = new CookieContainer();
        cookies.Add(_http.BaseAddress!, new Cookie(".AspNet.Identity", serviceToken.AccessToken, "/"));
        using var http = new HttpClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false });
        using var response = await http.SendAsync(new HttpRequestMessage
        {
            RequestUri = new Uri(_http.BaseAddress?.AbsoluteUri+"/NoteStorage/Security/ABAN"),
            Method = HttpMethod.Get,
            Content = new StringContent(content, Encoding.UTF8, MediaTypeNames.Application.Json)
        });
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var result = JsonSerializer.Deserialize<Dictionary<Guid, bool>>(await response.Content.ReadAsStringAsync());
        return result;
    }
    
    public async Task<TokenValidationResult> CheckTokenValidityAsync(string? identityCookie)
    {
        if (string.IsNullOrEmpty(identityCookie))
        {
            return TokenValidationResult.Failure();
        }

        try
        {
            var handler = new JwtSecurityTokenHandler();
            var jsonToken = handler.ReadToken(identityCookie);
            var jwst = jsonToken as JwtSecurityToken;
            if (jwst == null)
            {
                _logger.LogWarning("CheckTokenValidity: failed to parse JWT from identity cookie");
                return TokenValidationResult.Failure();
            }
            if (jwst.ValidTo <= DateTime.UtcNow)
            {
                _logger.LogWarning("CheckTokenValidity: access token expired at {ValidTo}", jwst.ValidTo);
                return TokenValidationResult.Failure();
            }
        }
        catch (Exception)
        {
            _logger.LogWarning("CheckTokenValidity: failed to parse JWT");
            return TokenValidationResult.Failure();
        }

        try
        {
            var cookieContainer = new CookieContainer();
            var httpHandler = new HttpClientHandler { CookieContainer = cookieContainer, AllowAutoRedirect = false };
            using var httpClient = new HttpClient(httpHandler)
            {
                BaseAddress = new Uri(_configuration.GetConnectionString("PikaCore"))
            };
            cookieContainer.Add(httpClient.BaseAddress!, new Cookie(".AspNet.Identity", identityCookie, "/"));

            var response = await httpClient.GetAsync("/Identity/Gateway/Status");

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("CheckTokenValidity: PikaCore Status returned non-success status {StatusCode}", (int)response.StatusCode);
                return response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? TokenValidationResult.Failure()
                    : TokenValidationResult.Unavailable();
            }

            var body = await response.Content.ReadAsStringAsync();
            return ParseStatusResponse(body);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("CheckTokenValidity: PikaCore Status call failed ({FailureType})", ex.GetType().Name);
            return TokenValidationResult.Unavailable();
        }
    }

    internal static TokenValidationResult ParseStatusResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("isAuthenticated", out var auth)
            || auth.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !root.TryGetProperty("username", out var username)
            || username.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            return TokenValidationResult.Unavailable();
        if (!auth.GetBoolean())
            return TokenValidationResult.Failure();
        return username.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(username.GetString())
            ? TokenValidationResult.Success()
            : TokenValidationResult.Unavailable();
    }

    public async Task<TokenValidationResult> RefreshTokenAsync(string? identityCookie, string? refreshCookie)
    {
        if (string.IsNullOrEmpty(refreshCookie))
        {
            _logger.LogWarning("RefreshToken: no refresh cookie present");
            return TokenValidationResult.Failure();
        }

        try
        {
            var cookieContainer = new CookieContainer();
            var httpHandler = new HttpClientHandler { CookieContainer = cookieContainer };
            using var httpClient = new HttpClient(httpHandler)
            {
                BaseAddress = new Uri(_configuration.GetConnectionString("PikaCore"))
            };
            if (!string.IsNullOrEmpty(identityCookie))
            {
                cookieContainer.Add(httpClient.BaseAddress!, new Cookie(".AspNet.Identity", identityCookie));
            }
            cookieContainer.Add(httpClient.BaseAddress!, new Cookie(".AspNet.Identity.Refresh", refreshCookie));

            var refreshResponse = await httpClient.PostAsync("/Identity/Gateway/Refresh", null);
            _logger.LogDebug("RefreshToken: Refresh call returned {StatusCode}", (int)refreshResponse.StatusCode);

            if (!refreshResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning("RefreshToken: Refresh endpoint returned non-success status {StatusCode}", (int)refreshResponse.StatusCode);
                return TokenValidationResult.Failure();
            }

            string? newAccessToken = null;
            string? newRefreshToken = null;

            if (refreshResponse.Headers.TryGetValues("Set-Cookie", out var setCookieHeaders))
            {
                foreach (var header in setCookieHeaders)
                {
                    if (header.StartsWith(".AspNet.Identity=", StringComparison.OrdinalIgnoreCase))
                    {
                        newAccessToken = header.Split('=', 2)[1].Split(';')[0];
                    }
                    else if (header.StartsWith(".AspNet.Identity.Refresh=", StringComparison.OrdinalIgnoreCase))
                    {
                        newRefreshToken = header.Split('=', 2)[1].Split(';')[0];
                    }
                }
            }

            if (!string.IsNullOrEmpty(newAccessToken))
            {
                if (_configuration.GetValue<bool>("Keycloak:Diagnostics:Enabled"))
                {
                    TokenFingerprintDiagnostics.Log(_logger, "note.core.response.access", newAccessToken);
                    TokenFingerprintDiagnostics.Log(_logger, "note.core.response.refresh", newRefreshToken);
                }
                _logger.LogDebug("RefreshToken: Refresh succeeded, new tokens obtained from Set-Cookie headers");
                return TokenValidationResult.Refreshed(newAccessToken, newRefreshToken);
            }

            _logger.LogWarning("RefreshToken: No new tokens found in Set-Cookie headers");
            return TokenValidationResult.Failure();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("RefreshToken: PikaCore Refresh call failed ({FailureType})", ex.GetType().Name);
            return TokenValidationResult.Failure();
        }
    }
}
