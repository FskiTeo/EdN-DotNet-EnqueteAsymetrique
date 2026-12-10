using System.Security.Claims;
using Enquete.Shared.Constants;
using Enquete.Shared.Enums;

namespace Enquete.Server.Auth;

/// <summary>
/// Helpers typés d'accès aux claims métier normalisés sur <see cref="ClaimsPrincipal"/>.
/// </summary>
public static class ClaimsPrincipalExtensions
{
    public static string? GetUserId(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var nameIdentifier = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrWhiteSpace(nameIdentifier))
        {
            return nameIdentifier;
        }

        var sub = principal.FindFirstValue(KeycloakClaimsTransformation.SubjectClaimType);
        return string.IsNullOrWhiteSpace(sub) ? null : sub;
    }

    public static string? GetUserName(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        if (!string.IsNullOrWhiteSpace(principal.Identity?.Name))
        {
            return principal.Identity.Name;
        }

        var preferredUsername = principal.FindFirstValue(KeycloakClaimsTransformation.PreferredUsernameClaimType);
        if (!string.IsNullOrWhiteSpace(preferredUsername))
        {
            return preferredUsername;
        }

        var name = principal.FindFirstValue(ClaimTypes.Name);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public static IReadOnlySet<GameRole> GetGameRoles(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var roles = new HashSet<GameRole>();
        foreach (var claim in principal.FindAll(ClaimTypes.Role))
        {
            if (GameRoleExtensions.TryParseKeycloakRole(claim.Value, out var role))
            {
                roles.Add(role);
            }
        }

        return roles;
    }

    public static HabilitationLevel GetHabilitationLevel(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        return KeycloakClaimsTransformation.ResolveHabilitationLevel(
            principal.FindAll(EnqueteClaimTypes.Habilitation));
    }
}
