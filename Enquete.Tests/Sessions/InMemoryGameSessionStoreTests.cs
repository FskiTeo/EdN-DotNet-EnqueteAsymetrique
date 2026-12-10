using System.Reflection;
using Enquete.Server.Sessions;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Enquete.Tests.Sessions;

public sealed class InMemoryGameSessionStoreTests
{
    private static readonly DateTimeOffset FixedUtcNow = new(2026, 12, 13, 17, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CreateSession_UsesInjectedTimeProviderAndReturnsLobbySummary()
    {
        var timeProvider = new MutableTimeProvider(FixedUtcNow);
        var store = new InMemoryGameSessionStore(timeProvider);

        var summary = store.CreateSession(
            scenarioId: "manoir-ombres",
            scenarioTitle: "Le Manoir des Ombres",
            hostUserId: "host-1",
            minPlayers: 3,
            maxPlayers: 6,
            remainingSeconds: 900,
            sessionId: "sess-1");

        Assert.Equal("sess-1", summary.SessionId);
        Assert.Equal("manoir-ombres", summary.ScenarioId);
        Assert.Equal("Le Manoir des Ombres", summary.ScenarioTitle);
        Assert.Equal(GamePhase.Lobby, summary.Phase);
        Assert.Equal(0, summary.PlayerCount);
        Assert.Equal(6, summary.MaxPlayers);
        Assert.Equal(FixedUtcNow, summary.CreatedAtUtc);
    }

    [Fact]
    public void CreateSession_WithDuplicateExplicitSessionId_ThrowsInvalidOperationException()
    {
        var store = new InMemoryGameSessionStore(new MutableTimeProvider(FixedUtcNow));
        store.CreateSession("scen-1", "Scénario 1", "host-1", 2, 5, sessionId: "dup-1");

        Assert.Throws<InvalidOperationException>(() =>
            store.CreateSession("scen-1", "Scénario 1", "host-2", 2, 5, sessionId: "dup-1"));
    }

    [Fact]
    public void TryGetSessionSummary_And_ListSessions_ReturnExpectedSummaries()
    {
        var timeProvider = new MutableTimeProvider(FixedUtcNow);
        var store = new InMemoryGameSessionStore(timeProvider);

        var first = store.CreateSession("scen-a", "Scénario A", "host-a", 2, 4, sessionId: "sess-a");
        timeProvider.UtcNow = FixedUtcNow.AddMinutes(5);
        var second = store.CreateSession("scen-b", "Scénario B", "host-b", 3, 6, sessionId: "sess-b");

        Assert.True(store.TryGetSessionSummary("sess-a", out var found));
        Assert.Equal(first, found);

        Assert.False(store.TryGetSessionSummary("inconnue", out var missing));
        Assert.Null(missing);
        Assert.False(store.TryGetSessionSummary("   ", out var blank));
        Assert.Null(blank);

        var listed = store.ListSessions();
        Assert.Equal(2, listed.Count);
        Assert.Equal(second.SessionId, listed[0].SessionId);
        Assert.Equal(first.SessionId, listed[1].SessionId);
    }

    [Fact]
    public void TryRemoveSession_RemovesExistingSessionAndReturnsFalseWhenAbsent()
    {
        var store = new InMemoryGameSessionStore(new MutableTimeProvider(FixedUtcNow));
        var created = store.CreateSession("scen-1", "Scénario 1", "host-1", 2, 4);

        Assert.True(store.TryRemoveSession(created.SessionId));
        Assert.False(store.TryGetSessionSummary(created.SessionId, out _));
        Assert.False(store.TryRemoveSession(created.SessionId));
        Assert.False(store.TryRemoveSession(""));
    }

    [Fact]
    public void GetActiveSessionIds_ExcludesTerminatedAndRemovedSessions()
    {
        var store = new InMemoryGameSessionStore(new MutableTimeProvider(FixedUtcNow));
        store.CreateSession("scen-1", "S1", "h1", 2, 4, sessionId: "lobby-1");
        store.CreateSession("scen-1", "S1", "h2", 2, 4, sessionId: "enquete-1");
        store.CreateSession("scen-1", "S1", "h3", 2, 4, sessionId: "terminee-1");
        store.CreateSession("scen-1", "S1", "h4", 2, 4, sessionId: "removed-1");

        Assert.True(store.TryUpdate("enquete-1", state => state.Phase = GamePhase.Enquete, out _));
        Assert.True(store.TryUpdate("terminee-1", state => state.Phase = GamePhase.Terminee, out _));
        Assert.True(store.TryRemoveSession("removed-1"));

        var activeIds = store.GetActiveSessionIds();
        Assert.Equal(["enquete-1", "lobby-1"], activeIds);
    }

    [Fact]
    public void GetSessionIdsForUser_And_GetSessionIdsForConnection_ReturnMatchingSessionsOnly()
    {
        var store = new InMemoryGameSessionStore(new MutableTimeProvider(FixedUtcNow));
        store.CreateSession("scen-1", "S1", "h1", 2, 4, sessionId: "s-1");
        store.CreateSession("scen-1", "S1", "h2", 2, 4, sessionId: "s-2");
        store.CreateSession("scen-1", "S1", "h3", 2, 4, sessionId: "s-3");

        store.TryUpdate("s-1", state =>
        {
            var p = CreatePlayer("user-1", "Alice", GameRole.Enqueteur, HabilitationLevel.Confidentiel);
            p.ConnectionIds.Add("conn-a");
            state.Players[p.UserId] = p;
            return true;
        }, out _);

        store.TryUpdate("s-2", state =>
        {
            var p1 = CreatePlayer("user-1", "Alice", GameRole.Analyste, HabilitationLevel.Secret);
            p1.ConnectionIds.Add("conn-b");
            var p2 = CreatePlayer("user-2", "Bob", GameRole.AgentDouble, HabilitationLevel.Secret);
            p2.ConnectionIds.Add("conn-c");
            state.Players[p1.UserId] = p1;
            state.Players[p2.UserId] = p2;
            return true;
        }, out _);

        Assert.Equal(["s-1", "s-2"], store.GetSessionIdsForUser("user-1"));
        Assert.Equal(["s-2"], store.GetSessionIdsForUser("user-2"));
        Assert.Empty(store.GetSessionIdsForUser("user-inconnu"));
        Assert.Empty(store.GetSessionIdsForUser(" "));

        Assert.Equal(["s-1"], store.GetSessionIdsForConnection("conn-a"));
        Assert.Equal(["s-2"], store.GetSessionIdsForConnection("conn-c"));
        Assert.Empty(store.GetSessionIdsForConnection("conn-inconnue"));
        Assert.Empty(store.GetSessionIdsForConnection(""));
    }

    [Fact]
    public void TryRead_And_TryUpdate_MissingSession_ReturnFalseAndDefault()
    {
        var store = new InMemoryGameSessionStore(new MutableTimeProvider(FixedUtcNow));

        Assert.False(store.TryRead("missing", s => s.SessionId, out var readResult));
        Assert.Null(readResult);

        Assert.False(store.TryUpdate("missing", s => ++s.FalseAccusationsCount, out var updateResult));
        Assert.Equal(0, updateResult);
    }

    [Fact]
    public async Task ConcurrentTryUpdate_And_TryRead_OnSameSession_PreserveAllMutationsWithoutLoss()
    {
        const int operationsCount = 40;
        var store = new InMemoryGameSessionStore(new MutableTimeProvider(FixedUtcNow));
        var created = store.CreateSession("scen-stress", "Stress", "host-1", 2, 8, sessionId: "stress-1");

        using var startGate = new ManualResetEventSlim(false);

        var updateTasks = Enumerable.Range(0, operationsCount)
            .Select(index => Task.Run(() =>
            {
                startGate.Wait();

                var updated = store.TryUpdate(created.SessionId, state =>
                {
                    state.FalseAccusationsCount++;

                    var clueId = $"clue-{index}";
                    state.Clues[clueId] = new StoredClue(
                        new ClueDto(
                            clueId,
                            state.SessionId,
                            $"Indice {index}",
                            $"Contenu {index}",
                            ConfidentialityLevel.Public,
                            HabilitationLevel.Public,
                            FixedUtcNow),
                        new HashSet<GameRole>(),
                        new HashSet<string>(StringComparer.Ordinal));

                    state.Events.Add(new StoredEvent(
                        new GameEventDto(
                            $"evt-{index}",
                            state.SessionId,
                            $"Événement {index}",
                            state.Phase,
                            FixedUtcNow),
                        ConfidentialityLevel.Public,
                        HabilitationLevel.Public,
                        new HashSet<GameRole>(),
                        new HashSet<string>(StringComparer.Ordinal)));

                    state.SabotagedTargetIds.Add($"target-{index}");
                    return state.FalseAccusationsCount;
                }, out _);

                Assert.True(updated);
            }))
            .ToArray();

        var readTasks = Enumerable.Range(0, operationsCount)
            .Select(_ => Task.Run(() =>
            {
                startGate.Wait();

                var ok = store.TryRead(
                    created.SessionId,
                    state => (
                        state.FalseAccusationsCount,
                        CluesCount: state.Clues.Count,
                        EventsCount: state.Events.Count,
                        SabotagedCount: state.SabotagedTargetIds.Count),
                    out var snapshot);

                Assert.True(ok);
                Assert.Equal(snapshot.CluesCount, snapshot.FalseAccusationsCount);
                Assert.Equal(snapshot.EventsCount, snapshot.FalseAccusationsCount);
                Assert.Equal(snapshot.SabotagedCount, snapshot.FalseAccusationsCount);
            }))
            .ToArray();

        startGate.Set();
        await Task.WhenAll([.. updateTasks, .. readTasks]);

        Assert.True(store.TryRead(created.SessionId, state => new
        {
            state.FalseAccusationsCount,
            CluesCount = state.Clues.Count,
            EventsCount = state.Events.Count,
            SabotagedCount = state.SabotagedTargetIds.Count
        }, out var finalState));

        Assert.NotNull(finalState);
        Assert.Equal(operationsCount, finalState.FalseAccusationsCount);
        Assert.Equal(operationsCount, finalState.CluesCount);
        Assert.Equal(operationsCount, finalState.EventsCount);
        Assert.Equal(operationsCount, finalState.SabotagedCount);
    }

    [Fact]
    public void ToLobbyStateDto_DoesNotLeakRolesOrHabilitationsOrSabotagedTargets()
    {
        var session = new GameSessionState
        {
            SessionId = "lobby-1",
            ScenarioId = "scen-1",
            ScenarioTitle = "Dossier Oméga",
            HostUserId = "mj-1",
            MinPlayers = 2,
            MaxPlayers = 6,
            CreatedAtUtc = FixedUtcNow,
            Phase = GamePhase.Lobby
        };

        session.Players["u-enq"] = CreatePlayer("u-enq", "Claire", GameRole.Enqueteur, HabilitationLevel.Confidentiel, isConnected: true);
        session.Players["u-double"] = CreatePlayer("u-double", "Bruno", GameRole.AgentDouble, HabilitationLevel.TopSecret, isConnected: false);
        session.Players["mj-1"] = CreatePlayer("mj-1", "Alice", GameRole.MaitreDuJeu, HabilitationLevel.TopSecret, isConnected: true);
        session.SabotagedTargetIds.Add("coffre-fort");

        var lobby = session.ToLobbyStateDto();

        Assert.Equal("lobby-1", lobby.SessionId);
        Assert.Equal("scen-1", lobby.ScenarioId);
        Assert.Equal("Dossier Oméga", lobby.ScenarioTitle);
        Assert.Equal("mj-1", lobby.HostUserId);
        Assert.Equal(GamePhase.Lobby, lobby.Phase);
        Assert.True(lobby.CanStart);
        Assert.Equal(3, lobby.Players.Count);

        var alice = Assert.Single(lobby.Players, p => p.UserId == "mj-1");
        var bruno = Assert.Single(lobby.Players, p => p.UserId == "u-double");
        var claire = Assert.Single(lobby.Players, p => p.UserId == "u-enq");

        Assert.True(alice.IsGameMaster);
        Assert.False(bruno.IsGameMaster);
        Assert.False(claire.IsGameMaster);
        Assert.False(bruno.IsConnected);
        Assert.True(claire.IsConnected);

        var playerPublicProps = typeof(PlayerPublicDto).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("Role", playerPublicProps);
        Assert.DoesNotContain("Habilitation", playerPublicProps);

        var lobbyProps = typeof(SessionLobbyStateDto).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("SabotagedTargetIds", lobbyProps);
    }

    [Theory]
    [InlineData(GamePhase.Lobby, 1, 2, false)]
    [InlineData(GamePhase.Lobby, 2, 2, true)]
    [InlineData(GamePhase.Lobby, 3, 2, true)]
    [InlineData(GamePhase.Briefing, 3, 2, false)]
    [InlineData(GamePhase.Enquete, 3, 2, false)]
    [InlineData(GamePhase.Deliberation, 3, 2, false)]
    [InlineData(GamePhase.Terminee, 3, 2, false)]
    public void ToLobbyStateDto_CanStart_DependsOnPhaseAndMinPlayers(
        GamePhase phase,
        int playerCount,
        int minPlayers,
        bool expectedCanStart)
    {
        var session = new GameSessionState
        {
            SessionId = "s-start",
            ScenarioId = "scen-1",
            ScenarioTitle = "Scénario",
            HostUserId = "u-0",
            MinPlayers = minPlayers,
            MaxPlayers = 6,
            CreatedAtUtc = FixedUtcNow,
            Phase = phase
        };

        for (var i = 0; i < playerCount; i++)
        {
            var userId = $"u-{i}";
            session.Players[userId] = CreatePlayer(userId, $"Joueur {i}", GameRole.Enqueteur, HabilitationLevel.Public);
        }

        var lobby = session.ToLobbyStateDto();

        Assert.Equal(expectedCanStart, lobby.CanStart);
    }

    [Fact]
    public void IsClueVisibleTo_EnforcesStrictConfidentialityAndHabilitationIsolation()
    {
        var enqueteurHab1 = CreatePlayer("enq-1", "Enquêteur", GameRole.Enqueteur, HabilitationLevel.Confidentiel);
        var agentDoubleHab1 = CreatePlayer("ad-1", "Agent Double Hab 1", GameRole.AgentDouble, HabilitationLevel.Confidentiel);
        var agentDoubleHab2 = CreatePlayer("ad-2", "Agent Double Hab 2", GameRole.AgentDouble, HabilitationLevel.Secret);
        var maitreDuJeu = CreatePlayer("mj-1", "MJ", GameRole.MaitreDuJeu, HabilitationLevel.Public);

        var clueSecretCampAgentDouble = CreateStoredClue(
            "clue-secret-camp",
            ConfidentialityLevel.SecretCamp,
            HabilitationLevel.Secret,
            allowedRoles: [GameRole.AgentDouble]);

        var clueMaitreDuJeu = CreateStoredClue(
            "clue-mj",
            ConfidentialityLevel.MaitreDuJeu,
            HabilitationLevel.Public);

        var clueHabSecret = CreateStoredClue(
            "clue-hab-secret",
            ConfidentialityLevel.Confidentiel,
            HabilitationLevel.Secret);

        var clueSharedExplicitly = CreateStoredClue(
            "clue-shared",
            ConfidentialityLevel.SecretCamp,
            HabilitationLevel.TopSecret,
            allowedRoles: [GameRole.AgentDouble],
            allowedUserIds: ["enq-1"]);

        var clueRestreintHab1 = CreateStoredClue(
            "clue-restreint-1",
            ConfidentialityLevel.Restreint,
            HabilitationLevel.Confidentiel);

        var clueRestreintAnalysteOnly = CreateStoredClue(
            "clue-analyste",
            ConfidentialityLevel.Restreint,
            HabilitationLevel.Public,
            allowedRoles: [GameRole.Analyste]);

        var cluePublic = CreateStoredClue(
            "clue-public",
            ConfidentialityLevel.Public,
            HabilitationLevel.TopSecret);

        // Enquêteur (hab=1) : blocages stricts
        Assert.False(clueSecretCampAgentDouble.IsClueVisibleTo(enqueteurHab1));
        Assert.False(clueMaitreDuJeu.IsClueVisibleTo(enqueteurHab1));
        Assert.False(clueHabSecret.IsClueVisibleTo(enqueteurHab1));
        Assert.False(clueRestreintAnalysteOnly.IsClueVisibleTo(enqueteurHab1));

        // Enquêteur (hab=1) : autorisations valides (public, niveau <= 1, partage explicite, découvert)
        Assert.True(cluePublic.IsClueVisibleTo(enqueteurHab1));
        Assert.True(clueRestreintHab1.IsClueVisibleTo(enqueteurHab1));
        Assert.True(clueSharedExplicitly.IsClueVisibleTo(enqueteurHab1));

        enqueteurHab1.DiscoveredClueIds.Add(clueHabSecret.Clue.ClueId);
        Assert.True(clueHabSecret.IsClueVisibleTo(enqueteurHab1));

        // Agent double : SecretCamp exige le rôle ET l'habilitation requise
        Assert.False(clueSecretCampAgentDouble.IsClueVisibleTo(agentDoubleHab1));
        Assert.True(clueSecretCampAgentDouble.IsClueVisibleTo(agentDoubleHab2));

        // Maître du Jeu : voit tout
        Assert.True(clueSecretCampAgentDouble.IsClueVisibleTo(maitreDuJeu));
        Assert.True(clueMaitreDuJeu.IsClueVisibleTo(maitreDuJeu));
        Assert.True(clueHabSecret.IsClueVisibleTo(maitreDuJeu));
        Assert.True(clueSharedExplicitly.IsClueVisibleTo(maitreDuJeu));
        Assert.True(clueRestreintAnalysteOnly.IsClueVisibleTo(maitreDuJeu));
        Assert.True(cluePublic.IsClueVisibleTo(maitreDuJeu));
    }

    [Fact]
    public void IsEventVisibleTo_EnforcesStrictConfidentialityAndHabilitationIsolation()
    {
        var enqueteurHab1 = CreatePlayer("enq-1", "Enquêteur", GameRole.Enqueteur, HabilitationLevel.Confidentiel);
        var agentDoubleHab2 = CreatePlayer("ad-2", "Agent Double", GameRole.AgentDouble, HabilitationLevel.Secret);
        var maitreDuJeu = CreatePlayer("mj-1", "MJ", GameRole.MaitreDuJeu, HabilitationLevel.Public);

        var eventSecretCamp = CreateStoredEvent(
            "evt-secret-camp",
            ConfidentialityLevel.SecretCamp,
            HabilitationLevel.Secret,
            allowedRoles: [GameRole.AgentDouble]);

        var eventMaitreDuJeu = CreateStoredEvent(
            "evt-mj",
            ConfidentialityLevel.MaitreDuJeu,
            HabilitationLevel.Public);

        var eventHabSecret = CreateStoredEvent(
            "evt-hab-secret",
            ConfidentialityLevel.Confidentiel,
            HabilitationLevel.Secret);

        var eventTargetedUser = CreateStoredEvent(
            "evt-targeted",
            ConfidentialityLevel.MaitreDuJeu,
            HabilitationLevel.TopSecret,
            allowedUserIds: ["enq-1"]);

        var eventRestreintHab1 = CreateStoredEvent(
            "evt-restreint-1",
            ConfidentialityLevel.Restreint,
            HabilitationLevel.Confidentiel);

        var eventPublic = CreateStoredEvent(
            "evt-public",
            ConfidentialityLevel.Public,
            HabilitationLevel.Public);

        Assert.False(eventSecretCamp.IsEventVisibleTo(enqueteurHab1));
        Assert.False(eventMaitreDuJeu.IsEventVisibleTo(enqueteurHab1));
        Assert.False(eventHabSecret.IsEventVisibleTo(enqueteurHab1));
        Assert.True(eventTargetedUser.IsEventVisibleTo(enqueteurHab1));
        Assert.True(eventRestreintHab1.IsEventVisibleTo(enqueteurHab1));
        Assert.True(eventPublic.IsEventVisibleTo(enqueteurHab1));

        Assert.True(eventSecretCamp.IsEventVisibleTo(agentDoubleHab2));
        Assert.False(eventMaitreDuJeu.IsEventVisibleTo(agentDoubleHab2));

        Assert.True(eventSecretCamp.IsEventVisibleTo(maitreDuJeu));
        Assert.True(eventMaitreDuJeu.IsEventVisibleTo(maitreDuJeu));
        Assert.True(eventHabSecret.IsEventVisibleTo(maitreDuJeu));
        Assert.True(eventTargetedUser.IsEventVisibleTo(maitreDuJeu));
        Assert.True(eventPublic.IsEventVisibleTo(maitreDuJeu));
    }

    [Fact]
    public void AddGameSessionStore_RegistersSingletonStoreAndSystemTimeProvider()
    {
        var services = new ServiceCollection();
        services.AddGameSessionStore();

        using var provider = services.BuildServiceProvider();

        var timeProvider = provider.GetRequiredService<TimeProvider>();
        var store1 = provider.GetRequiredService<IGameSessionStore>();
        var store2 = provider.GetRequiredService<IGameSessionStore>();

        Assert.Same(TimeProvider.System, timeProvider);
        Assert.IsType<InMemoryGameSessionStore>(store1);
        Assert.Same(store1, store2);
    }

    private static SessionPlayerState CreatePlayer(
        string userId,
        string displayName,
        GameRole role,
        HabilitationLevel habilitation,
        bool isConnected = true) =>
        new()
        {
            UserId = userId,
            DisplayName = displayName,
            Role = role,
            Habilitation = habilitation,
            IsConnected = isConnected
        };

    private static StoredClue CreateStoredClue(
        string clueId,
        ConfidentialityLevel confidentiality,
        HabilitationLevel requiredHabilitation,
        IEnumerable<GameRole>? allowedRoles = null,
        IEnumerable<string>? allowedUserIds = null) =>
        new(
            new ClueDto(
                clueId,
                "sess-1",
                $"Titre {clueId}",
                $"Contenu {clueId}",
                confidentiality,
                requiredHabilitation,
                FixedUtcNow),
            allowedRoles is null ? new HashSet<GameRole>() : new HashSet<GameRole>(allowedRoles),
            allowedUserIds is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(allowedUserIds, StringComparer.Ordinal));

    private static StoredEvent CreateStoredEvent(
        string eventId,
        ConfidentialityLevel confidentiality,
        HabilitationLevel requiredHabilitation,
        IEnumerable<GameRole>? allowedRoles = null,
        IEnumerable<string>? allowedUserIds = null) =>
        new(
            new GameEventDto(
                eventId,
                "sess-1",
                $"Message {eventId}",
                GamePhase.Enquete,
                FixedUtcNow),
            confidentiality,
            requiredHabilitation,
            allowedRoles is null ? new HashSet<GameRole>() : new HashSet<GameRole>(allowedRoles),
            allowedUserIds is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(allowedUserIds, StringComparer.Ordinal));

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
