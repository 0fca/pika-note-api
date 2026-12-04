using System;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PikaNoteAPI.Infrastructure.Services.Security;

// Diagnostic correlation only; decoding a JWT does not authenticate it.
internal static class TokenFingerprintDiagnostics
{
    internal static string? Fingerprint(string? token) => string.IsNullOrEmpty(token)
        ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..24];

    internal static void Log(ILogger logger, string stage, string? token, string? traceId = null)
    {
        if (string.IsNullOrEmpty(token))
        {
            logger.LogWarning("JWT trace: Stage={Stage}, TraceId={TraceId}, Present=false", stage, traceId);
            return;
        }
        var fingerprint = Fingerprint(token);
        try
        {
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
            var type = jwt.Payload.TryGetValue("typ", out var value) && value is string typ
                && typ is "Bearer" or "Refresh" or "Offline" ? typ : "other";
            logger.LogWarning("JWT trace: Stage={Stage}, TraceId={TraceId}, Fingerprint={Fingerprint}, Type={Type}, AudienceCount={AudienceCount}, HasIat={HasIat}, HasExp={HasExp}, HasRealmAccess={HasRealmAccess}, HasRealmRoles={HasRealmRoles}",
                stage, traceId, fingerprint, type, jwt.Audiences.Count(), jwt.Payload.ContainsKey("iat"),
                jwt.Payload.ContainsKey("exp"), jwt.Payload.ContainsKey("realm_access"), jwt.Payload.ContainsKey("realm_roles"));
        }
        catch (Exception ex)
        {
            logger.LogWarning("JWT trace: Stage={Stage}, TraceId={TraceId}, Fingerprint={Fingerprint}, ParseFailure={FailureType}", stage, traceId, fingerprint, ex.GetType().Name);
        }
    }
}
