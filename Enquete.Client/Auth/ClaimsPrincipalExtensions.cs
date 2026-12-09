using System.Globalization;
using System.Security.Claims;
using Enquete.Shared.Constants;
using Enquete.Shared.Enums;

namespace Enquete.Client.Auth;

/// <summary>
/// Méthodes d'aide pour extraire les informations de session d'un <see cref="ClaimsPrincipal"/>.
/// </summary>
public static class ClaimsPrincipalExtensions
{
    public static string GetDisplayName(this ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);

        var preferredUsername = user.FindFirst("preferred_username")?.Value;
        if (!string.IsNullOrWhiteSpace(preferredUsername))
        {
            return preferredUsername;
        }

        if (!string.IsNullOrWhiteSpace(user.Identity?.Name))
        {
            return user.Identity.Name;
        }

        return "Utilisateur";
    }

    public static IReadOnlyList<string> GetEnqueteRoles(this ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);

        return EnqueteRoles.All.Where(user.IsInRole).ToArray();
    }

    public static string? GetHabilitationDisplay(this ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);

        var rawValue = user.FindFirst(EnqueteClaimTypes.Habilitation)?.Value;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return null;
        }

        var trimmed = rawValue.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric) &&
            Enum.IsDefined(typeof(HabilitationLevel), numeric))
        {
            return $"{(HabilitationLevel)numeric} ({numeric})";
        }

        if (Enum.TryParse<HabilitationLevel>(trimmed, ignoreCase: true, out var level))
        {
            return $"{level} ({(int)level})";
        }

        return trimmed;
    }
}
