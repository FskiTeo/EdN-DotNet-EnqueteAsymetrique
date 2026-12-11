using System.Security.Claims;
using Enquete.Server.Auth;
using Enquete.Shared.Enums;
using Microsoft.AspNetCore.SignalR;

namespace Enquete.Server.Game;

/// <summary>
/// Règles déterministes de résolution du rôle principal et des actions autorisées par phase.
/// </summary>
public static class GameActionPolicy
{
    private static readonly ActionType[] NoActions = [];
    private static readonly ActionType[] BriefingActions = [ActionType.TransmettreIndice];
    private static readonly ActionType[] GameMasterActiveActions = [ActionType.TransmettreIndice];
    private static readonly ActionType[] InvestigatorEnqueteActions =
    [
        ActionType.Inspecter,
        ActionType.TransmettreIndice,
        ActionType.Accuser
    ];
    private static readonly ActionType[] AgentDoubleEnqueteActions =
    [
        ActionType.Inspecter,
        ActionType.TransmettreIndice,
        ActionType.Accuser,
        ActionType.Saboter
    ];
    private static readonly ActionType[] DeliberationPlayerActions =
    [
        ActionType.TransmettreIndice,
        ActionType.Accuser
    ];

    public static GameRole ResolvePrimaryRole(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);

        var roles = user.GetGameRoles();

        if (roles.Contains(GameRole.MaitreDuJeu))
        {
            return GameRole.MaitreDuJeu;
        }

        if (roles.Contains(GameRole.AgentDouble))
        {
            return GameRole.AgentDouble;
        }

        if (roles.Contains(GameRole.Analyste))
        {
            return GameRole.Analyste;
        }

        if (roles.Contains(GameRole.Enqueteur))
        {
            return GameRole.Enqueteur;
        }

        throw new HubException("Aucun rôle métier valide attribué.");
    }

    public static IReadOnlyList<ActionType> GetAllowedActions(GameRole role, GamePhase phase)
    {
        if (!Enum.IsDefined(role))
        {
            return NoActions;
        }

        return phase switch
        {
            GamePhase.Lobby or GamePhase.Terminee => NoActions,
            GamePhase.Briefing => BriefingActions,
            GamePhase.Enquete => role switch
            {
                GameRole.Enqueteur or GameRole.Analyste => InvestigatorEnqueteActions,
                GameRole.AgentDouble => AgentDoubleEnqueteActions,
                GameRole.MaitreDuJeu => GameMasterActiveActions,
                _ => NoActions
            },
            GamePhase.Deliberation => role switch
            {
                GameRole.Enqueteur or GameRole.Analyste or GameRole.AgentDouble => DeliberationPlayerActions,
                GameRole.MaitreDuJeu => GameMasterActiveActions,
                _ => NoActions
            },
            _ => NoActions
        };
    }

    public static bool IsActionAllowed(GameRole role, GamePhase phase, ActionType action)
    {
        var allowed = GetAllowedActions(role, phase);
        for (var i = 0; i < allowed.Count; i++)
        {
            if (allowed[i] == action)
            {
                return true;
            }
        }

        return false;
    }
}
