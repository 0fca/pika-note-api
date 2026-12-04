using Microsoft.Extensions.Configuration;

namespace PikaNoteAPI.Infrastructure.Services.Security;

internal sealed record ServiceClientSettings(string? ClientId, string? ClientSecret)
{
    internal static ServiceClientSettings Resolve(IConfiguration configuration)
    {
        var clientId = configuration["ClientId"];
        var clientSecret = configuration["ClientSecret"];
        if (string.IsNullOrWhiteSpace(clientId) && string.IsNullOrWhiteSpace(clientSecret))
            return new(configuration["Authentication:ClientId"], configuration["Authentication:ClientSecret"]);

        return new(clientId, clientSecret);
    }
}
