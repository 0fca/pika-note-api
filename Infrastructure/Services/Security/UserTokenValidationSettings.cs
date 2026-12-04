using System;
using Microsoft.Extensions.Configuration;

namespace PikaNoteAPI.Infrastructure.Services.Security;

internal sealed class UserTokenValidationSettings
{
    internal UserTokenValidationSettings(IConfiguration configuration)
    {
        var authority = configuration["Authority"];
        var clientId = configuration["Authentication:ClientId"] ?? configuration["ClientId"];
        var clientSecret = configuration["Authentication:ClientSecret"] ?? configuration["ClientSecret"];
        var audience = configuration["Authentication:Audience"];

        IsConfigured = Uri.TryCreate(authority, UriKind.Absolute, out var issuer)
            && issuer.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(issuer.UserInfo)
            && string.IsNullOrEmpty(issuer.Query)
            && string.IsNullOrEmpty(issuer.Fragment)
            && !string.IsNullOrWhiteSpace(clientId)
            && !string.IsNullOrWhiteSpace(clientSecret)
            && !string.IsNullOrWhiteSpace(audience);

        Issuer = IsConfigured ? issuer! : new Uri("https://identity.invalid/");
        ClientId = IsConfigured ? clientId! : "unconfigured";
        ClientSecret = IsConfigured ? clientSecret! : "unconfigured";
        Audience = IsConfigured ? audience! : "unconfigured";
    }

    internal bool IsConfigured { get; }
    internal Uri Issuer { get; }
    internal string ClientId { get; }
    internal string ClientSecret { get; }
    internal string Audience { get; }
}
