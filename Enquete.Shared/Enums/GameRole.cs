using Enquete.Shared.Constants;

namespace Enquete.Shared.Enums;

/// <summary>
/// Rôles asymétriques des participants dans une partie d'enquête.
/// </summary>
public enum GameRole
{
    Enqueteur = 0,
    Analyste = 1,
    AgentDouble = 2,
    MaitreDuJeu = 3
}

/// <summary>
/// Méthodes de conversion strictes entre <see cref="GameRole"/> et les rôles snake_case Keycloak.
/// </summary>
public static class GameRoleExtensions
{
    public static string ToKeycloakRole(this GameRole role) => role switch
    {
        GameRole.Enqueteur => EnqueteRoles.Enqueteur,
        GameRole.Analyste => EnqueteRoles.Analyste,
        GameRole.AgentDouble => EnqueteRoles.AgentDouble,
        GameRole.MaitreDuJeu => EnqueteRoles.MaitreDuJeu,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Rôle de jeu inconnu.")
    };

    public static bool TryParseKeycloakRole(string? roleName, out GameRole role)
    {
        switch (roleName)
        {
            case EnqueteRoles.Enqueteur:
                role = GameRole.Enqueteur;
                return true;
            case EnqueteRoles.Analyste:
                role = GameRole.Analyste;
                return true;
            case EnqueteRoles.AgentDouble:
                role = GameRole.AgentDouble;
                return true;
            case EnqueteRoles.MaitreDuJeu:
                role = GameRole.MaitreDuJeu;
                return true;
            default:
                role = default;
                return false;
        }
    }
}
