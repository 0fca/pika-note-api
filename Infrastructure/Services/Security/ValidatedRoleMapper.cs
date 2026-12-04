using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PikaNoteAPI.Application.Extensions.Enums;

namespace PikaNoteAPI.Infrastructure.Services.Security;

internal static class ValidatedRoleMapper
{
    internal static readonly object DiagnosticsKey = new();

    internal static void Apply(HttpContext context, ClaimsPrincipal principal)
    {
        var identity = principal.Identities.FirstOrDefault(item => item.IsAuthenticated);
        if (identity is null)
            return;

        var realmAccess = identity.FindAll(KeycloakClaimTypes.RealmAccess).ToArray();
        var realmRoles = identity.FindAll(KeycloakClaimTypes.Roles).ToArray();
        var mapped = new List<string>();
        foreach (var claim in realmAccess)
            ReadRoles(claim.Value, mapped, objectOnly: true);
        foreach (var claim in realmRoles)
            ReadRoles(claim.Value, mapped, objectOnly: false);

        foreach (var role in mapped.Distinct(StringComparer.Ordinal))
            if (!identity.HasClaim(ClaimTypes.Role, role))
                identity.AddClaim(new Claim(ClaimTypes.Role, role));

        var roles = identity.FindAll(ClaimTypes.Role).Select(claim => claim.Value).ToArray();
        context.Items[DiagnosticsKey] = new RoleMappingDiagnostics(
            realmAccess.Length != 0,
            realmRoles.Length != 0,
            roles.Any(role => role is "Administrator" or "Moderator"),
            roles.Any(role => string.Equals(role, "Administrator", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(role, "Moderator", StringComparison.OrdinalIgnoreCase)));
    }

    private static void ReadRoles(string value, List<string> roles, bool objectOnly)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (!root.TryGetProperty("roles", out root))
                    return;
            }
            else if (objectOnly)
                return;

            if (root.ValueKind == JsonValueKind.Array)
                foreach (var item in root.EnumerateArray())
                    AddString(item, roles);
            else
                AddString(root, roles);
        }
        catch (JsonException)
        {
            if (!objectOnly && !string.IsNullOrWhiteSpace(value)
                && value[0] is not ('{' or '[' or '"'))
                roles.Add(value);
        }
    }

    private static void AddString(JsonElement value, List<string> roles)
    {
        if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
            roles.Add(value.GetString()!);
    }
}

internal sealed record RoleMappingDiagnostics(
    bool RealmAccessPresent, bool RealmRolesPresent,
    bool RequiredRoleMapped, bool CaseInsensitiveRoleMapped);
