using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Enquete.Shared.Constants;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication.Internal;

namespace Enquete.Client.Auth;

/// <summary>
/// Fabrique de <see cref="ClaimsPrincipal"/> projetant les claims Keycloak (rôles realm, habilitation et nom d'utilisateur).
/// </summary>
public sealed class KeycloakAccountClaimsPrincipalFactory : AccountClaimsPrincipalFactory<RemoteUserAccount>
{
    private const string RealmAccessRolesProperty = "realm_access.roles";
    private const string PreferredUsernameClaim = "preferred_username";
    private const int MaxExtractionDepth = 4;

    public KeycloakAccountClaimsPrincipalFactory(IAccessTokenProviderAccessor accessor)
        : base(accessor)
    {
    }

    public override async ValueTask<ClaimsPrincipal> CreateUserAsync(
        RemoteUserAccount account,
        RemoteAuthenticationUserOptions options)
    {
        var user = await base.CreateUserAsync(account, options);
        if (account is null || user.Identity is not ClaimsIdentity identity || !identity.IsAuthenticated)
        {
            return user;
        }

        ProjectRealmRoles(account, identity);
        ProjectHabilitation(account, identity);
        EnsurePreferredUsername(account, identity);

        return user;
    }

    private static void ProjectRealmRoles(RemoteUserAccount account, ClaimsIdentity identity)
    {
        var roleClaimType = string.IsNullOrWhiteSpace(identity.RoleClaimType)
            ? ClaimTypes.Role
            : identity.RoleClaimType;

        var existingRoles = new HashSet<string>(
            identity.FindAll(roleClaimType)
                .Select(static c => c.Value.Trim())
                .Where(static v => !string.IsNullOrEmpty(v)),
            StringComparer.Ordinal);

        if (account.AdditionalProperties.TryGetValue(EnqueteClaimTypes.RealmAccess, out var realmAccessValue))
        {
            foreach (var role in ExtractRolesFromRealmAccess(realmAccessValue))
            {
                AddRoleIfMissing(identity, roleClaimType, existingRoles, role);
            }
        }

        if (account.AdditionalProperties.TryGetValue(RealmAccessRolesProperty, out var realmAccessRolesValue))
        {
            foreach (var role in ExtractRoles(realmAccessRolesValue))
            {
                AddRoleIfMissing(identity, roleClaimType, existingRoles, role);
            }
        }
    }

