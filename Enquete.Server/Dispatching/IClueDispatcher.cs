using Enquete.Server.Sessions;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;

namespace Enquete.Server.Dispatching;

/// <summary>
/// Service de répartition SignalR strictement cloisonnée des indices, événements et notifications de partie.
/// </summary>
public interface IClueDispatcher
{
    Task DispatchClueAsync(
        string sessionId,
        StoredClue storedClue,
        IReadOnlyCollection<SessionPlayerState> sessionPlayers,
        CancellationToken cancellationToken = default);

    Task DispatchEventAsync(
        string sessionId,
        StoredEvent storedEvent,
        IReadOnlyCollection<SessionPlayerState> sessionPlayers,
        CancellationToken cancellationToken = default);

    Task SendClueToUserAsync(
        string userId,
        ClueDto clue,
        CancellationToken cancellationToken = default);

    Task SendEventToUserAsync(
        string userId,
        GameEventDto gameEvent,
        CancellationToken cancellationToken = default);

    Task SendSnapshotToUserAsync(
        string userId,
        GameSnapshotDto snapshot,
        CancellationToken cancellationToken = default);

    Task SendSessionErrorToUserAsync(
        string userId,
        string sessionId,
        string message,
        CancellationToken cancellationToken = default);

    Task BroadcastLobbyStateAsync(
        string sessionId,
        SessionLobbyStateDto lobbyState,
        CancellationToken cancellationToken = default);

    Task BroadcastPhaseChangedAsync(
        string sessionId,
        GamePhase newPhase,
        CancellationToken cancellationToken = default);

    Task BroadcastTimerTickAsync(
        TimerTickDto timerTick,
        CancellationToken cancellationToken = default);

    Task BroadcastDebriefingAsync(
        DebriefingDto debriefing,
        CancellationToken cancellationToken = default);
}
