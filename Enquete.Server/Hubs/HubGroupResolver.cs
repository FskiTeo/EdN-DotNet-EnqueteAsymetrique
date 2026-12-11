using System.Globalization;
using System.Security.Claims;
using Enquete.Server.Auth;
using Enquete.Shared.Constants;
using Enquete.Shared.Enums;

namespace Enquete.Server.Hubs;

/// <summary>
/// Calcule de façon déterministe les groupes SignalR d'une connexion à partir des claims serveur.
/// </summary>
public static class HubGroupResolver
{
    public static string HabilitationGroup(int level)
    {
        if (!Enum.IsDefined((HabilitationLevel)level))
        {
            throw new ArgumentOutOfRangeException(
                nameof(level),
                level,
                "Niveau d'habilitation invalide.");
        }

        return string.Create(CultureInfo.InvariantCulture, $"hab:{level}");
    }

    public static string HabilitationGroup(HabilitationLevel level)
    {
        if (!Enum.IsDefined(level))
        {
            throw new ArgumentOutOfRangeException(
                nameof(level),
                level,
                "Niveau d'habilitation invalide.");
        }

        return HabilitationGroup((int)level);
    }

    public static IReadOnlyList<string> ResolveConnectionGroups(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);

        var groups = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var role in user.GetGameRoles().OrderBy(r => (int)r))
        {
            var roleGroup = EnqueteGroups.Role(role);
            if (seen.Add(roleGroup))
            {
                groups.Add(roleGroup);
            }
        }

        var maxHabilitation = (int)user.GetHabilitationLevel();
        for (var lvl = 0; lvl <= maxHabilitation; lvl++)
        {
            var habGroup = HabilitationGroup(lvl);
            if (seen.Add(habGroup))
            {
                groups.Add(habGroup);
            }
        }

        return groups.AsReadOnly();
    }

    public static IReadOnlyList<string> ResolveSessionGroups(
        string sessionId,
        GameRole role,
        HabilitationLevel habilitation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        if (!Enum.IsDefined(role))
        {
            throw new ArgumentOutOfRangeException(
                nameof(role),
                role,
                "Rôle de jeu invalide.");
        }

        if (!Enum.IsDefined(habilitation))
        {
            throw new ArgumentOutOfRangeException(
                nameof(habilitation),
                habilitation,
                "Niveau d'habilitation invalide.");
        }

        var groups = new List<string>
        {
            EnqueteGroups.Session(sessionId),
            EnqueteGroups.SessionRole(sessionId, role)
        };

        var maxHabilitation = (int)habilitation;
        for (var lvl = 0; lvl <= maxHabilitation; lvl++)
        {
            groups.Add(EnqueteGroups.SessionHabilitation(sessionId, lvl));
        }

        return groups.AsReadOnly();
    }
}
