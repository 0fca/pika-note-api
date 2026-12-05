using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using PikaNoteAPI.Infrastructure.Services.Pdf;
using PikaNoteAPI.Infrastructure.Services.Security;

namespace PikaNoteAPI.Application.Services;

public sealed record PdfExportCaller(string Token, string Owner);

public sealed class PdfExportRequestAuthorization(ICorsPolicyProvider cors, IConfiguration configuration)
{
    public async Task<PdfExportCaller?> Authorize(HttpContext context)
    {
        var token = ValidatedUserCredential.Get(context);
        var subject = context.User.FindFirst("sub")?.Value
            ?? context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(subject))
            return null;
        if (!await IsTrustedMutation(context))
            throw new PdfExportException(403, "untrusted_origin", "The export request origin is not allowed.");
        var issuer = new UserTokenValidationSettings(configuration).Issuer.AbsoluteUri;
        return new PdfExportCaller(token, PdfExportHash.Owner(issuer, subject));
    }

    private async Task<bool> IsTrustedMutation(HttpContext context)
    {
        var request = context.Request;
        if (Startup.CountIdentityCookies(request) == 0)
            return true;
        var origins = request.Headers.Origin;
        string? origin = origins.Count == 1 ? origins[0] : null;
        if (origins.Count == 0 && request.Headers.Referer.Count == 1
            && Uri.TryCreate(request.Headers.Referer[0], UriKind.Absolute, out var referer))
            origin = referer.GetLeftPart(UriPartial.Authority);
        if (string.IsNullOrWhiteSpace(origin))
            return false;
        var policy = await cors.GetPolicyAsync(context, "Base");
        return policy?.IsOriginAllowed(origin) == true;
    }
}
