using Enquete.Server.Hubs;
using Enquete.Server.Sessions;
using Enquete.Shared.Constants;
using Enquete.Shared.Contracts;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;
using Microsoft.AspNetCore.SignalR;

namespace Enquete.Server.Dispatching;

/// <summary>
/// Répartiteur SignalR garantissant le cloisonnement strict des indices, événements et notifications.
/// </summary>
public sealed class ClueDispatcher(IHubContext<EnqueteHub, IEnqueteClient> hubContext) : IClueDispatcher
{
    private readonly IHubContext<EnqueteHub, IEnqueteClient> _hubContext =
        hubContext ?? throw new ArgumentNullException(nameof(hubContext));

    public Task DispatchClueAsync(
        string sessionId,
        StoredClue storedClue,
        IReadOnlyCollection<SessionPlayerState> sessionPlayers,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(storedClue);
        ArgumentNullException.ThrowIfNull(storedClue.Clue);
        ArgumentNullException.ThrowIfNull(storedClue.AllowedUserIds);
        ArgumentNullException.ThrowIfNull(sessionPlayers);

        return DispatchClassifiedAsync(
            sessionId,
            storedClue.Clue.Confidentiality,
            storedClue.AllowedUserIds,
            sessionPlayers,
            player => storedClue.IsClueVisibleTo(player),
            client => client.ReceiveClue(storedClue.Clue),
            cancellationToken);
    }

    public Task DispatchEventAsync(
        string sessionId,
        StoredEvent storedEvent,
        IReadOnlyCollection<SessionPlayerState> sessionPlayers,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(storedEvent);
        ArgumentNullException.ThrowIfNull(storedEvent.Event);
        ArgumentNullException.ThrowIfNull(storedEvent.AllowedUserIds);
        ArgumentNullException.ThrowIfNull(sessionPlayers);

        return DispatchClassifiedAsync(
            sessionId,
            storedEvent.Confidentiality,
            storedEvent.AllowedUserIds,
            sessionPlayers,
            player => storedEvent.IsEventVisibleTo(player),
            client => client.ReceiveEvent(storedEvent.Event),
            cancellationToken);
    }

    public Task SendClueToUserAsync(
        string userId,
        ClueDto clue,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(clue);
        cancellationToken.ThrowIfCancellationRequested();

        return _hubContext.Clients.User(userId).ReceiveClue(clue);
    }

    public Task SendEventToUserAsync(
        string userId,
        GameEventDto gameEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(gameEvent);
        cancellationToken.ThrowIfCancellationRequested();

        return _hubContext.Clients.User(userId).ReceiveEvent(gameEvent);
    }

    public Task SendSnapshotToUserAsync(
        string userId,
        GameSnapshotDto snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();

        return _hubContext.Clients.User(userId).ReceiveSnapshot(snapshot);
    }

    public Task SendSessionErrorToUserAsync(
        string userId,
        string sessionId,
        string message,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        cancellationToken.ThrowIfCancellationRequested();

        return _hubContext.Clients.User(userId).ReceiveSessionError(sessionId, message);
    }

    public Task BroadcastLobbyStateAsync(
        string sessionId,
        SessionLobbyStateDto lobbyState,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(lobbyState);
        cancellationToken.ThrowIfCancellationRequested();

        return _hubContext.Clients.Group(EnqueteGroups.Session(sessionId)).ReceiveLobbyState(lobbyState);
    }

    public Task BroadcastPhaseChangedAsync(
        string sessionId,
        GamePhase newPhase,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        cancellationToken.ThrowIfCancellationRequested();

        return _hubContext.Clients.Group(EnqueteGroups.Session(sessionId)).ReceivePhaseChanged(sessionId, newPhase);
    }

    public Task BroadcastTimerTickAsync(
        TimerTickDto timerTick,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timerTick);
        ArgumentException.ThrowIfNullOrWhiteSpace(timerTick.SessionId, nameof(timerTick));
        cancellationToken.ThrowIfCancellationRequested();

        return _hubContext.Clients.Group(EnqueteGroups.Session(timerTick.SessionId)).ReceiveTimerTick(timerTick);
    }

    public Task BroadcastDebriefingAsync(
        DebriefingDto debriefing,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(debriefing);
        ArgumentException.ThrowIfNullOrWhiteSpace(debriefing.SessionId, nameof(debriefing));
        cancellationToken.ThrowIfCancellationRequested();

        return _hubContext.Clients.Group(EnqueteGroups.Session(debriefing.SessionId)).ReceiveDebriefing(debriefing);
    }

    private async Task DispatchClassifiedAsync(
        string sessionId,
        ConfidentialityLevel confidentiality,
        IReadOnlySet<string> allowedUserIds,
        IReadOnlyCollection<SessionPlayerState> sessionPlayers,
        Func<SessionPlayerState, bool> isVisibleTo,
        Func<IEnqueteClient, Task> sendAsync,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Diffusion par groupe uniquement si aucun partage individuel ne modifie la portée.
        if (confidentiality == ConfidentialityLevel.Public && allowedUserIds.Count == 0)
        {
            await sendAsync(_hubContext.Clients.Group(EnqueteGroups.Session(sessionId)));
            return;
        }

        if (confidentiality == ConfidentialityLevel.MaitreDuJeu && allowedUserIds.Count == 0)
        {
            await sendAsync(_hubContext.Clients.Group(EnqueteGroups.SessionRole(sessionId, GameRole.MaitreDuJeu)));
            return;
        }

        var recipientUserIds = ResolveAuthorizedUserIds(sessionPlayers, isVisibleTo);
        foreach (var userId in recipientUserIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await sendAsync(_hubContext.Clients.User(userId));
        }
    }

    private static List<string> ResolveAuthorizedUserIds(
        IReadOnlyCollection<SessionPlayerState> sessionPlayers,
        Func<SessionPlayerState, bool> isVisibleTo)
    {
        var recipientUserIds = new List<string>();
        var seenUserIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var player in sessionPlayers)
        {
            ArgumentNullException.ThrowIfNull(player);

            if (string.IsNullOrWhiteSpace(player.UserId))
            {
                continue;
            }

            if (isVisibleTo(player) && seenUserIds.Add(player.UserId))
            {
                recipientUserIds.Add(player.UserId);
            }
        }

        return recipientUserIds;
    }
}
