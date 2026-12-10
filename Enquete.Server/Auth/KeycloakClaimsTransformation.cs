using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Enquete.Shared.Constants;
using Enquete.Shared.Enums;
using Microsoft.AspNetCore.Authentication;

namespace Enquete.Server.Auth;

/// <summary>
/// Transforme les claims JWT Keycloak (<c>realm_access</c>, <c>habilitation</c>, <c>sub</c>)
/// vers les claims canoniques utilisés par SignalR et l'autorisation ASP.NET Core.
/// </summary>
public sealed class KeycloakClaimsTransformation : IClaimsTransformation
{
    public const string RealmAccessRolesClaimType = "realm_access.roles";
    public const string SubjectClaimType = "sub";
    public const string PreferredUsernameClaimType = "preferred_username";

    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        if (principal.Identity is not ClaimsIdentity { IsAuthenticated: true })
        {
            return Task.FromResult(principal);
        }

        var clone = new ClaimsPrincipal(principal.Identities.Select(i => i.Clone()));
        if (clone.Identity is not ClaimsIdentity identity)
        {
            return Task.FromResult(principal);
        }

        ProjectGameRoles(identity);
        NormalizeHabilitation(identity);
        ProjectNameIdentifier(identity);

        return Task.FromResult(clone);
    }

    private static void ProjectGameRoles(ClaimsIdentity identity)
    {
        var existingRoles = new HashSet<string>(
            identity.FindAll(ClaimTypes.Role).Select(c => c.Value),
            StringComparer.Ordinal);

        foreach (var claim in identity.FindAll(EnqueteClaimTypes.RealmAccess).ToList())
        {
            foreach (var roleName in ExtractRolesFromRealmAccessJson(claim.Value))
            {
                TryAddRole(identity, existingRoles, roleName);
            }
        }

        foreach (var claim in identity.FindAll(RealmAccessRolesClaimType).ToList())
        {
            foreach (var roleName in ExtractRolesFromRealmAccessRolesClaim(claim.Value))
            {
                TryAddRole(identity, existingRoles, roleName);
            }
        }
    }

    private static IEnumerable<string> ExtractRolesFromRealmAccessJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("roles", out var rolesElement) ||
                rolesElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return ExtractStringArray(rolesElement);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IEnumerable<string> ExtractRolesFromRealmAccessRolesClaim(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var trimmed = value.Trim();
        if (!trimmed.StartsWith('['))
        {
            return [trimmed];
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return ExtractStringArray(document.RootElement);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<string> ExtractStringArray(JsonElement arrayElement)
    {
        var roles = new List<string>();
        foreach (var item in arrayElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    roles.Add(value);
                }
            }
        }

        return roles;
    }

    private static void TryAddRole(ClaimsIdentity identity, HashSet<string> existingRoles, string? roleName)
    {
        if (!GameRoleExtensions.TryParseKeycloakRole(roleName, out var gameRole))
        {
            return;
        }

        var canonicalRole = gameRole.ToKeycloakRole();
        if (existingRoles.Add(canonicalRole))
        {
            identity.AddClaim(new Claim(ClaimTypes.Role, canonicalRole));
        }
    }

    private static void NormalizeHabilitation(ClaimsIdentity identity)
    {
        var existingClaims = identity.FindAll(EnqueteClaimTypes.Habilitation).ToList();
        var level = ResolveHabilitationLevel(existingClaims);
        var canonicalValue = ((int)level).ToString(CultureInfo.InvariantCulture);

        if (existingClaims.Count == 1 &&
            string.Equals(existingClaims[0].Value, canonicalValue, StringComparison.Ordinal))
        {
            return;
        }

        foreach (var claim in existingClaims)
        {
            identity.RemoveClaim(claim);
        }

        identity.AddClaim(new Claim(EnqueteClaimTypes.Habilitation, canonicalValue));
    }

    internal static HabilitationLevel ResolveHabilitationLevel(IEnumerable<Claim> claims)
    {
        HabilitationLevel? resolved = null;
        var hasAny = false;

        foreach (var claim in claims)
        {
            hasAny = true;
            if (!TryParseHabilitationLevel(claim.Value, out var parsed))
            {
                return HabilitationLevel.Public;
            }

            resolved = resolved is null || parsed < resolved.Value
                ? parsed
                : resolved;
        }

        return hasAny && resolved.HasValue ? resolved.Value : HabilitationLevel.Public;
    }

    internal static bool TryParseHabilitationLevel(string? rawValue, out HabilitationLevel level)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            level = HabilitationLevel.Public;
            return false;
        }

        var trimmed = rawValue.Trim();

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericValue))
        {
            if (Enum.IsDefined((HabilitationLevel)numericValue))
            {
                level = (HabilitationLevel)numericValue;
                return true;
            }

            level = HabilitationLevel.Public;
            return false;
        }

        if (Enum.TryParse<HabilitationLevel>(trimmed, ignoreCase: true, out var enumValue) &&
            Enum.IsDefined(enumValue) &&
            string.Equals(enumValue.ToString(), trimmed, StringComparison.OrdinalIgnoreCase))
        {
            level = enumValue;
            return true;
        }

        level = HabilitationLevel.Public;
        return false;
    }

    private static void ProjectNameIdentifier(ClaimsIdentity identity)
    {
        if (identity.HasClaim(c => c.Type == ClaimTypes.NameIdentifier))
        {
            return;
        }

        var subClaim = identity.FindFirst(SubjectClaimType);
        if (subClaim is null || string.IsNullOrWhiteSpace(subClaim.Value))
        {
            return;
        }

        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, subClaim.Value));
    }
}
