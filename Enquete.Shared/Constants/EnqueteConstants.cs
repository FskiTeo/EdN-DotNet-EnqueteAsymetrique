using Enquete.Shared.Enums;

namespace Enquete.Shared.Constants;

/// <summary>
/// Constantes générales du protocole SignalR d'enquête.
/// </summary>
public static class EnqueteConstants
{
    public const string HubPath = "/hubs/enquete";
}

/// <summary>
/// Noms exacts des rôles configurés dans Keycloak (realm_access.roles).
/// </summary>
public static class EnqueteRoles
{
    public const string Enqueteur = "enqueteur";
    public const string Analyste = "analyste";
    public const string AgentDouble = "agent_double";
    public const string MaitreDuJeu = "maitre_du_jeu";

    public static readonly IReadOnlyList<string> All =
    [
        Enqueteur,
        Analyste,
        AgentDouble,
        MaitreDuJeu
    ];
}

/// <summary>
/// Noms des claims JWT utilisés pour l'autorisation et l'habilitation.
/// </summary>
public static class EnqueteClaimTypes
{
    public const string Habilitation = "habilitation";
    public const string RealmAccess = "realm_access";
}

/// <summary>
/// Générateurs déterministes des noms de groupes SignalR pour le cloisonnement des diffusions.
/// </summary>
public static class EnqueteGroups
{
    public static string Session(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return $"session:{sessionId.Trim()}";
    }

    public static string Role(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        return $"role:{role.Trim().ToLowerInvariant()}";
    }

    public static string Role(GameRole role) => Role(role.ToKeycloakRole());

    public static string SessionRole(string sessionId, string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        return $"session:{sessionId.Trim()}:role:{role.Trim().ToLowerInvariant()}";
    }

    public static string SessionRole(string sessionId, GameRole role) =>
        SessionRole(sessionId, role.ToKeycloakRole());

    public static string SessionHabilitation(string sessionId, int habilitationLevel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return $"session:{sessionId.Trim()}:hab:{habilitationLevel}";
    }

    public static string SessionHabilitation(string sessionId, HabilitationLevel habilitation) =>
        SessionHabilitation(sessionId, (int)habilitation);

    public static string SessionHabilitation(string sessionId, string habilitation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(habilitation);

        var trimmed = habilitation.Trim();
        if (int.TryParse(trimmed, out var numericLevel))
        {
            return SessionHabilitation(sessionId, numericLevel);
        }

        if (Enum.TryParse<HabilitationLevel>(trimmed, ignoreCase: true, out var enumLevel))
        {
            return SessionHabilitation(sessionId, enumLevel);
        }

        return $"session:{sessionId.Trim()}:hab:{trimmed.ToLowerInvariant()}";
    }
}