    private static void AddRoleIfMissing(
        ClaimsIdentity identity,
        string roleClaimType,
        HashSet<string> existingRoles,
        string? role)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            return;
        }

        var normalizedRole = role.Trim();
        if (existingRoles.Add(normalizedRole))
        {
            identity.AddClaim(new Claim(roleClaimType, normalizedRole));
        }
    }

    private static IReadOnlyList<string> ExtractRolesFromRealmAccess(object? value, int depth = 0)
    {
        if (depth > MaxExtractionDepth || value is null)
        {
            return [];
        }

        if (value is JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    return element.TryGetProperty("roles", out var rolesElement)
                        ? ExtractRolesFromJsonElement(rolesElement)
                        : [];

                case JsonValueKind.Array:
                {
                    var roles = new List<string>();
                    foreach (var item in element.EnumerateArray())
                    {
                        roles.AddRange(ExtractRolesFromRealmAccess(item, depth + 1));
                    }

                    return roles;
                }

                case JsonValueKind.String:
                    return ExtractRolesFromRealmAccessJson(element.GetString(), depth + 1);

                default:
                    return [];
            }
        }

        if (value is string rawJson)
        {
            return ExtractRolesFromRealmAccessJson(rawJson, depth + 1);
        }

        if (value is IEnumerable<object?> items)
        {
            var roles = new List<string>();
            foreach (var item in items)
            {
                roles.AddRange(ExtractRolesFromRealmAccess(item, depth + 1));
            }

            return roles;
        }

        return [];
    }

    private static IReadOnlyList<string> ExtractRolesFromRealmAccessJson(string? rawJson, int depth = 0)
    {
        if (depth > MaxExtractionDepth || string.IsNullOrWhiteSpace(rawJson))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.String)
            {
                return ExtractRolesFromRealmAccess(doc.RootElement, depth + 1);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON payloads in AdditionalProperties.
        }

        return [];
    }

    private static IReadOnlyList<string> ExtractRoles(object? value) => value switch
    {
        JsonElement element => ExtractRolesFromJsonElement(element),
        string str => ExtractRolesFromString(str),
        IEnumerable<string> items => items
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .Select(static item => item.Trim())
            .ToArray(),
        IEnumerable<object?> items => items
            .Select(static item => item?.ToString())
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .Select(static item => item!.Trim())
            .ToArray(),
        _ => []
    };

    private static IReadOnlyList<string> ExtractRolesFromJsonElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
            {
                var roles = new List<string>();
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var value = item.GetString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            roles.Add(value.Trim());
                        }
                    }
                }
                return roles;
            }
            case JsonValueKind.String:
                return ExtractRolesFromString(element.GetString());
            case JsonValueKind.Object when element.TryGetProperty("roles", out var nestedRoles):
                return ExtractRolesFromJsonElement(nestedRoles);
            default:
                return [];
        }
    }

    private static IReadOnlyList<string> ExtractRolesFromString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    return ExtractRolesFromJsonElement(doc.RootElement);
                }
            }
            catch (JsonException)
            {
                return [];
            }
        }

        return [trimmed];
    }

    private static void ProjectHabilitation(RemoteUserAccount account, ClaimsIdentity identity)
    {
        if (!account.AdditionalProperties.TryGetValue(EnqueteClaimTypes.Habilitation, out var habilitationValue))
        {
            return;
        }

        var normalized = ExtractScalarString(habilitationValue);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        if (identity.HasClaim(EnqueteClaimTypes.Habilitation, normalized))
        {
            return;
        }

        foreach (var existing in identity.FindAll(EnqueteClaimTypes.Habilitation).ToList())
        {
            identity.RemoveClaim(existing);
        }

        identity.AddClaim(new Claim(EnqueteClaimTypes.Habilitation, normalized));
    }

    private static void EnsurePreferredUsername(RemoteUserAccount account, ClaimsIdentity identity)
    {
        if (identity.HasClaim(static c => c.Type == PreferredUsernameClaim && !string.IsNullOrWhiteSpace(c.Value)))
        {
            return;
        }

        string? username = null;
        if (account.AdditionalProperties.TryGetValue(PreferredUsernameClaim, out var rawUsername))
        {
            username = ExtractScalarString(rawUsername);
        }

        username ??= identity.FindFirst("name")?.Value
            ?? identity.FindFirst(ClaimTypes.Name)?.Value
            ?? identity.FindFirst("email")?.Value
            ?? identity.FindFirst(ClaimTypes.Email)?.Value
            ?? identity.FindFirst("sub")?.Value
            ?? identity.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if (!string.IsNullOrWhiteSpace(username))
        {
            identity.AddClaim(new Claim(PreferredUsernameClaim, username.Trim()));
        }
    }

    private static string? ExtractScalarString(object? value, int depth = 0)
    {
        if (depth > MaxExtractionDepth || value is null)
        {
            return null;
        }

        return value switch
        {
            JsonElement element => element.ValueKind switch
            {
                JsonValueKind.String => element.GetString()?.Trim(),
                JsonValueKind.Number => element.TryGetInt32(out var intValue)
                    ? intValue.ToString(CultureInfo.InvariantCulture)
                    : element.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Array => ExtractFirstScalarFromJsonArray(element, depth),
                _ => null
            },
            string str => str.Trim(),
            bool boolVal => boolVal ? "true" : "false",
            int intVal => intVal.ToString(CultureInfo.InvariantCulture),
            long longVal => longVal.ToString(CultureInfo.InvariantCulture),
            IEnumerable<object?> items => ExtractFirstScalarFromEnumerable(items, depth),
            _ => value.ToString()?.Trim()
        };
    }

    private static string? ExtractFirstScalarFromJsonArray(JsonElement arrayElement, int depth)
    {
        foreach (var item in arrayElement.EnumerateArray())
        {
            var scalar = ExtractScalarString(item, depth + 1);
            if (!string.IsNullOrWhiteSpace(scalar))
            {
                return scalar;
            }
        }

        return null;
    }

    private static string? ExtractFirstScalarFromEnumerable(IEnumerable<object?> items, int depth)
    {
        foreach (var item in items)
        {
            var scalar = ExtractScalarString(item, depth + 1);
            if (!string.IsNullOrWhiteSpace(scalar))
            {
                return scalar;
            }
        }

        return null;
    }
}
