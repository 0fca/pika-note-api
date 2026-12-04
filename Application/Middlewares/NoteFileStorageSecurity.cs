using System;
using System.IdentityModel.Tokens.Jwt;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using OpenIddict.Client;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Infrastructure.Services.Security;

namespace PikaNoteAPI.Application.Middlewares;

public class NoteFileStorageSecurity
{
    private readonly RequestDelegate _next;
    private readonly ISecurityService _securityService;
    private readonly OpenIddictClientService _openIddictClientService;
    private readonly INotes _notes;
    private readonly IDistributedCache _cache;
    private readonly ILogger<NoteFileStorageSecurity> _logger;
    
    public NoteFileStorageSecurity(
        INotes notes,
        ISecurityService securityService,
        OpenIddictClientService openIddictClientService,
        IDistributedCache cache,
        ILogger<NoteFileStorageSecurity> logger,
        RequestDelegate next)
    {
        this._securityService = securityService;
        _next = next;
        this._notes = notes;
        this._openIddictClientService = openIddictClientService;
        this._cache = cache;
        this._logger = logger;
    }
    
    public async Task InvokeAsync(HttpContext context)
    {
        if (!_notes.HasSecurityConfigured())
        {
            var token = await _cache.GetStringAsync("service_token");
            if (string.IsNullOrEmpty(token) || IsTokenExpired(token))
            {
                try
                {
                    token = (await _openIddictClientService.AuthenticateWithClientCredentialsAsync(
                        new OpenIddictClientModels.ClientCredentialsAuthenticationRequest
                        {
                            RegistrationId = "base"
                        })).AccessToken;
                }
                catch (Exception)
                {
                    _logger.LogWarning("Unable to authenticate the note storage service");
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }
                await _cache.SetStringAsync("service_token", token, new DistributedCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15)
                });
                _logger.LogInformation("Obtained new service token for note file storage security.");
            }
            var handler = new JwtSecurityTokenHandler();
            var jsonToken = handler.ReadToken(token);
            var jwst = jsonToken as JwtSecurityToken;
            await _securityService.ConfigureAccessToken(token, jwst.Claims);
            _notes.ConfigureSecurityService(this._securityService);
        }

        await _next(context);
    }

    private bool IsTokenExpired(string token)
    {
        try
        {
            var handler = new JwtSecurityTokenHandler();
            var jwt = handler.ReadJwtToken(token);
            return jwt.ValidTo <= DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to read cached service token ({FailureType}), treating as expired.", ex.GetType().Name);
            return true;
        }
    }
}