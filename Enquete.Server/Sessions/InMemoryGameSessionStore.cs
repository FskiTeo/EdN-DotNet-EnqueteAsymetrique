using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;

namespace Enquete.Server.Sessions;

/// <summary>
/// Implémentation thread-safe en mémoire du stockage des sessions avec verrou dédié par session.
/// </summary>
public sealed class InMemoryGameSessionStore(TimeProvider timeProvider) : IGameSessionStore
{
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);

    public SessionSummaryDto CreateSession(
        string scenarioId,
        string scenarioTitle,
        string hostUserId,
        int minPlayers,
        int maxPlayers,
        int remainingSeconds = 0,
        string? sessionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scenarioId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scenarioTitle);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostUserId);
        ArgumentOutOfRangeException.ThrowIfLessThan(minPlayers, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPlayers, minPlayers);
        ArgumentOutOfRangeException.ThrowIfNegative(remainingSeconds);

        var createdAtUtc = _timeProvider.GetUtcNow();

        if (sessionId is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
            var explicitState = CreateInitialState(
                sessionId,
                scenarioId,
                scenarioTitle,
                hostUserId,
                minPlayers,
                maxPlayers,
                remainingSeconds,
                createdAtUtc);

            if (!_sessions.TryAdd(sessionId, new SessionEntry(explicitState)))
            {
                throw new InvalidOperationException($"Une session avec l'identifiant '{sessionId}' existe déjà.");
            }

            return explicitState.ToSummaryDto();
        }

        while (true)
        {
            var generatedSessionId = Guid.NewGuid().ToString("N")[..12];
            var generatedState = CreateInitialState(
                generatedSessionId,
                scenarioId,
                scenarioTitle,
                hostUserId,
                minPlayers,
                maxPlayers,
                remainingSeconds,
                createdAtUtc);

            if (_sessions.TryAdd(generatedSessionId, new SessionEntry(generatedState)))
            {
                return generatedState.ToSummaryDto();
            }
        }
    }

    public bool TryGetSessionSummary(string sessionId, [NotNullWhen(true)] out SessionSummaryDto? summary)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var entry))
        {
            summary = null;
            return false;
        }

        lock (entry.SyncRoot)
        {
            summary = entry.State.ToSummaryDto();
            return true;
        }
    }

    public IReadOnlyList<SessionSummaryDto> ListSessions()
    {
        var summaries = new List<SessionSummaryDto>();

        foreach (var entry in _sessions.Values)
        {
            lock (entry.SyncRoot)
            {
                summaries.Add(entry.State.ToSummaryDto());
            }
        }

        return summaries
            .OrderByDescending(s => s.CreatedAtUtc)
            .ThenBy(s => s.SessionId, StringComparer.Ordinal)
            .ToArray();
    }

    public bool TryRead<TResult>(
        string sessionId,
        Func<GameSessionState, TResult> reader,
        [MaybeNullWhen(false)] out TResult result)
    {
        ArgumentNullException.ThrowIfNull(reader);

        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var entry))
        {
            result = default;
            return false;
        }

        lock (entry.SyncRoot)
        {
            result = reader(entry.State);
            return true;
        }
    }

    public bool TryUpdate<TResult>(
        string sessionId,
        Func<GameSessionState, TResult> mutator,
        [MaybeNullWhen(false)] out TResult result)
    {
        ArgumentNullException.ThrowIfNull(mutator);

        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var entry))
        {
            result = default;
            return false;
        }

        lock (entry.SyncRoot)
        {
            result = mutator(entry.State);
            return true;
        }
    }

    public IReadOnlyList<string> GetActiveSessionIds() =>
        FilterSessionIds(state => state.Phase != GamePhase.Terminee);

    public IReadOnlyList<string> GetSessionIdsForUser(string userId) =>
        string.IsNullOrWhiteSpace(userId)
            ? []
            : FilterSessionIds(state => state.Players.ContainsKey(userId));

    public IReadOnlyList<string> GetSessionIdsForConnection(string connectionId) =>
        string.IsNullOrWhiteSpace(connectionId)
            ? []
            : FilterSessionIds(state =>
                state.Players.Values.Any(player => player.ConnectionIds.Contains(connectionId)));

    public bool TryRemoveSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        return _sessions.TryRemove(sessionId, out _);
    }

    private IReadOnlyList<string> FilterSessionIds(Func<GameSessionState, bool> predicate)
    {
        var sessionIds = new List<string>();

        foreach (var entry in _sessions.Values)
        {
            lock (entry.SyncRoot)
            {
                if (predicate(entry.State))
                {
                    sessionIds.Add(entry.State.SessionId);
                }
            }
        }

        sessionIds.Sort(StringComparer.Ordinal);
        return sessionIds.AsReadOnly();
    }

    private static GameSessionState CreateInitialState(
        string sessionId,
        string scenarioId,
        string scenarioTitle,
        string hostUserId,
        int minPlayers,
        int maxPlayers,
        int remainingSeconds,
        DateTimeOffset createdAtUtc) =>
        new()
        {
            SessionId = sessionId,
            ScenarioId = scenarioId,
            ScenarioTitle = scenarioTitle,
            HostUserId = hostUserId,
            MinPlayers = minPlayers,
            MaxPlayers = maxPlayers,
            CreatedAtUtc = createdAtUtc,
            Phase = GamePhase.Lobby,
            Outcome = GameOutcome.EnCours,
            RemainingSeconds = remainingSeconds
        };

    private sealed class SessionEntry(GameSessionState state)
    {
        public Lock SyncRoot { get; } = new();

        public GameSessionState State { get; } = state;
    }
}
