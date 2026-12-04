using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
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

        JsonDocument document;
        try
        {
            document = JwtPayloadReader.Read(token);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using (document)
        {
            var payload = document.RootElement;
            var claims = new List<Claim>();
            foreach (var property in payload.EnumerateObject())
            {
                if (property.Name is KeycloakClaimTypes.Roles or KeycloakClaimTypes.RealmAccess)
                    JwtPayloadReader.AddRealmRoles(claims, property.Value);
                else
                    JwtPayloadReader.AddClaims(claims, property.Name, property.Value);
            }

            // Preserve the established cookie/principal contract; remote token
            // validation remains the responsibility of PikaCoreAuthorize.
            context.User.AddIdentity(new ClaimsIdentity(
                claims, authenticationType: "Bearer",
                nameType: ClaimTypes.Name, roleType: ClaimTypes.Role));

            var mappedRoles = claims.Where(claim => claim.Type == ClaimTypes.Role).Select(claim => claim.Value).ToList();
            context.Items[RoleDiagnosticsKey] = new RoleMappingDiagnostics(
                TokenFingerprintDiagnostics.Fingerprint(token),
                payload.TryGetProperty("iat", out _),
                JwtPayloadReader.TokenType(payload),
                payload.TryGetProperty("realm_access", out _),
                payload.TryGetProperty("aud", out _),
                payload.TryGetProperty(KeycloakClaimTypes.RealmAccess, out _),
                payload.TryGetProperty(KeycloakClaimTypes.Roles, out _),
                mappedRoles.Any(role => role is "Administrator" or "Moderator"),
                mappedRoles.Any(role => string.Equals(role, "Administrator", StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(role, "Moderator", StringComparison.OrdinalIgnoreCase)));

            // Optional diagnostics must not be required by middleware unit tests.
            var services = context.RequestServices;
            if (services?.GetService<IConfiguration>()?.GetValue<bool>("Keycloak:Diagnostics:Enabled") == true
                && services.GetService<ILogger<MapJwtClaimsToIdentityMiddleware>>() is { } logger)
                TokenFingerprintDiagnostics.Log(logger, "note.cookie.map.access", token, context.TraceIdentifier);
        }
        await _next(context);
    }
}

internal sealed record RoleMappingDiagnostics(
    string? Fingerprint, bool HasIat, string TokenType,
    bool RealmAccessInPayload, bool AudienceInPayload, bool RealmAccessPresent, bool RealmRolesPresent,
    bool RequiredRoleMapped, bool CaseInsensitiveRoleMapped);
