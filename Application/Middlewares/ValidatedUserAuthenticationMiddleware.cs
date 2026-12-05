using System;
using System.Linq;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using PikaNoteAPI.Infrastructure.Services.Security;

namespace PikaNoteAPI.Application.Middlewares;

internal sealed class ValidatedUserAuthenticationMiddleware(
    RequestDelegate next,
    ILogger<ValidatedUserAuthenticationMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context, UserTokenValidationSettings settings)
    {
        var metadata = context.GetEndpoint()?.Metadata;
        if (metadata is null || metadata.GetMetadata<IAllowAnonymous>() is not null
            || !metadata.GetOrderedMetadata<IAuthorizeData>().Any())
        {
            await next(context);
            return;
        }

        var headers = context.Request.Headers.Authorization;
        if (Startup.CountIdentityCookies(context.Request) > 1 || headers.Count != 1
            || !AuthenticationHeaderValue.TryParse(headers[0], out var header)
            || !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(header.Parameter)
            || header.Parameter.Any(char.IsWhiteSpace))
        {
            Reject(context, StatusCodes.Status401Unauthorized, "missing_or_ambiguous_credential");
            return;
        }

        if (!settings.IsConfigured)
        {
            Reject(context, StatusCodes.Status503ServiceUnavailable, "identity_configuration");
            return;
        }

        try
        {
            var result = await context.AuthenticateAsync(
                OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
            context.RequestAborted.ThrowIfCancellationRequested();
            if (!result.Succeeded || result.Principal?.Identity?.IsAuthenticated != true)
            {
                string? error = null;
                result.Properties?.Items.TryGetValue(
                    OpenIddictValidationAspNetCoreConstants.Properties.Error, out error);
                var invalid = result.None || error is OpenIddictConstants.Errors.InvalidToken
                    or OpenIddictConstants.Errors.MissingToken;
                Reject(context, invalid ? StatusCodes.Status401Unauthorized : StatusCodes.Status503ServiceUnavailable,
                    invalid ? "invalid_token" : "identity_unavailable");
                return;
            }

            var token = result.Properties?.GetTokenValue(OpenIddictValidationAspNetCoreConstants.Tokens.AccessToken);
            if (!string.Equals(header.Parameter, token, StringComparison.Ordinal))
            {
                Reject(context, StatusCodes.Status401Unauthorized, "credential_mismatch");
                return;
            }

            ValidatedRoleMapper.Apply(context, result.Principal);
            ValidatedUserCredential.Set(context, token!);
            context.User = result.Principal;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning("User token validation failed: TraceId={TraceId}, FailureType={FailureType}",
                context.TraceIdentifier, exception.GetType().Name);
            Reject(context, StatusCodes.Status503ServiceUnavailable, "identity_unavailable");
            return;
        }

        await next(context);
    }

    private void Reject(HttpContext context, int status, string reason)
    {
        context.Response.Headers["X-Pika-Auth-Diagnostic-Id"] = context.TraceIdentifier;
        context.Response.StatusCode = status;
        logger.LogWarning(
            "User authentication rejected: Diagnostic ID: {DiagnosticId}; status: {StatusCode}; reason: {Reason}; identity cookie present: {CookiePresent}; identity cookie count: {CookieCount}; endpoint: {Endpoint}; method: {Method}.",
            context.TraceIdentifier, status, reason, Startup.CountIdentityCookies(context.Request) > 0,
            Startup.CountIdentityCookies(context.Request), context.GetEndpoint()?.DisplayName, context.Request.Method);
    }
}
