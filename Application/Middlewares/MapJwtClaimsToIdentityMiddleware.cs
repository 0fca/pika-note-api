using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using PikaNoteAPI.Infrastructure.Services.Security;
using OpenIddict.Abstractions;
using Pika.Domain.Security;
using PikaNoteAPI.Application.Extensions.Enums;

namespace PikaNoteAPI.Application.Middlewares;

public class MapJwtClaimsToIdentityMiddleware
{
    internal static readonly object RoleDiagnosticsKey = new();
    private readonly RequestDelegate _next;

    public MapJwtClaimsToIdentityMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var token = context.Request.Cookies[".AspNet.Identity"];
        if (string.IsNullOrEmpty(token))
        {
            context.User.AddIdentity(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.Role, RoleString.User) },
                authenticationType: null,
                nameType: ClaimTypes.Name,
                roleType: ClaimTypes.Role));
            await _next(context);
            return;
        }

        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(token);
        var claims = new List<Claim>();

        foreach (var claim in jwt.Claims)
        {
            if (claim.Type is KeycloakClaimTypes.Roles or KeycloakClaimTypes.RealmAccess)
            {
                var roleContainer = JsonSerializer.Deserialize<Dictionary<string, IList<string>>>(claim.Value);
                if (roleContainer?.TryGetValue("roles", out var roles) != true)
                {
                    continue;
                }

                foreach (var role in roles)
                {
                    claims.Add(new Claim(ClaimTypes.Role, role));
                }
            }
            else
            {
                claims.Add(claim);
            }
        }

        context.User.AddIdentity(new ClaimsIdentity(
            claims,
            authenticationType: "Bearer",
            nameType: ClaimTypes.Name,
            roleType: ClaimTypes.Role));
        var mappedRoles = claims.Where(claim => claim.Type == ClaimTypes.Role).Select(claim => claim.Value).ToList();
        context.Items[RoleDiagnosticsKey] = new RoleMappingDiagnostics(
            TokenFingerprintDiagnostics.Fingerprint(token),
            jwt.Payload.ContainsKey("iat"),
            jwt.Payload.TryGetValue("typ", out var type) && type is string typ && typ is "Bearer" or "Refresh" or "Offline" ? typ : "other",
            jwt.Payload.ContainsKey("realm_access"),
            jwt.Payload.ContainsKey("aud"),
            jwt.Claims.Any(claim => claim.Type == KeycloakClaimTypes.RealmAccess),
            jwt.Claims.Any(claim => claim.Type == KeycloakClaimTypes.Roles),
            mappedRoles.Any(role => role is "Administrator" or "Moderator"),
            mappedRoles.Any(role => string.Equals(role, "Administrator", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(role, "Moderator", StringComparison.OrdinalIgnoreCase)));
        await _next(context);
    }
}

internal sealed record RoleMappingDiagnostics(
    string? Fingerprint, bool HasIat, string TokenType,
    bool RealmAccessInPayload, bool AudienceInPayload, bool RealmAccessPresent, bool RealmRolesPresent,
    bool RequiredRoleMapped, bool CaseInsensitiveRoleMapped);
