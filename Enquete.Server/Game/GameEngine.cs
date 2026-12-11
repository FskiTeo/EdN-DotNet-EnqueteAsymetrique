using System.Security.Claims;
using Enquete.Server.Auth;
using Enquete.Server.Dispatching;
using Enquete.Server.Hubs;
using Enquete.Server.Scenarios;
using Enquete.Server.Sessions;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace Enquete.Server.Game;

/// <summary>
/// Moteur de jeu autoritatif côté serveur gérant les sessions, actions et diffusions cloisonnées.
/// </summary>
public sealed class GameEngine(
    IGameSessionStore sessionStore,
    IScenarioProvider scenarioProvider,
    IClueDispatcher clueDispatcher,
    TimeProvider timeProvider,
    ILogger<GameEngine>? logger = null) : IGameEngine
{
    private const string SabotagedInspectionMessage =
        "Inspection effectuée : la piste semble altérée ou inexploitable.";

    private readonly IGameSessionStore _sessionStore =
        sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));

    private readonly IScenarioProvider _scenarioProvider =
        scenarioProvider ?? throw new ArgumentNullException(nameof(scenarioProvider));

    private readonly IClueDispatcher _clueDispatcher =
        clueDispatcher ?? throw new ArgumentNullException(nameof(clueDispatcher));

    private readonly TimeProvider _timeProvider =
        timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    private readonly ILogger<GameEngine>? _logger = logger;

    public IReadOnlyList<ScenarioSummaryDto> ListScenarios() =>
        _scenarioProvider.ListScenarios();

    public IReadOnlyList<SessionSummaryDto> ListSessions() =>
        _sessionStore.ListSessions();

    public Task<SessionJoinResult> CreateSessionAsync(
        ClaimsPrincipal caller,
        string connectionId,
        CreateSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        if (request is null || string.IsNullOrWhiteSpace(request.ScenarioId))
        {
            throw new HubException("Identifiant de scénario invalide.");
        }

        var identity = ResolveCallerIdentity(caller);
        if (identity.Role != GameRole.MaitreDuJeu)
        {
            throw new HubException("Seul un Maître du Jeu peut créer une session.");
        }

        var scenarioId = request.ScenarioId.Trim();
        if (!_scenarioProvider.TryGetScenario(scenarioId, out var scenario))
        {
            throw new HubException($"Scénario introuvable : '{scenarioId}'.");
        }

        var summary = _sessionStore.CreateSession(
            scenario.ScenarioId,
            scenario.Title,
            identity.UserId,
            scenario.MinPlayers,
            scenario.MaxPlayers);

        if (!_sessionStore.TryUpdate(
                summary.SessionId,
                state =>
                {
                    var hostPlayer = new SessionPlayerState
                    {
                        UserId = identity.UserId,
                        DisplayName = identity.DisplayName,
                        Role = identity.Role,
                        Habilitation = identity.Habilitation,
                        IsConnected = true
                    };
                    hostPlayer.ConnectionIds.Add(connectionId);

                    state.Players[identity.UserId] = hostPlayer;
                    return state.ToLobbyStateDto();
                },
                out var lobbyState) || lobbyState is null)
        {
            throw new HubException("Impossible d'initialiser la session.");
        }

        var sessionGroups = HubGroupResolver.ResolveSessionGroups(
            summary.SessionId,
            identity.Role,
            identity.Habilitation);

        return Task.FromResult(new SessionJoinResult(lobbyState, sessionGroups));
    }

    public async Task<SessionJoinResult> JoinSessionAsync(
        ClaimsPrincipal caller,
        string connectionId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new HubException("Identifiant de session invalide.");
        }

        var identity = ResolveCallerIdentity(caller);
        var normalizedSessionId = sessionId.Trim();

        if (!_sessionStore.TryUpdate(
                normalizedSessionId,
                state =>
                {
                    if (state.Players.TryGetValue(identity.UserId, out var existingPlayer))
                    {
                        existingPlayer.ConnectionIds.Add(connectionId);
                        existingPlayer.IsConnected = true;
                        existingPlayer.DisplayName = identity.DisplayName;

                        return new JoinMutationOutcome(
                            Error: null,
                            LobbyState: state.ToLobbyStateDto(),
                            Role: existingPlayer.Role,
                            Habilitation: existingPlayer.Habilitation);
                    }

                    if (state.Phase != GamePhase.Lobby)
                    {
                        return new JoinMutationOutcome(
                            Error: "La partie a déjà commencé : impossible de rejoindre en tant que nouveau joueur.",
                            LobbyState: null,
                            Role: default,
                            Habilitation: default);
                    }

                    if (state.Players.Count >= state.MaxPlayers)
                    {
                        return new JoinMutationOutcome(
                            Error: "La session est complète.",
                            LobbyState: null,
                            Role: default,
                            Habilitation: default);
                    }

                    var player = new SessionPlayerState
                    {
                        UserId = identity.UserId,
                        DisplayName = identity.DisplayName,
                        Role = identity.Role,
                        Habilitation = identity.Habilitation,
                        IsConnected = true
                    };
                    player.ConnectionIds.Add(connectionId);

                    state.Players[identity.UserId] = player;

                    return new JoinMutationOutcome(
                        Error: null,
                        LobbyState: state.ToLobbyStateDto(),
                        Role: player.Role,
                        Habilitation: player.Habilitation);
                },
                out var outcome) || outcome is null)
        {
            throw new HubException($"Session introuvable : '{normalizedSessionId}'.");
        }

        if (outcome.Error is not null)
        {
            throw new HubException(outcome.Error);
        }

        await _clueDispatcher.BroadcastLobbyStateAsync(
            normalizedSessionId,
            outcome.LobbyState!,
            cancellationToken);

        var sessionGroups = HubGroupResolver.ResolveSessionGroups(
            normalizedSessionId,
            outcome.Role,
            outcome.Habilitation);

        return new SessionJoinResult(outcome.LobbyState!, sessionGroups);
    }

    public async Task<IReadOnlyList<string>> LeaveSessionAsync(
        ClaimsPrincipal caller,
        string connectionId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new HubException("Identifiant de session invalide.");
        }

        var identity = ResolveCallerIdentity(caller);
        var normalizedSessionId = sessionId.Trim();

        if (!_sessionStore.TryUpdate(
                normalizedSessionId,
                state =>
                {
                    if (!state.Players.TryGetValue(identity.UserId, out var player))
                    {
                        return new LeaveMutationOutcome(
                            Error: "Vous n'êtes pas membre de cette session.",
                            SessionGroups: [],
                            ShouldRemoveSession: false,
                            LobbyStateToBroadcast: null);
                    }

                    var groups = HubGroupResolver.ResolveSessionGroups(
                        normalizedSessionId,
                        player.Role,
                        player.Habilitation);

                    player.ConnectionIds.Remove(connectionId);
                    player.IsConnected = player.ConnectionIds.Count > 0;

                    if (state.Phase != GamePhase.Lobby)
                    {
                        return new LeaveMutationOutcome(
                            Error: null,
                            SessionGroups: groups,
                            ShouldRemoveSession: false,
                            LobbyStateToBroadcast: null);
                    }

                    state.Players.Remove(identity.UserId);

                    if (state.Players.Count == 0)
                    {
                        return new LeaveMutationOutcome(
                            Error: null,
                            SessionGroups: groups,
                            ShouldRemoveSession: true,
                            LobbyStateToBroadcast: null);
                    }

                    ReassignHostIfNeeded(state, identity.UserId);

                    return new LeaveMutationOutcome(
                        Error: null,
                        SessionGroups: groups,
                        ShouldRemoveSession: false,
                        LobbyStateToBroadcast: state.ToLobbyStateDto());
                },
                out var outcome) || outcome is null)
        {
            throw new HubException($"Session introuvable : '{normalizedSessionId}'.");
        }

        if (outcome.Error is not null)
        {
            throw new HubException(outcome.Error);
        }

        if (outcome.ShouldRemoveSession)
        {
            _sessionStore.TryRemoveSession(normalizedSessionId);
        }
        else if (outcome.LobbyStateToBroadcast is not null)
        {
            await _clueDispatcher.BroadcastLobbyStateAsync(
                normalizedSessionId,
                outcome.LobbyStateToBroadcast,
                cancellationToken);
        }

        return outcome.SessionGroups;
    }

    public async Task<IReadOnlyList<SessionReconnectResult>> HandleReconnectAsync(
        ClaimsPrincipal caller,
        string connectionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        var callerUserId = RequireAuthenticatedUserId(caller);
        var sessionIds = _sessionStore.GetSessionIdsForUser(callerUserId);
        if (sessionIds.Count == 0)
        {
            return [];
        }

        var identity = ResolveCallerIdentity(caller);
        var results = new List<SessionReconnectResult>(sessionIds.Count);

        foreach (var sessionId in sessionIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_sessionStore.TryUpdate(
                    sessionId,
                    state =>
                    {
                        if (!state.Players.TryGetValue(identity.UserId, out var player))
                        {
                            return ReconnectMutationOutcome.NotFound;
                        }

                        player.ConnectionIds.Add(connectionId);
                        player.IsConnected = true;
                        player.DisplayName = identity.DisplayName;

                        var groups = HubGroupResolver.ResolveSessionGroups(
                            sessionId,
                            player.Role,
                            player.Habilitation);

                        if (state.Phase == GamePhase.Lobby)
                        {
                            return new ReconnectMutationOutcome(
                                Found: true,
                                SessionGroups: groups,
                                Snapshot: null,
                                LobbyStateToBroadcast: state.ToLobbyStateDto());
                        }

                        if (!_scenarioProvider.TryGetScenario(state.ScenarioId, out var scenario))
                        {
                            return new ReconnectMutationOutcome(
                                Found: true,
                                SessionGroups: groups,
                                Snapshot: null,
                                LobbyStateToBroadcast: null);
                        }

                        var snapshot = BuildSnapshotInternal(
                            state,
                            scenario,
                            player,
                            _timeProvider.GetUtcNow());

                        return new ReconnectMutationOutcome(
                            Found: true,
                            SessionGroups: groups,
                            Snapshot: snapshot,
                            LobbyStateToBroadcast: null);
                    },
                    out var outcome) || outcome is null || !outcome.Found)
            {
                continue;
            }

            if (outcome.LobbyStateToBroadcast is not null)
            {
                await _clueDispatcher.BroadcastLobbyStateAsync(
                    sessionId,
                    outcome.LobbyStateToBroadcast,
                    cancellationToken);
            }

            results.Add(new SessionReconnectResult(sessionId, outcome.SessionGroups, outcome.Snapshot));
        }

        return results.AsReadOnly();
    }

    public async Task HandleDisconnectAsync(
        string connectionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        var sessionIds = _sessionStore.GetSessionIdsForConnection(connectionId);
        foreach (var sessionId in sessionIds)
        {
            if (!_sessionStore.TryUpdate(
                    sessionId,
                    state =>
                    {
                        var removedUserIds = new List<string>();
                        var touched = false;

                        foreach (var player in state.Players.Values)
                        {
                            if (!player.ConnectionIds.Remove(connectionId))
                            {
                                continue;
                            }

                            touched = true;
                            player.IsConnected = player.ConnectionIds.Count > 0;

                            if (state.Phase == GamePhase.Lobby && !player.IsConnected)
                            {
                                removedUserIds.Add(player.UserId);
                            }
                        }

                        if (!touched || state.Phase != GamePhase.Lobby)
                        {
                            return new DisconnectMutationOutcome(
                                ShouldRemoveSession: false,
                                LobbyStateToBroadcast: null);
                        }

                        foreach (var removedUserId in removedUserIds)
                        {
                            state.Players.Remove(removedUserId);
                            ReassignHostIfNeeded(state, removedUserId);
                        }

                        if (state.Players.Count == 0)
                        {
                            return new DisconnectMutationOutcome(
                                ShouldRemoveSession: true,
                                LobbyStateToBroadcast: null);
                        }

                        return new DisconnectMutationOutcome(
                            ShouldRemoveSession: false,
                            LobbyStateToBroadcast: state.ToLobbyStateDto());
                    },
                    out var outcome) || outcome is null)
            {
                continue;
            }

            if (outcome.ShouldRemoveSession)
            {
                _sessionStore.TryRemoveSession(sessionId);
            }
            else if (outcome.LobbyStateToBroadcast is not null)
            {
                await _clueDispatcher.BroadcastLobbyStateAsync(
                    sessionId,
                    outcome.LobbyStateToBroadcast,
                    cancellationToken);
            }
        }
    }

    public async Task StartSessionAsync(
        ClaimsPrincipal caller,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new HubException("Identifiant de session invalide.");
        }

        var identity = ResolveCallerIdentity(caller);
        var normalizedSessionId = sessionId.Trim();

        if (!_sessionStore.TryUpdate(
                normalizedSessionId,
                state =>
                {
                    if (!state.Players.TryGetValue(identity.UserId, out var callerPlayer))
                    {
                        return StartMutationOutcome.Fail("Vous devez être membre de cette session pour la démarrer.");
                    }

                    if (callerPlayer.Role != GameRole.MaitreDuJeu)
                    {
                        return StartMutationOutcome.Fail("Seul un Maître du Jeu peut démarrer la partie.");
                    }

                    if (state.Phase != GamePhase.Lobby)
                    {
                        return StartMutationOutcome.Fail("La session a déjà démarré ou est terminée.");
                    }

                    if (state.Players.Count < state.MinPlayers)
                    {
                        return StartMutationOutcome.Fail(
                            $"Nombre de joueurs insuffisant ({state.Players.Count}/{state.MinPlayers} minimum).");
                    }

                    if (!_scenarioProvider.TryGetScenario(state.ScenarioId, out var scenario))
                    {
                        return StartMutationOutcome.Fail($"Scénario introuvable : '{state.ScenarioId}'.");
                    }

                    var firstPhase = scenario.Phases.FirstOrDefault(static phase =>
                        phase.Phase is GamePhase.Briefing or GamePhase.Enquete or GamePhase.Deliberation
                        && phase.DurationSeconds > 0);

                    if (firstPhase is null)
                    {
                        return StartMutationOutcome.Fail("Aucune phase active n'est définie dans le scénario.");
                    }

                    var now = _timeProvider.GetUtcNow();
                    state.Phase = firstPhase.Phase;
                    state.RemainingSeconds = firstPhase.DurationSeconds;
                    state.StartedAtUtc = now;
                    state.Outcome = GameOutcome.EnCours;

                    foreach (var clueDef in scenario.Clues.Where(static c => c.IsInitialBriefingClue))
                    {
                        var storedClue = CreateStoredClue(state.SessionId, clueDef, now);
                        state.Clues[clueDef.ClueId] = storedClue;
                    }

                    var cluesToDispatch = new List<StoredClue>();
                    var eventsToDispatch = new List<StoredEvent>();
                    TriggerScriptedEventsForPhase(
                        state,
                        scenario,
                        firstPhase.Phase,
                        elapsedSeconds: 0,
                        now,
                        cluesToDispatch,
                        eventsToDispatch);

                    var snapshots = state.Players.Values
                        .Select(player => (player.UserId, BuildSnapshotInternal(state, scenario, player, now)))
                        .ToArray();

                    return new StartMutationOutcome(
                        null,
                        firstPhase.Phase,
                        snapshots,
                        cluesToDispatch,
                        eventsToDispatch,
                        ClonePlayersForDispatch(state));
                },
                out var outcome) || outcome is null)
        {
            throw new HubException($"Session introuvable : '{normalizedSessionId}'.");
        }

        if (outcome.Error is not null)
        {
            throw new HubException(outcome.Error);
        }

        foreach (var clue in outcome.CluesToDispatch)
        {
            await _clueDispatcher.DispatchClueAsync(
                normalizedSessionId,
                clue,
                outcome.PlayersSnapshot,
                cancellationToken);
        }

        foreach (var ev in outcome.EventsToDispatch)
        {
            await _clueDispatcher.DispatchEventAsync(
                normalizedSessionId,
                ev,
                outcome.PlayersSnapshot,
                cancellationToken);
        }

        await _clueDispatcher.BroadcastPhaseChangedAsync(
            normalizedSessionId,
            outcome.NewPhase,
            cancellationToken);

        foreach (var (userId, snapshot) in outcome.Snapshots)
        {
            await _clueDispatcher.SendSnapshotToUserAsync(userId, snapshot, cancellationToken);
        }
    }

    public async Task TickActiveSessionsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var activeSessionIds = _sessionStore.GetActiveSessionIds();
        foreach (var sessionId in activeSessionIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await TickSessionAsync(sessionId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Erreur lors du tick de la session '{SessionId}'.", sessionId);
            }
        }
    }

    public GameSnapshotDto BuildSnapshot(ClaimsPrincipal caller, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new HubException("Identifiant de session invalide.");
        }

        var identity = ResolveCallerIdentity(caller);
        var normalizedSessionId = sessionId.Trim();

        if (!_sessionStore.TryRead(
                normalizedSessionId,
                state =>
                {
                    if (!state.Players.TryGetValue(identity.UserId, out var player))
                    {
                        return (Error: "Vous n'êtes pas membre de cette session.", Snapshot: (GameSnapshotDto?)null);
                    }

                    if (!_scenarioProvider.TryGetScenario(state.ScenarioId, out var scenario))
                    {
                        return (Error: $"Scénario introuvable : '{state.ScenarioId}'.", Snapshot: null);
                    }

                    var snapshot = BuildSnapshotInternal(state, scenario, player, _timeProvider.GetUtcNow());
                    return (Error: (string?)null, Snapshot: snapshot);
                },
                out var outcome))
        {
            throw new HubException($"Session introuvable : '{normalizedSessionId}'.");
        }

        if (outcome.Error is not null)
        {
            throw new HubException(outcome.Error);
        }

        return outcome.Snapshot!;
    }

    public DebriefingDto BuildDebriefing(ClaimsPrincipal caller, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new HubException("Identifiant de session invalide.");
        }

        var identity = ResolveCallerIdentity(caller);
        var normalizedSessionId = sessionId.Trim();

        if (!_sessionStore.TryRead(
                normalizedSessionId,
                state =>
                {
                    if (!state.Players.TryGetValue(identity.UserId, out var player))
                    {
                        return (Error: "Vous n'êtes pas membre de cette session.", Debriefing: (DebriefingDto?)null);
                    }

                    if (state.Phase != GamePhase.Terminee && player.Role != GameRole.MaitreDuJeu)
                    {
                        return (Error: "Le débriefing n'est disponible qu'en fin de partie.", Debriefing: null);
                    }

                    if (!_scenarioProvider.TryGetScenario(state.ScenarioId, out var scenario))
                    {
                        return (Error: $"Scénario introuvable : '{state.ScenarioId}'.", Debriefing: null);
                    }

                    var debriefing = BuildDebriefingInternal(state, scenario, _timeProvider.GetUtcNow());
                    return (Error: (string?)null, Debriefing: debriefing);
                },
                out var outcome))
        {
            throw new HubException($"Session introuvable : '{normalizedSessionId}'.");
        }

        if (outcome.Error is not null)
        {
            throw new HubException(outcome.Error);
        }

        return outcome.Debriefing!;
    }

    public async Task<ActionResultDto> InspecterAsync(
        ClaimsPrincipal caller,
        InspectRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request is null
            || string.IsNullOrWhiteSpace(request.SessionId)
            || string.IsNullOrWhiteSpace(request.TargetId))
        {
            throw new HubException("Requête d'inspection invalide.");
        }

        var identity = ResolveCallerIdentity(caller);
        var sessionId = request.SessionId.Trim();
        var targetId = request.TargetId.Trim();

        if (!_sessionStore.TryUpdate(
                sessionId,
                state =>
                {
                    if (!state.Players.TryGetValue(identity.UserId, out var player))
                    {
                        return InspectMutationOutcome.Fail("Vous n'êtes pas membre de cette session.");
                    }

                    if (state.Phase != GamePhase.Enquete)
                    {
                        return InspectMutationOutcome.Fail("L'inspection n'est autorisée qu'en phase d'enquête.");
                    }

                    if (!GameActionPolicy.IsActionAllowed(player.Role, state.Phase, ActionType.Inspecter))
                    {
                        return InspectMutationOutcome.Fail("Votre rôle ne permet pas d'inspecter des cibles.");
                    }

                    if (!_scenarioProvider.TryGetScenario(state.ScenarioId, out var scenario))
                    {
                        return InspectMutationOutcome.Fail($"Scénario introuvable : '{state.ScenarioId}'.");
                    }

                    var target = scenario.Targets.FirstOrDefault(t =>
                        string.Equals(t.TargetId, targetId, StringComparison.Ordinal));

                    if (target is null)
                    {
                        return InspectMutationOutcome.Fail($"Cible introuvable : '{targetId}'.");
                    }

                    if (!target.IsInspectable)
                    {
                        return InspectMutationOutcome.Fail($"La cible '{target.Label}' n'est pas inspectable.");
                    }

                    if (target.AllowedRoles.Count > 0 && !target.AllowedRoles.Contains(player.Role))
                    {
                        return InspectMutationOutcome.Fail("Votre rôle n'est pas autorisé à inspecter cette cible.");
                    }

                    player.InspectedTargetIds.Add(target.TargetId);

                    if (state.SabotagedTargetIds.Contains(target.TargetId))
                    {
                        return new InspectMutationOutcome(
                            Error: null,
                            Result: new ActionResultDto(true, SabotagedInspectionMessage, null),
                            CluesToDispatch: [],
                            EventToDispatch: null,
                            PlayersSnapshot: []);
                    }

                    var now = _timeProvider.GetUtcNow();
                    var cluesToDispatch = new List<StoredClue>();
                    ClueDto? firstDiscoveredClue = null;
                    ClueDto? firstVisibleClue = null;

                    foreach (var clueDef in scenario.Clues.Where(c =>
                                 string.Equals(c.SourceTargetId, target.TargetId, StringComparison.Ordinal)))
                    {
                        var candidate = state.Clues.TryGetValue(clueDef.ClueId, out var existing)
                            ? existing
                            : CreateStoredClue(state.SessionId, clueDef, now);

                        if (!candidate.IsClueVisibleTo(player))
                        {
                            continue;
                        }

                        if (!state.Clues.ContainsKey(clueDef.ClueId))
                        {
                            state.Clues[clueDef.ClueId] = candidate;
                        }

                        var newlyAddedToPlayer = player.DiscoveredClueIds.Add(clueDef.ClueId);
                        cluesToDispatch.Add(candidate);

                        firstVisibleClue ??= candidate.Clue;
                        if (newlyAddedToPlayer)
                        {
                            firstDiscoveredClue ??= candidate.Clue;
                        }
                    }

                    var selectedClue = firstDiscoveredClue ?? firstVisibleClue;
                    var message = cluesToDispatch.Count > 0
                        ? $"Inspection de '{target.Label}' terminée : {cluesToDispatch.Count} indice(s) découvert(s)."
                        : $"Inspection de '{target.Label}' effectuée : aucun indice exploitable trouvé pour votre profil.";

                    var inspectionEvent = CreateStoredEvent(
                        state.SessionId,
                        $"{player.DisplayName} a inspecté '{target.Label}'.",
                        state.Phase,
                        now,
                        ConfidentialityLevel.Public,
                        HabilitationLevel.Public,
                        category: "Inspection");

                    state.Events.Add(inspectionEvent);

                    return new InspectMutationOutcome(
                        Error: null,
                        Result: new ActionResultDto(true, message, selectedClue),
                        CluesToDispatch: cluesToDispatch,
                        EventToDispatch: inspectionEvent,
                        PlayersSnapshot: ClonePlayersForDispatch(state));
                },
                out var outcome) || outcome is null)
        {
            throw new HubException($"Session introuvable : '{sessionId}'.");
        }

        if (outcome.Error is not null)
        {
            throw new HubException(outcome.Error);
        }

        foreach (var clue in outcome.CluesToDispatch)
        {
            await _clueDispatcher.DispatchClueAsync(
                sessionId,
                clue,
                outcome.PlayersSnapshot,
                cancellationToken);
        }

        if (outcome.EventToDispatch is not null)
        {
            await _clueDispatcher.DispatchEventAsync(
                sessionId,
                outcome.EventToDispatch,
                outcome.PlayersSnapshot,
                cancellationToken);
        }

        return outcome.Result!;
    }

    public async Task<ActionResultDto> TransmettreIndiceAsync(
        ClaimsPrincipal caller,
        TransmitClueRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request is null
            || string.IsNullOrWhiteSpace(request.SessionId)
            || string.IsNullOrWhiteSpace(request.ClueId)
            || string.IsNullOrWhiteSpace(request.TargetUserId))
        {
            throw new HubException("Requête de transmission d'indice invalide.");
        }

        var identity = ResolveCallerIdentity(caller);
        var sessionId = request.SessionId.Trim();
        var clueId = request.ClueId.Trim();
        var targetUserId = request.TargetUserId.Trim();

        if (!_sessionStore.TryUpdate(
                sessionId,
                state =>
                {
                    if (!state.Players.TryGetValue(identity.UserId, out var sender))
                    {
                        return TransmitMutationOutcome.Fail("Vous n'êtes pas membre de cette session.");
                    }

                    if (state.Phase is not (GamePhase.Briefing or GamePhase.Enquete or GamePhase.Deliberation))
                    {
                        return TransmitMutationOutcome.Fail("La transmission d'indice n'est autorisée qu'en partie active.");
                    }

                    if (!GameActionPolicy.IsActionAllowed(sender.Role, state.Phase, ActionType.TransmettreIndice))
                    {
                        return TransmitMutationOutcome.Fail("Votre rôle ne permet pas de transmettre un indice.");
                    }

                    if (string.Equals(targetUserId, identity.UserId, StringComparison.Ordinal))
                    {
                        return TransmitMutationOutcome.Fail("Vous ne pouvez pas vous transmettre un indice à vous-même.");
                    }

                    if (!state.Players.TryGetValue(targetUserId, out var recipient))
                    {
                        return TransmitMutationOutcome.Fail($"Destinataire introuvable dans cette session : '{targetUserId}'.");
                    }

                    if (!state.Clues.TryGetValue(clueId, out var storedClue) || !storedClue.IsClueVisibleTo(sender))
                    {
                        return TransmitMutationOutcome.Fail("Indice introuvable ou non accessible pour votre profil.");
                    }

                    var now = _timeProvider.GetUtcNow();
                    var updatedAllowedUserIds = new HashSet<string>(storedClue.AllowedUserIds, StringComparer.Ordinal)
                    {
                        recipient.UserId
                    };

                    var updatedClueDto = storedClue.Clue with { SharedByUserId = sender.UserId };
                    var updatedStoredClue = new StoredClue(
                        updatedClueDto,
                        storedClue.AllowedRoles,
                        updatedAllowedUserIds);

                    state.Clues[clueId] = updatedStoredClue;

                    var targetedEvent = CreateStoredEvent(
                        state.SessionId,
                        $"{sender.DisplayName} a transmis l'indice '{updatedClueDto.Title}' à {recipient.DisplayName}.",
                        state.Phase,
                        now,
                        ConfidentialityLevel.MaitreDuJeu,
                        HabilitationLevel.TopSecret,
                        allowedUserIds: [sender.UserId, recipient.UserId],
                        category: "Transmission");

                    state.Events.Add(targetedEvent);

                    return new TransmitMutationOutcome(
                        Error: null,
                        RecipientUserId: recipient.UserId,
                        SharedClue: updatedClueDto,
                        TargetedEvent: targetedEvent,
                        PlayersSnapshot: ClonePlayersForDispatch(state),
                        Result: new ActionResultDto(true, $"Indice transmis à {recipient.DisplayName}.", null));
                },
                out var outcome) || outcome is null)
        {
            throw new HubException($"Session introuvable : '{sessionId}'.");
        }

        if (outcome.Error is not null)
        {
            throw new HubException(outcome.Error);
        }

        await _clueDispatcher.SendClueToUserAsync(
            outcome.RecipientUserId!,
            outcome.SharedClue!,
            cancellationToken);

        await _clueDispatcher.DispatchEventAsync(
            sessionId,
            outcome.TargetedEvent!,
            outcome.PlayersSnapshot,
            cancellationToken);

        return outcome.Result!;
    }

    public async Task<ActionResultDto> AccuserAsync(
        ClaimsPrincipal caller,
        AccuseRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request is null
            || string.IsNullOrWhiteSpace(request.SessionId)
            || string.IsNullOrWhiteSpace(request.SuspectId))
        {
            throw new HubException("Requête d'accusation invalide.");
        }

        var identity = ResolveCallerIdentity(caller);
        var sessionId = request.SessionId.Trim();
        var suspectId = request.SuspectId.Trim();

        if (!_sessionStore.TryUpdate(
                sessionId,
                state =>
                {
                    if (!state.Players.TryGetValue(identity.UserId, out var player))
                    {
                        return AccuseMutationOutcome.Fail("Vous n'êtes pas membre de cette session.");
                    }

                    if (state.Phase is not (GamePhase.Enquete or GamePhase.Deliberation))
                    {
                        return AccuseMutationOutcome.Fail("L'accusation n'est autorisée qu'en phase d'enquête ou de délibération.");
                    }

                    if (!GameActionPolicy.IsActionAllowed(player.Role, state.Phase, ActionType.Accuser))
                    {
                        return AccuseMutationOutcome.Fail("Votre rôle ne permet pas de formuler une accusation.");
                    }

                    if (!_scenarioProvider.TryGetScenario(state.ScenarioId, out var scenario))
                    {
                        return AccuseMutationOutcome.Fail($"Scénario introuvable : '{state.ScenarioId}'.");
                    }

                    var suspect = scenario.Suspects.FirstOrDefault(s =>
                        string.Equals(s.SuspectId, suspectId, StringComparison.Ordinal));

                    if (suspect is null)
                    {
                        return AccuseMutationOutcome.Fail($"Suspect introuvable : '{suspectId}'.");
                    }

                    var now = _timeProvider.GetUtcNow();

                    if (suspect.IsCulprit)
                    {
                        var victoryEvent = CreateStoredEvent(
                            state.SessionId,
                            $"{player.DisplayName} a accusé {suspect.DisplayName} — accusation fondée !",
                            state.Phase,
                            now,
                            ConfidentialityLevel.Public,
                            HabilitationLevel.Public,
                            category: "Accusation");

                        state.Events.Add(victoryEvent);
                        state.Phase = GamePhase.Terminee;
                        state.Outcome = GameOutcome.VictoireEnqueteurs;
                        state.EndedAtUtc = now;
                        state.RemainingSeconds = 0;
                        state.OutcomeSummary = !string.IsNullOrWhiteSpace(scenario.VictoryConditions.InvestigatorsVictorySummary)
                            ? scenario.VictoryConditions.InvestigatorsVictorySummary
                            : $"{suspect.DisplayName} a été démasqué comme le coupable.";

                        var debriefing = BuildDebriefingInternal(state, scenario, now);

                        return new AccuseMutationOutcome(
                            Error: null,
                            Result: new ActionResultDto(true, $"Accusation fondée : {suspect.DisplayName} est bien le coupable.", null),
                            PublicEvent: victoryEvent,
                            PlayersSnapshot: ClonePlayersForDispatch(state),
                            Debriefing: debriefing);
                    }

                    state.FalseAccusationsCount++;

                    var falseAccusationEvent = CreateStoredEvent(
                        state.SessionId,
                        $"{player.DisplayName} a accusé {suspect.DisplayName} à tort ({state.FalseAccusationsCount}/{scenario.VictoryConditions.MaxFalseAccusations}).",
                        state.Phase,
                        now,
                        ConfidentialityLevel.Public,
                        HabilitationLevel.Public,
                        category: "Accusation");

                    state.Events.Add(falseAccusationEvent);

                    DebriefingDto? endDebriefing = null;
                    string resultMessage;

                    if (state.FalseAccusationsCount >= scenario.VictoryConditions.MaxFalseAccusations)
                    {
                        state.Phase = GamePhase.Terminee;
                        state.Outcome = GameOutcome.VictoireAgentDouble;
                        state.EndedAtUtc = now;
                        state.RemainingSeconds = 0;
                        state.OutcomeSummary = !string.IsNullOrWhiteSpace(scenario.VictoryConditions.AgentDoubleVictorySummary)
                            ? scenario.VictoryConditions.AgentDoubleVictorySummary
                            : "Le nombre maximal de fausses accusations a été atteint.";

                        endDebriefing = BuildDebriefingInternal(state, scenario, now);
                        resultMessage = $"Accusation erronée : {suspect.DisplayName} est innocent. Limite de fausses accusations atteinte.";
                    }
                    else
                    {
                        resultMessage = $"Accusation erronée : {suspect.DisplayName} n'est pas le coupable ({state.FalseAccusationsCount}/{scenario.VictoryConditions.MaxFalseAccusations}).";
                    }

                    return new AccuseMutationOutcome(
                        Error: null,
                        Result: new ActionResultDto(false, resultMessage, null),
                        PublicEvent: falseAccusationEvent,
                        PlayersSnapshot: ClonePlayersForDispatch(state),
                        Debriefing: endDebriefing);
                },
                out var outcome) || outcome is null)
        {
            throw new HubException($"Session introuvable : '{sessionId}'.");
        }

        if (outcome.Error is not null)
        {
            throw new HubException(outcome.Error);
        }

        await _clueDispatcher.DispatchEventAsync(
            sessionId,
            outcome.PublicEvent!,
            outcome.PlayersSnapshot,
            cancellationToken);

        if (outcome.Debriefing is not null)
        {
            await _clueDispatcher.BroadcastPhaseChangedAsync(
                sessionId,
                GamePhase.Terminee,
                cancellationToken);

            await _clueDispatcher.BroadcastDebriefingAsync(
                outcome.Debriefing,
                cancellationToken);
        }

        return outcome.Result!;
    }

    public async Task<ActionResultDto> SaboterAsync(
        ClaimsPrincipal caller,
        SabotageRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request is null
            || string.IsNullOrWhiteSpace(request.SessionId)
            || string.IsNullOrWhiteSpace(request.TargetId))
        {
            throw new HubException("Requête de sabotage invalide.");
        }

        var identity = ResolveCallerIdentity(caller);
        var sessionId = request.SessionId.Trim();
        var targetId = request.TargetId.Trim();

        if (!_sessionStore.TryUpdate(
                sessionId,
                state =>
                {
                    if (!state.Players.TryGetValue(identity.UserId, out var player))
                    {
                        return SabotageMutationOutcome.Fail("Vous n'êtes pas membre de cette session.");
                    }

                    if (player.Role != GameRole.AgentDouble)
                    {
                        return SabotageMutationOutcome.Fail("Le sabotage est strictement réservé à l'Agent Double.");
                    }

                    if (state.Phase != GamePhase.Enquete)
                    {
                        return SabotageMutationOutcome.Fail("Le sabotage n'est autorisé qu'en phase d'enquête.");
                    }

                    if (!GameActionPolicy.IsActionAllowed(player.Role, state.Phase, ActionType.Saboter))
                    {
                        return SabotageMutationOutcome.Fail("Action de sabotage non autorisée.");
                    }

                    if (!_scenarioProvider.TryGetScenario(state.ScenarioId, out var scenario))
                    {
                        return SabotageMutationOutcome.Fail($"Scénario introuvable : '{state.ScenarioId}'.");
                    }

                    var target = scenario.Targets.FirstOrDefault(t =>
                        string.Equals(t.TargetId, targetId, StringComparison.Ordinal));

                    if (target is null)
                    {
                        return SabotageMutationOutcome.Fail($"Cible introuvable : '{targetId}'.");
                    }

                    if (!target.IsSabotable)
                    {
                        return SabotageMutationOutcome.Fail($"La cible '{target.Label}' ne peut pas être sabotée.");
                    }

                    if (target.AllowedRoles.Count > 0 && !target.AllowedRoles.Contains(GameRole.AgentDouble))
                    {
                        return SabotageMutationOutcome.Fail("Votre rôle n'est pas autorisé à saboter cette cible.");
                    }

                    if (!state.SabotagedTargetIds.Add(target.TargetId))
                    {
                        return SabotageMutationOutcome.Fail($"La cible '{target.Label}' a déjà été sabotée.");
                    }

                    var now = _timeProvider.GetUtcNow();
                    var secretEvent = CreateStoredEvent(
                        state.SessionId,
                        $"{player.DisplayName} a saboté la cible '{target.Label}' ({state.SabotagedTargetIds.Count}/{scenario.VictoryConditions.SabotagesRequiredForAgentDouble}).",
                        state.Phase,
                        now,
                        ConfidentialityLevel.SecretCamp,
                        HabilitationLevel.Public,
                        allowedRoles: [GameRole.AgentDouble],
                        category: "Sabotage");

                    state.Events.Add(secretEvent);

                    DebriefingDto? endDebriefing = null;
                    if (state.SabotagedTargetIds.Count >= scenario.VictoryConditions.SabotagesRequiredForAgentDouble)
                    {
                        state.Phase = GamePhase.Terminee;
                        state.Outcome = GameOutcome.VictoireAgentDouble;
                        state.EndedAtUtc = now;
                        state.RemainingSeconds = 0;
                        state.OutcomeSummary = !string.IsNullOrWhiteSpace(scenario.VictoryConditions.AgentDoubleVictorySummary)
                            ? scenario.VictoryConditions.AgentDoubleVictorySummary
                            : "L'agent double a accompli le nombre requis de sabotages.";

                        endDebriefing = BuildDebriefingInternal(state, scenario, now);
                    }

                    return new SabotageMutationOutcome(
                        Error: null,
                        Result: new ActionResultDto(true, $"Sabotage de '{target.Label}' effectué.", null),
                        SecretEvent: secretEvent,
                        PlayersSnapshot: ClonePlayersForDispatch(state),
                        Debriefing: endDebriefing);
                },
                out var outcome) || outcome is null)
        {
            throw new HubException($"Session introuvable : '{sessionId}'.");
        }

        if (outcome.Error is not null)
        {
            throw new HubException(outcome.Error);
        }

        await _clueDispatcher.DispatchEventAsync(
            sessionId,
            outcome.SecretEvent!,
            outcome.PlayersSnapshot,
            cancellationToken);

        if (outcome.Debriefing is not null)
        {
            await _clueDispatcher.BroadcastPhaseChangedAsync(
                sessionId,
                GamePhase.Terminee,
                cancellationToken);

            await _clueDispatcher.BroadcastDebriefingAsync(
                outcome.Debriefing,
                cancellationToken);
        }

        return outcome.Result!;
    }

    private async Task TickSessionAsync(string sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_sessionStore.TryUpdate(
                sessionId,
                state =>
                {
                    if (state.Phase is GamePhase.Lobby or GamePhase.Terminee)
                    {
                        return TickMutationOutcome.NoOp;
                    }

                    if (!_scenarioProvider.TryGetScenario(state.ScenarioId, out var scenario))
                    {
                        return TickMutationOutcome.NoOp;
                    }

                    var activePhases = scenario.Phases
                        .Where(static p =>
                            p.Phase is GamePhase.Briefing or GamePhase.Enquete or GamePhase.Deliberation
                            && p.DurationSeconds > 0)
                        .ToList();

                    var currentPhaseIndex = activePhases.FindIndex(p => p.Phase == state.Phase);
                    if (currentPhaseIndex < 0)
                    {
                        return TickMutationOutcome.NoOp;
                    }

                    var currentPhaseDef = activePhases[currentPhaseIndex];
                    var now = _timeProvider.GetUtcNow();

                    state.RemainingSeconds = Math.Max(0, state.RemainingSeconds - 1);
                    var elapsedSeconds = currentPhaseDef.DurationSeconds - state.RemainingSeconds;

                    var cluesToDispatch = new List<StoredClue>();
                    var eventsToDispatch = new List<StoredEvent>();

                    TriggerScriptedEventsForPhase(
                        state,
                        scenario,
                        state.Phase,
                        elapsedSeconds,
                        now,
                        cluesToDispatch,
                        eventsToDispatch);

                    GamePhase? newPhase = null;
                    IReadOnlyList<(string UserId, GameSnapshotDto Snapshot)> snapshotsToSend = [];
                    DebriefingDto? debriefing = null;

                    if (state.RemainingSeconds == 0)
                    {
                        if (currentPhaseIndex + 1 < activePhases.Count)
                        {
                            var nextPhase = activePhases[currentPhaseIndex + 1];
                            state.Phase = nextPhase.Phase;
                            state.RemainingSeconds = nextPhase.DurationSeconds;

                            TriggerScriptedEventsForPhase(
                                state,
                                scenario,
                                nextPhase.Phase,
                                elapsedSeconds: 0,
                                now,
                                cluesToDispatch,
                                eventsToDispatch);

                            snapshotsToSend = state.Players.Values
                                .Select(player => (player.UserId, BuildSnapshotInternal(state, scenario, player, now)))
                                .ToArray();
                            newPhase = nextPhase.Phase;
                        }
                        else
                        {
                            state.Phase = GamePhase.Terminee;
                            state.Outcome = GameOutcome.TempsEcoule;
                            state.EndedAtUtc = now;
                            state.RemainingSeconds = 0;
                            state.OutcomeSummary = !string.IsNullOrWhiteSpace(scenario.VictoryConditions.TimeExpiredSummary)
                                ? scenario.VictoryConditions.TimeExpiredSummary
                                : "Le temps imparti est écoulé.";

                            var timeExpiredEvent = CreateStoredEvent(
                                state.SessionId,
                                "Le temps imparti est écoulé — la partie est terminée.",
                                state.Phase,
                                now,
                                ConfidentialityLevel.Public,
                                HabilitationLevel.Public,
                                category: "FinDePartie");

                            state.Events.Add(timeExpiredEvent);
                            eventsToDispatch.Add(timeExpiredEvent);

                            newPhase = GamePhase.Terminee;
                            debriefing = BuildDebriefingInternal(state, scenario, now);
                        }
                    }

                    var timerTick = new TimerTickDto(state.SessionId, state.Phase, state.RemainingSeconds, now);

                    return new TickMutationOutcome(
                        ShouldBroadcast: true,
                        TimerTick: timerTick,
                        CluesToDispatch: cluesToDispatch,
                        EventsToDispatch: eventsToDispatch,
                        NewPhase: newPhase,
                        SnapshotsToSend: snapshotsToSend,
                        Debriefing: debriefing,
                        PlayersSnapshot: ClonePlayersForDispatch(state));
                },
                out var outcome) || outcome is null || !outcome.ShouldBroadcast)
        {
            return;
        }

        foreach (var clue in outcome.CluesToDispatch)
        {
            await _clueDispatcher.DispatchClueAsync(
                sessionId,
                clue,
                outcome.PlayersSnapshot,
                cancellationToken);
        }

        foreach (var ev in outcome.EventsToDispatch)
        {
            await _clueDispatcher.DispatchEventAsync(
                sessionId,
                ev,
                outcome.PlayersSnapshot,
                cancellationToken);
        }

        if (outcome.NewPhase.HasValue)
        {
            await _clueDispatcher.BroadcastPhaseChangedAsync(
                sessionId,
                outcome.NewPhase.Value,
                cancellationToken);
        }

        await _clueDispatcher.BroadcastTimerTickAsync(outcome.TimerTick!, cancellationToken);

        foreach (var (userId, snapshot) in outcome.SnapshotsToSend)
        {
            await _clueDispatcher.SendSnapshotToUserAsync(userId, snapshot, cancellationToken);
        }

        if (outcome.Debriefing is not null)
        {
            await _clueDispatcher.BroadcastDebriefingAsync(outcome.Debriefing, cancellationToken);
        }
    }

    private static void TriggerScriptedEventsForPhase(
        GameSessionState state,
        ScenarioDefinition scenario,
        GamePhase phase,
        int elapsedSeconds,
        DateTimeOffset now,
        List<StoredClue> cluesToDispatch,
        List<StoredEvent> eventsToDispatch)
    {
        foreach (var evt in scenario.ScriptedEvents)
        {
            if (evt.TriggerPhase != phase || evt.TriggerAfterSeconds > elapsedSeconds)
            {
                continue;
            }

            if (!state.TriggeredScriptedEventIds.Add(evt.EventId))
            {
                continue;
            }

            var storedEvent = CreateStoredEventForScriptedEvent(state.SessionId, evt, now);
            state.Events.Add(storedEvent);
            eventsToDispatch.Add(storedEvent);

            if (!string.IsNullOrWhiteSpace(evt.UnlockClueId))
            {
                var clueDef = scenario.Clues.FirstOrDefault(c =>
                    string.Equals(c.ClueId, evt.UnlockClueId, StringComparison.Ordinal));

                if (clueDef is not null && !state.Clues.ContainsKey(clueDef.ClueId))
                {
                    var storedClue = CreateStoredClue(state.SessionId, clueDef, now);
                    state.Clues[clueDef.ClueId] = storedClue;
                    cluesToDispatch.Add(storedClue);
                }
            }
        }
    }

    private static StoredEvent CreateStoredEventForScriptedEvent(
        string sessionId,
        ScenarioScriptedEventDefinition evt,
        DateTimeOffset occurredAtUtc)
    {
        ConfidentialityLevel confidentiality;
        IEnumerable<GameRole>? allowedRoles;

        if (evt.TargetRoles.Count == 0)
        {
            confidentiality = ConfidentialityLevel.Public;
            allowedRoles = null;
        }
        else if (evt.TargetRoles.All(static r => r == GameRole.MaitreDuJeu))
        {
            confidentiality = ConfidentialityLevel.MaitreDuJeu;
            allowedRoles = evt.TargetRoles;
        }
        else if (evt.TargetRoles.All(static r => r == GameRole.AgentDouble))
        {
            confidentiality = ConfidentialityLevel.SecretCamp;
            allowedRoles = evt.TargetRoles;
        }
        else
        {
            confidentiality = ConfidentialityLevel.Restreint;
            allowedRoles = evt.TargetRoles;
        }

        return CreateStoredEvent(
            sessionId,
            evt.Message,
            evt.TriggerPhase,
            occurredAtUtc,
            confidentiality,
            HabilitationLevel.Public,
            allowedRoles: allowedRoles,
            category: evt.Category);
    }

    private static string RequireAuthenticatedUserId(ClaimsPrincipal caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        if (caller.Identity?.IsAuthenticated != true)
        {
            throw new HubException("Identité utilisateur invalide.");
        }

        var userId = caller.GetUserId();
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new HubException("Identité utilisateur invalide.");
        }

        return userId;
    }

    private static CallerIdentity ResolveCallerIdentity(ClaimsPrincipal caller)
    {
        var userId = RequireAuthenticatedUserId(caller);

        var displayName = caller.GetUserName();
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = userId;
        }

        var role = GameActionPolicy.ResolvePrimaryRole(caller);
        var habilitation = caller.GetHabilitationLevel();

        return new CallerIdentity(userId, displayName, role, habilitation);
    }

    private static void ReassignHostIfNeeded(GameSessionState state, string removedUserId)
    {
        if (!string.Equals(state.HostUserId, removedUserId, StringComparison.Ordinal) || state.Players.Count == 0)
        {
            return;
        }

        var nextHost = state.Players.Values
            .OrderByDescending(static p => p.Role == GameRole.MaitreDuJeu)
            .ThenBy(static p => p.UserId, StringComparer.Ordinal)
            .First();

        state.HostUserId = nextHost.UserId;
    }

    private static GameSnapshotDto BuildSnapshotInternal(
        GameSessionState state,
        ScenarioDefinition scenario,
        SessionPlayerState player,
        DateTimeOffset now)
    {
        var self = new PlayerProfileDto(
            player.UserId,
            player.DisplayName,
            player.Role,
            player.Habilitation,
            GameActionPolicy.GetAllowedActions(player.Role, state.Phase));

        var players = state.Players.Values
            .OrderBy(static p => p.DisplayName, StringComparer.Ordinal)
            .ThenBy(static p => p.UserId, StringComparer.Ordinal)
            .Select(static p => new PlayerPublicDto(
                p.UserId,
                p.DisplayName,
                p.IsConnected,
                IsGameMaster: p.Role == GameRole.MaitreDuJeu))
            .ToArray();

        var visibleClues = state.Clues.Values
            .Where(c => c.IsClueVisibleTo(player))
            .OrderBy(static c => c.Clue.DiscoveredAtUtc)
            .ThenBy(static c => c.Clue.ClueId, StringComparer.Ordinal)
            .Select(static c => c.Clue)
            .ToArray();

        var recentEvents = state.Events
            .Where(e => e.IsEventVisibleTo(player))
            .Select(static e => e.Event)
            .ToArray();

        var availableTargets = scenario.Targets
            .Where(t =>
                (t.IsInspectable || (player.Role == GameRole.AgentDouble && t.IsSabotable) || player.Role == GameRole.MaitreDuJeu)
                && (player.Role == GameRole.MaitreDuJeu || t.AllowedRoles.Count == 0 || t.AllowedRoles.Contains(player.Role)))
            .Select(t => new TargetDto(
                t.TargetId,
                t.Label,
                t.Category,
                t.Description,
                IsInspected: player.InspectedTargetIds.Contains(t.TargetId)))
            .ToArray();

        var suspects = scenario.Suspects
            .Select(static s => new SuspectDto(
                s.SuspectId,
                s.DisplayName,
                s.RoleOrTitle,
                s.Summary))
            .ToArray();

        var debriefing = state.Phase == GamePhase.Terminee
            ? BuildDebriefingInternal(state, scenario, now)
            : null;

        return new GameSnapshotDto(
            state.SessionId,
            state.ScenarioId,
            state.Phase,
            state.RemainingSeconds,
            self,
            players,
            visibleClues,
            recentEvents,
            availableTargets,
            suspects,
            state.Outcome,
            state.ScenarioTitle,
            debriefing);
    }

    private static DebriefingDto BuildDebriefingInternal(
        GameSessionState state,
        ScenarioDefinition scenario,
        DateTimeOffset now)
    {
        var players = state.Players.Values
            .OrderBy(static p => p.DisplayName, StringComparer.Ordinal)
            .ThenBy(static p => p.UserId, StringComparer.Ordinal)
            .Select(static p => new PlayerRevealDto(
                p.UserId,
                p.DisplayName,
                p.Role,
                p.Habilitation))
            .ToArray();

        var allClues = state.Clues.Values
            .OrderBy(static c => c.Clue.DiscoveredAtUtc)
            .ThenBy(static c => c.Clue.ClueId, StringComparer.Ordinal)
            .Select(static c => c.Clue)
            .ToArray();

        var timeline = state.Events
            .Select(static e => e.Event)
            .ToArray();

        var summary = !string.IsNullOrWhiteSpace(state.OutcomeSummary)
            ? state.OutcomeSummary
            : ResolveOutcomeSummary(state.Outcome, scenario);

        return new DebriefingDto(
            state.SessionId,
            state.ScenarioId,
            state.Outcome,
            summary,
            players,
            allClues,
            timeline,
            state.EndedAtUtc ?? now,
            state.ScenarioTitle);
    }

    private static string ResolveOutcomeSummary(GameOutcome outcome, ScenarioDefinition scenario) =>
        outcome switch
        {
            GameOutcome.VictoireEnqueteurs when !string.IsNullOrWhiteSpace(scenario.VictoryConditions.InvestigatorsVictorySummary)
                => scenario.VictoryConditions.InvestigatorsVictorySummary,
            GameOutcome.VictoireAgentDouble when !string.IsNullOrWhiteSpace(scenario.VictoryConditions.AgentDoubleVictorySummary)
                => scenario.VictoryConditions.AgentDoubleVictorySummary,
            GameOutcome.TempsEcoule when !string.IsNullOrWhiteSpace(scenario.VictoryConditions.TimeExpiredSummary)
                => scenario.VictoryConditions.TimeExpiredSummary,
            GameOutcome.VictoireEnqueteurs => "L'équipe d'enquête a identifié le coupable.",
            GameOutcome.VictoireAgentDouble => "L'agent double a accompli sa mission.",
            GameOutcome.TempsEcoule => "Le temps imparti est écoulé.",
            _ => "Partie en cours."
        };

    private static StoredClue CreateStoredClue(
        string sessionId,
        ScenarioClueDefinition clueDef,
        DateTimeOffset discoveredAtUtc) =>
        new(
            new ClueDto(
                clueDef.ClueId,
                sessionId,
                clueDef.Title,
                clueDef.Content,
                clueDef.Confidentiality,
                clueDef.RequiredHabilitation,
                discoveredAtUtc,
                clueDef.SourceTargetId,
                SharedByUserId: null),
            new HashSet<GameRole>(clueDef.TargetRoles),
            new HashSet<string>(StringComparer.Ordinal));

    private static StoredEvent CreateStoredEvent(
        string sessionId,
        string message,
        GamePhase phase,
        DateTimeOffset occurredAtUtc,
        ConfidentialityLevel confidentiality,
        HabilitationLevel requiredHabilitation,
        IEnumerable<GameRole>? allowedRoles = null,
        IEnumerable<string>? allowedUserIds = null,
        string? category = null) =>
        new(
            new GameEventDto(
                Guid.NewGuid().ToString("N")[..12],
                sessionId,
                message,
                phase,
                occurredAtUtc,
                category),
            confidentiality,
            requiredHabilitation,
            allowedRoles is null ? new HashSet<GameRole>() : new HashSet<GameRole>(allowedRoles),
            allowedUserIds is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(allowedUserIds, StringComparer.Ordinal));

    private static IReadOnlyCollection<SessionPlayerState> ClonePlayersForDispatch(GameSessionState state)
    {
        var snapshots = new List<SessionPlayerState>(state.Players.Count);

        foreach (var player in state.Players.Values)
        {
            var clone = new SessionPlayerState
            {
                UserId = player.UserId,
                DisplayName = player.DisplayName,
                Role = player.Role,
                Habilitation = player.Habilitation,
                IsConnected = player.IsConnected
            };

            foreach (var clueId in player.DiscoveredClueIds)
            {
                clone.DiscoveredClueIds.Add(clueId);
            }

            snapshots.Add(clone);
        }

        return snapshots;
    }

    private readonly record struct CallerIdentity(
        string UserId,
        string DisplayName,
        GameRole Role,
        HabilitationLevel Habilitation);

    private sealed record JoinMutationOutcome(
        string? Error,
        SessionLobbyStateDto? LobbyState,
        GameRole Role,
        HabilitationLevel Habilitation);

    private sealed record LeaveMutationOutcome(
        string? Error,
        IReadOnlyList<string> SessionGroups,
        bool ShouldRemoveSession,
        SessionLobbyStateDto? LobbyStateToBroadcast);

    private sealed record DisconnectMutationOutcome(
        bool ShouldRemoveSession,
        SessionLobbyStateDto? LobbyStateToBroadcast);

    private sealed record ReconnectMutationOutcome(
        bool Found,
        IReadOnlyList<string> SessionGroups,
        GameSnapshotDto? Snapshot,
        SessionLobbyStateDto? LobbyStateToBroadcast)
    {
        public static ReconnectMutationOutcome NotFound { get; } = new(false, [], null, null);
    }

    private sealed record StartMutationOutcome(
        string? Error,
        GamePhase NewPhase,
        IReadOnlyList<(string UserId, GameSnapshotDto Snapshot)> Snapshots,
        IReadOnlyList<StoredClue> CluesToDispatch,
        IReadOnlyList<StoredEvent> EventsToDispatch,
        IReadOnlyCollection<SessionPlayerState> PlayersSnapshot)
    {
        public static StartMutationOutcome Fail(string error) => new(error, default, [], [], [], []);
    }

    private sealed record TickMutationOutcome(
        bool ShouldBroadcast,
        TimerTickDto? TimerTick,
        IReadOnlyList<StoredClue> CluesToDispatch,
        IReadOnlyList<StoredEvent> EventsToDispatch,
        GamePhase? NewPhase,
        IReadOnlyList<(string UserId, GameSnapshotDto Snapshot)> SnapshotsToSend,
        DebriefingDto? Debriefing,
        IReadOnlyCollection<SessionPlayerState> PlayersSnapshot)
    {
        public static TickMutationOutcome NoOp { get; } = new(false, null, [], [], null, [], null, []);
    }

    private sealed record InspectMutationOutcome(
        string? Error,
        ActionResultDto? Result,
        IReadOnlyList<StoredClue> CluesToDispatch,
        StoredEvent? EventToDispatch,
        IReadOnlyCollection<SessionPlayerState> PlayersSnapshot)
    {
        public static InspectMutationOutcome Fail(string error) => new(error, null, [], null, []);
    }

    private sealed record TransmitMutationOutcome(
        string? Error,
        string? RecipientUserId,
        ClueDto? SharedClue,
        StoredEvent? TargetedEvent,
        IReadOnlyCollection<SessionPlayerState> PlayersSnapshot,
        ActionResultDto? Result)
    {
        public static TransmitMutationOutcome Fail(string error) => new(error, null, null, null, [], null);
    }

    private sealed record AccuseMutationOutcome(
        string? Error,
        ActionResultDto? Result,
        StoredEvent? PublicEvent,
        IReadOnlyCollection<SessionPlayerState> PlayersSnapshot,
        DebriefingDto? Debriefing)
    {
        public static AccuseMutationOutcome Fail(string error) => new(error, null, null, [], null);
    }

    private sealed record SabotageMutationOutcome(
        string? Error,
        ActionResultDto? Result,
        StoredEvent? SecretEvent,
        IReadOnlyCollection<SessionPlayerState> PlayersSnapshot,
        DebriefingDto? Debriefing)
    {
        public static SabotageMutationOutcome Fail(string error) => new(error, null, null, [], null);
    }
}
