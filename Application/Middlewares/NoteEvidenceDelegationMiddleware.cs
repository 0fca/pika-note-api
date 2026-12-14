using System;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Application.Middlewares;

// Unwrap only on the evidence route, before ordinary Keycloak introspection.
// The original access token must still be active, audience-valid and authorized.
public sealed class NoteEvidenceDelegationMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, NoteEvidenceGrantCodec codec)
    {
        if (HttpMethods.IsPost(context.Request.Method) &&
            string.Equals(context.Request.Path.Value, "/notes/ask/evidence", StringComparison.OrdinalIgnoreCase))
        {
            var headers = context.Request.Headers.Authorization;
            if (headers.Count == 1 && AuthenticationHeaderValue.TryParse(headers[0], out var header)
                && string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
                && header.Parameter is { } credential && credential.StartsWith(NoteEvidenceGrantCodec.Prefix, StringComparison.Ordinal))
            {
                if (Startup.CountIdentityCookies(context.Request) != 0 || context.Request.Headers.ContainsKey("Origin"))
                    throw new NoteAskException(403, "NOTE_EVIDENCE_DELEGATION_DENIED", "Delegated evidence requires bearer authentication.");
                var grant = codec.Open(credential);
                if (grant is null)
                    throw new NoteAskException(401, "NOTE_EVIDENCE_GRANT_INVALID", "Evidence grant is invalid or expired.");
                context.Items[NoteEvidenceGrantCodec.ContextKey] = grant;
                context.Request.Headers.Authorization = "Bearer " + grant.UserToken;
                try { await next(context); }
                finally
                {
                    context.Items.Remove(NoteEvidenceGrantCodec.ContextKey);
                    context.Request.Headers.Authorization = "Bearer " + credential;
                }
                return;
            }
        }
        await next(context);
    }
}
