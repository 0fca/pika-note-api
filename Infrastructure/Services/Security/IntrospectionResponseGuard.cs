using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using OpenIddict.Validation;
using static OpenIddict.Validation.OpenIddictValidationEvents;

namespace PikaNoteAPI.Infrastructure.Services.Security;

internal sealed class IntrospectionResponseGuard(
    IHttpContextAccessor httpContextAccessor,
    ILogger<IntrospectionResponseGuard> logger) : IOpenIddictValidationHandler<ExtractIntrospectionResponseContext>
{
    public ValueTask HandleAsync(ExtractIntrospectionResponseContext context)
    {
        var response = context.Transaction.GetHttpResponseMessage();
        if (response is null || response.StatusCode != HttpStatusCode.OK)
        {
            logger.LogWarning("Introspection endpoint unavailable: TraceId={TraceId}, Status={StatusCode}",
                httpContextAccessor.HttpContext?.TraceIdentifier, (int?)response?.StatusCode);
            response?.Dispose();
            context.Transaction.Properties.Remove(typeof(HttpResponseMessage).FullName!);
            context.Reject(error: OpenIddictConstants.Errors.ServerError);
        }

        return ValueTask.CompletedTask;
    }
}
