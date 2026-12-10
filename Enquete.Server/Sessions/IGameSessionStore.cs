using System.Diagnostics.CodeAnalysis;
using Enquete.Shared.Dtos;

namespace Enquete.Server.Sessions;

/// <summary>
/// Contrat thread-safe de stockage en mémoire des sessions d'enquête.
/// </summary>
public interface IGameSessionStore
{
    /// <summary>
    /// Crée et enregistre une nouvelle session en phase Lobby.
    /// </summary>
    SessionSummaryDto CreateSession(
        string scenarioId,
        string scenarioTitle,
        string hostUserId,
        int minPlayers,
        int maxPlayers,
        int remainingSeconds = 0,
        string? sessionId = null);

    /// <summary>
    /// Tente de lire le résumé public d'une session.
    /// </summary>
    bool TryGetSessionSummary(string sessionId, [NotNullWhen(true)] out SessionSummaryDto? summary);

    /// <summary>
    /// Retourne la liste ordonnée des résumés de toutes les sessions présentes dans le store.
    /// </summary>
    IReadOnlyList<SessionSummaryDto> ListSessions();

    /// <summary>
    /// Exécute une lecture atomique sous le verrou dédié de la session.
    /// </summary>
    bool TryRead<TResult>(
        string sessionId,
        Func<GameSessionState, TResult> reader,
        [MaybeNullWhen(false)] out TResult result);

    /// <summary>
    /// Exécute une mutation atomique sous le verrou dédié de la session.
    /// </summary>
    bool TryUpdate<TResult>(
        string sessionId,
        Func<GameSessionState, TResult> mutator,
        [MaybeNullWhen(false)] out TResult result);

    /// <summary>
    /// Retourne les identifiants des sessions non terminées (<see cref="Enquete.Shared.Enums.GamePhase.Terminee"/> exclu).
    /// </summary>
    IReadOnlyList<string> GetActiveSessionIds();

    /// <summary>
    /// Retourne les identifiants des sessions auxquelles appartient l'utilisateur indiqué.
    /// </summary>
    IReadOnlyList<string> GetSessionIdsForUser(string userId);

    /// <summary>
    /// Retourne les identifiants des sessions associées à l'identifiant de connexion SignalR indiqué.
    /// </summary>
    IReadOnlyList<string> GetSessionIdsForConnection(string connectionId);

    /// <summary>
    /// Supprime une session du store.
    /// </summary>
    bool TryRemoveSession(string sessionId);
}
