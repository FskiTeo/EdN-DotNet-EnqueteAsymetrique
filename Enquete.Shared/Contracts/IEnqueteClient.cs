using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;

namespace Enquete.Shared.Contracts;

/// <summary>
/// Contrat SignalR Serveur -> Client typé pour les notifications de partie.
/// </summary>
public interface IEnqueteClient
{
    Task ReceiveLobbyState(SessionLobbyStateDto lobbyState);

    Task ReceivePhaseChanged(string sessionId, GamePhase newPhase);

    Task ReceiveClue(ClueDto clue);

    Task ReceiveEvent(GameEventDto gameEvent);

    Task ReceiveTimerTick(TimerTickDto timerTick);

    Task ReceiveSnapshot(GameSnapshotDto snapshot);

    Task ReceiveDebriefing(DebriefingDto debriefing);

    Task ReceiveSessionError(string sessionId, string message);
}
