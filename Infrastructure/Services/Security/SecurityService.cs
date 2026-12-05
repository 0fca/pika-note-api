using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenIddict.Client;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Infrastructure.Services.Security;

public class SecurityService : ISecurityService
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<SecurityService> _logger;
    private readonly ICoreNoteReader? _reader;

    public SecurityService(
        IConfiguration configuration,
        ILogger<SecurityService> logger,
        OpenIddictClientService openIddictClientService,
        ICoreNoteReader? reader = null
        )
    {
        this._configuration = configuration;
        this._logger = logger;
        _reader = reader;
    }

    public Task ConfigureAccessToken(string token, IEnumerable<Claim> claims) => Task.CompletedTask;

    public Task<Dictionary<Guid, bool>?> HasNotesAccess(string token, Dictionary<Guid, Guid> bids) =>
        HasNotesAccess(token, bids, CancellationToken.None);

    public async Task<Dictionary<Guid, bool>?> HasNotesAccess(string token, Dictionary<Guid, Guid> bids,
        CancellationToken cancellationToken)
    {
        if (_reader == null)
            throw new NoteAskException(503, "NOTE_ASK_AUTHORIZATION_UNAVAILABLE", "Note authorization is unavailable.");
        return await _reader.Access(token, bids, false, cancellationToken);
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
            var httpHandler = new HttpClientHandler { CookieContainer = cookieContainer, AllowAutoRedirect = false };
            using var httpClient = new HttpClient(httpHandler)
            {
                BaseAddress = new Uri(_configuration.GetConnectionString("PikaCore"))
            };
            cookieContainer.Add(httpClient.BaseAddress!, new Cookie(".AspNet.Identity.Refresh", refreshCookie, "/"));

            var refreshResponse = await httpClient.PostAsync("/Identity/Gateway/Refresh", null);
            _logger.LogDebug("RefreshToken: Refresh call returned {StatusCode}", (int)refreshResponse.StatusCode);

            if (!refreshResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning("RefreshToken: Refresh endpoint returned non-success status {StatusCode}", (int)refreshResponse.StatusCode);
                return refreshResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? TokenValidationResult.Failure()
                    : TokenValidationResult.Unavailable();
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
                _logger.LogDebug("RefreshToken: Refresh succeeded, new tokens obtained from Set-Cookie headers");
                return TokenValidationResult.Refreshed(newAccessToken, newRefreshToken);
            }

            _logger.LogWarning("RefreshToken: No new tokens found in Set-Cookie headers");
            return TokenValidationResult.Unavailable();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("RefreshToken: PikaCore Refresh call failed ({FailureType})", ex.GetType().Name);
            return TokenValidationResult.Unavailable();
        }
    }
}
