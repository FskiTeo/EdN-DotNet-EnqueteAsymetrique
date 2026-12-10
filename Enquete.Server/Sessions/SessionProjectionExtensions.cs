using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;

namespace Enquete.Server.Sessions;

/// <summary>
/// Projections et règles de filtrage strictement cloisonnées entre l'état interne et les DTOs publics.
/// </summary>
public static class SessionProjectionExtensions
{
    public static SessionSummaryDto ToSummaryDto(this GameSessionState session)
    {
        ArgumentNullException.ThrowIfNull(session);

        return new SessionSummaryDto(
            session.SessionId,
            session.ScenarioId,
            session.Phase,
            session.Players.Count,
            session.MaxPlayers,
            session.CreatedAtUtc,
            session.ScenarioTitle);
    }

    public static SessionLobbyStateDto ToLobbyStateDto(this GameSessionState session)
    {
        ArgumentNullException.ThrowIfNull(session);

        var players = session.Players.Values
            .OrderBy(p => p.DisplayName, StringComparer.Ordinal)
            .ThenBy(p => p.UserId, StringComparer.Ordinal)
            .Select(p => new PlayerPublicDto(
                p.UserId,
                p.DisplayName,
                p.IsConnected,
                IsGameMaster: p.Role == GameRole.MaitreDuJeu))
            .ToArray();

        var canStart = session.Phase == GamePhase.Lobby && session.Players.Count >= session.MinPlayers;

        return new SessionLobbyStateDto(
            session.SessionId,
            session.ScenarioId,
            session.Phase,
            players,
            canStart,
            session.HostUserId,
            session.ScenarioTitle);
    }

    public static bool IsClueVisibleTo(this StoredClue storedClue, SessionPlayerState player)
    {
        ArgumentNullException.ThrowIfNull(storedClue);
        ArgumentNullException.ThrowIfNull(player);

        if (player.Role == GameRole.MaitreDuJeu)
        {
            return true;
        }

        if (storedClue.AllowedUserIds.Contains(player.UserId))
        {
            return true;
        }

        if (player.DiscoveredClueIds.Contains(storedClue.Clue.ClueId))
        {
            return true;
        }

        return IsAuthorizedByClassification(
            storedClue.Clue.Confidentiality,
            storedClue.Clue.RequiredHabilitation,
            storedClue.AllowedRoles,
            player);
    }

    public static bool IsEventVisibleTo(this StoredEvent storedEvent, SessionPlayerState player)
    {
        ArgumentNullException.ThrowIfNull(storedEvent);
        ArgumentNullException.ThrowIfNull(player);

        if (player.Role == GameRole.MaitreDuJeu)
        {
            return true;
        }

        if (storedEvent.AllowedUserIds.Contains(player.UserId))
        {
            return true;
        }

        return IsAuthorizedByClassification(
            storedEvent.Confidentiality,
            storedEvent.RequiredHabilitation,
            storedEvent.AllowedRoles,
            player);
    }

    private static bool IsAuthorizedByClassification(
        ConfidentialityLevel confidentiality,
        HabilitationLevel requiredHabilitation,
        IReadOnlySet<GameRole> allowedRoles,
        SessionPlayerState player) =>
        confidentiality switch
        {
            ConfidentialityLevel.MaitreDuJeu => false,
            ConfidentialityLevel.Public => true,
            ConfidentialityLevel.SecretCamp =>
                allowedRoles.Contains(player.Role) &&
                player.Habilitation >= requiredHabilitation,
            ConfidentialityLevel.Restreint or ConfidentialityLevel.Confidentiel =>
                (allowedRoles.Count == 0 || allowedRoles.Contains(player.Role)) &&
                player.Habilitation >= requiredHabilitation,
            _ => false
        };
}
