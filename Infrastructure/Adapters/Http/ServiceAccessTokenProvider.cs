using System;
using System.Threading;
using System.Threading.Tasks;
using OpenIddict.Client;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Infrastructure.Adapters.Http;

public interface IServiceAccessTokenProvider
{
    Task<string> Get(string registration, CancellationToken cancellationToken);
}

public sealed class ServiceAccessTokenProvider(OpenIddictClientService client) : IServiceAccessTokenProvider
{
    public async Task<string> Get(string registration, CancellationToken cancellationToken)
    {
        try
        {
            var result = await client.AuthenticateWithClientCredentialsAsync(
                new OpenIddictClientModels.ClientCredentialsAuthenticationRequest
                {
                    RegistrationId = registration,
                    CancellationToken = cancellationToken
                });
            if (string.IsNullOrWhiteSpace(result.AccessToken))
                throw new InvalidOperationException();
            return result.AccessToken;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            throw new NoteAskException(503, "NOTE_ASK_SERVICE_IDENTITY", "Service authentication is unavailable.");
        }
    }
}
