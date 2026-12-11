using System.Globalization;
using System.Security.Claims;
using Enquete.Server.Auth;
using Enquete.Server.Dispatching;
using Enquete.Server.Game;
using Enquete.Server.Scenarios;
using Enquete.Server.Sessions;
using Enquete.Shared.Constants;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace Enquete.Tests.Game;

public sealed class GameEngineTests
{
    private static readonly DateTimeOffset FixedUtcNow = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ResolvePrimaryRole_FollowsDeterministicPriority_AndThrowsWhenMissing()
    {
        var allRoles = CreatePrincipal("u1", "Multi", [EnqueteRoles.Enqueteur, EnqueteRoles.Analyste, EnqueteRoles.AgentDouble, EnqueteRoles.MaitreDuJeu], HabilitationLevel.Public);
        Assert.Equal(GameRole.MaitreDuJeu, GameActionPolicy.ResolvePrimaryRole(allRoles));

        var agentAndAnalyste = CreatePrincipal("u2", "Dual", [EnqueteRoles.Enqueteur, EnqueteRoles.Analyste, EnqueteRoles.AgentDouble], HabilitationLevel.Public);
        Assert.Equal(GameRole.AgentDouble, GameActionPolicy.ResolvePrimaryRole(agentAndAnalyste));

        var analysteAndEnq = CreatePrincipal("u3", "Ana", [EnqueteRoles.Enqueteur, EnqueteRoles.Analyste], HabilitationLevel.Public);
        Assert.Equal(GameRole.Analyste, GameActionPolicy.ResolvePrimaryRole(analysteAndEnq));

        var enqOnly = CreatePrincipal("u4", "Enq", [EnqueteRoles.Enqueteur], HabilitationLevel.Public);
        Assert.Equal(GameRole.Enqueteur, GameActionPolicy.ResolvePrimaryRole(enqOnly));

        var noRole = CreatePrincipal("u5", "NoRole", [], HabilitationLevel.Public);
        var ex = Assert.Throws<HubException>(() => GameActionPolicy.ResolvePrimaryRole(noRole));
        Assert.Equal("Aucun rôle métier valide attribué.", ex.Message);
    }

    [Theory]
    [InlineData(GameRole.Enqueteur, GamePhase.Lobby, new ActionType[0])]
    [InlineData(GameRole.AgentDouble, GamePhase.Terminee, new ActionType[0])]
    [InlineData(GameRole.Enqueteur, GamePhase.Briefing, new[] { ActionType.TransmettreIndice })]
    [InlineData(GameRole.MaitreDuJeu, GamePhase.Briefing, new[] { ActionType.TransmettreIndice })]
    [InlineData(GameRole.Enqueteur, GamePhase.Enquete, new[] { ActionType.Inspecter, ActionType.TransmettreIndice, ActionType.Accuser })]
    [InlineData(GameRole.Analyste, GamePhase.Enquete, new[] { ActionType.Inspecter, ActionType.TransmettreIndice, ActionType.Accuser })]
    [InlineData(GameRole.AgentDouble, GamePhase.Enquete, new[] { ActionType.Inspecter, ActionType.TransmettreIndice, ActionType.Accuser, ActionType.Saboter })]
    [InlineData(GameRole.MaitreDuJeu, GamePhase.Enquete, new[] { ActionType.TransmettreIndice })]
    [InlineData(GameRole.Enqueteur, GamePhase.Deliberation, new[] { ActionType.TransmettreIndice, ActionType.Accuser })]
    [InlineData(GameRole.Analyste, GamePhase.Deliberation, new[] { ActionType.TransmettreIndice, ActionType.Accuser })]
    [InlineData(GameRole.AgentDouble, GamePhase.Deliberation, new[] { ActionType.TransmettreIndice, ActionType.Accuser })]
    [InlineData(GameRole.MaitreDuJeu, GamePhase.Deliberation, new[] { ActionType.TransmettreIndice })]
    public void GetAllowedActions_ReturnsExpectedMatrix(
        GameRole role,
        GamePhase phase,
        ActionType[] expectedActions)
    {
        var actions = GameActionPolicy.GetAllowedActions(role, phase);
        Assert.Equal(expectedActions, actions);
    }

    [Fact]
    public async Task CreateSessionAsync_OnlyMaitreDuJeuAllowed_AndRegistersHost()
    {
        var (engine, store, _, _) = CreateEngine();
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Secret);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);

        await Assert.ThrowsAsync<HubException>(() =>
            engine.CreateSessionAsync(enq, "conn-enq", new CreateSessionRequest("scen-test")));

        await Assert.ThrowsAsync<HubException>(() =>
            engine.CreateSessionAsync(mj, "conn-mj", new CreateSessionRequest("scen-inexistant")));

        var result = await engine.CreateSessionAsync(mj, "conn-mj", new CreateSessionRequest("scen-test"));

        Assert.Equal("scen-test", result.LobbyState.ScenarioId);
        Assert.Equal(GamePhase.Lobby, result.LobbyState.Phase);
        Assert.Equal("mj-1", result.LobbyState.HostUserId);
        Assert.Single(result.LobbyState.Players);
        Assert.Contains($"session:{result.LobbyState.SessionId}", result.SessionGroups);
        Assert.Contains($"session:{result.LobbyState.SessionId}:role:maitre_du_jeu", result.SessionGroups);
        Assert.Single(engine.ListScenarios());
        Assert.Single(engine.ListSessions());

        Assert.True(store.TryRead(result.LobbyState.SessionId, s => s.Players["mj-1"].ConnectionIds.Contains("conn-mj"), out var hasConn));
        Assert.True(hasConn);
    }

    [Fact]
    public async Task JoinLeaveDisconnect_EnforcesLobbyCapacityActiveGameAndReconnection()
    {
        var (engine, store, dispatcher, _) = CreateEngine(maxPlayers: 3, minPlayers: 2, firstPhase: GamePhase.Enquete);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Confidentiel);
        var ana = CreatePrincipal("ana-1", "Bob", [EnqueteRoles.Analyste], HabilitationLevel.Secret);
        var extra = CreatePrincipal("enq-2", "Eve", [EnqueteRoles.Enqueteur], HabilitationLevel.Public);

        var created = await engine.CreateSessionAsync(mj, "conn-mj", new CreateSessionRequest("scen-test"));
        var sessionId = created.LobbyState.SessionId;

        var joinEnq = await engine.JoinSessionAsync(enq, "conn-enq", sessionId);
        Assert.Equal(2, joinEnq.LobbyState.Players.Count);
        Assert.Contains($"session:{sessionId}:hab:1", joinEnq.SessionGroups);
        Assert.DoesNotContain($"session:{sessionId}:hab:2", joinEnq.SessionGroups);

        // Leave in Lobby removes player and broadcasts updated lobby
        await engine.LeaveSessionAsync(enq, "conn-enq", sessionId);
        Assert.True(store.TryRead(sessionId, s => s.Players.ContainsKey("enq-1"), out var stillInLobby));
        Assert.False(stillInLobby);

        // Rejoin, fill up to MaxPlayers=3, extra player rejected
        await engine.JoinSessionAsync(enq, "conn-enq", sessionId);
        await engine.JoinSessionAsync(ana, "conn-ana", sessionId);
        await Assert.ThrowsAsync<HubException>(() => engine.JoinSessionAsync(extra, "conn-extra", sessionId));

        // Start session -> Phase becomes Enquete
        await engine.StartSessionAsync(mj, sessionId);

        // New player cannot join active game
        await Assert.ThrowsAsync<HubException>(() => engine.JoinSessionAsync(extra, "conn-extra", sessionId));

        // Disconnect in active game marks IsConnected = false without removing player
        await engine.HandleDisconnectAsync("conn-enq");
        Assert.True(store.TryRead(sessionId, s => s.Players["enq-1"].IsConnected, out var connectedAfterDrop));
        Assert.False(connectedAfterDrop);

        // Existing member can reconnect during active game
        var rejoinActive = await engine.JoinSessionAsync(enq, "conn-enq-2", sessionId);
        Assert.Equal(GamePhase.Enquete, rejoinActive.LobbyState.Phase);
        Assert.True(store.TryRead(sessionId, s => s.Players["enq-1"].IsConnected && s.Players["enq-1"].ConnectionIds.Contains("conn-enq-2"), out var reconnected));
        Assert.True(reconnected);
        Assert.NotEmpty(dispatcher.LobbyBroadcasts);

        // Empty lobby session is removed on disconnect
        var created2 = await engine.CreateSessionAsync(mj, "conn-mj-2", new CreateSessionRequest("scen-test"));
        await engine.HandleDisconnectAsync("conn-mj-2");
        Assert.False(store.TryGetSessionSummary(created2.LobbyState.SessionId, out _));
    }

    [Fact]
    public async Task StartSessionAsync_EnforcesRoleAndMinPlayers_AndDispatchesIndividualSnapshots()
    {
        var (engine, _, dispatcher, _) = CreateEngine(minPlayers: 3, maxPlayers: 4, firstPhase: GamePhase.Briefing);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Confidentiel);
        var ana = CreatePrincipal("ana-1", "Bob", [EnqueteRoles.Analyste], HabilitationLevel.Secret);

        var created = await engine.CreateSessionAsync(mj, "conn-mj", new CreateSessionRequest("scen-test"));
        var sessionId = created.LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "conn-enq", sessionId);

        // Not enough players (2 < 3)
        await Assert.ThrowsAsync<HubException>(() => engine.StartSessionAsync(mj, sessionId));

        await engine.JoinSessionAsync(ana, "conn-ana", sessionId);

        // Enqueteur cannot start session
        await Assert.ThrowsAsync<HubException>(() => engine.StartSessionAsync(enq, sessionId));

        await engine.StartSessionAsync(mj, sessionId);

        // Cannot start twice
        await Assert.ThrowsAsync<HubException>(() => engine.StartSessionAsync(mj, sessionId));

        Assert.Single(dispatcher.PhaseChanges);
        Assert.Equal((sessionId, GamePhase.Briefing), dispatcher.PhaseChanges[0]);
        Assert.Equal(3, dispatcher.UserSnapshots.Count);

        var enqSnapshot = Assert.Single(dispatcher.UserSnapshots, x => x.UserId == "enq-1").Snapshot;
        var mjSnapshot = Assert.Single(dispatcher.UserSnapshots, x => x.UserId == "mj-1").Snapshot;

        Assert.Equal(90, enqSnapshot.RemainingSeconds);
        Assert.Contains(enqSnapshot.VisibleClues, c => c.ClueId == "clue-briefing-pub");
        Assert.DoesNotContain(enqSnapshot.VisibleClues, c => c.ClueId == "clue-briefing-mj");
        Assert.Contains(mjSnapshot.VisibleClues, c => c.ClueId == "clue-briefing-mj");
        Assert.Null(enqSnapshot.Debriefing);
    }

    [Fact]
    public async Task StartSessionAsync_WhenGameMasterLeavesInLobby_ReassignedNonGameMasterHostIsRejected()
    {
        var (engine, store, _, _) = CreateEngine(minPlayers: 2, maxPlayers: 4, firstPhase: GamePhase.Briefing);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Confidentiel);
        var ana = CreatePrincipal("ana-1", "Bob", [EnqueteRoles.Analyste], HabilitationLevel.Secret);

        var sessionId = (await engine.CreateSessionAsync(mj, "conn-mj", new CreateSessionRequest("scen-test"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "conn-enq", sessionId);
        await engine.JoinSessionAsync(ana, "conn-ana", sessionId);

        // MJ leaves in Lobby -> HostUserId is reassigned to a remaining non-MJ player
        await engine.LeaveSessionAsync(mj, "conn-mj", sessionId);

        Assert.True(store.TryRead(sessionId, s => s.HostUserId, out var newHostUserId));
        Assert.True(newHostUserId is "ana-1" or "enq-1");

        // Reassigned non-MJ host must still be rejected by StartSessionAsync
        await Assert.ThrowsAsync<HubException>(() => engine.StartSessionAsync(ana, sessionId));
        await Assert.ThrowsAsync<HubException>(() => engine.StartSessionAsync(enq, sessionId));
    }

    [Fact]
    public async Task InspecterAsync_SabotageHidesCluesWithoutRevealingSabotage_AndNonSabotagedDiscoversAuthorizedOnly()
    {
        var (engine, store, dispatcher, _) = CreateEngine(minPlayers: 3, maxPlayers: 4, firstPhase: GamePhase.Enquete);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Confidentiel);
        var agent = CreatePrincipal("ad-1", "Eve", [EnqueteRoles.AgentDouble], HabilitationLevel.Secret);

        var sessionId = (await engine.CreateSessionAsync(mj, "c1", new CreateSessionRequest("scen-test"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "c2", sessionId);
        await engine.JoinSessionAsync(agent, "c3", sessionId);

        // Rejected in Lobby
        await Assert.ThrowsAsync<HubException>(() => engine.InspecterAsync(enq, new InspectRequest(sessionId, "target-labo")));

        await engine.StartSessionAsync(mj, sessionId);
        dispatcher.Clear();

        // MJ cannot inspect
        await Assert.ThrowsAsync<HubException>(() => engine.InspecterAsync(mj, new InspectRequest(sessionId, "target-labo")));

        // Analyste-only target rejects Enqueteur
        await Assert.ThrowsAsync<HubException>(() => engine.InspecterAsync(enq, new InspectRequest(sessionId, "target-analyste-only")));

        // Enqueteur (hab=1) inspects target-labo: discovers clue-enq-hab1, does NOT discover clue-topsecret or clue-agent-secret
        var inspectOk = await engine.InspecterAsync(enq, new InspectRequest(sessionId, "target-labo"));
        Assert.True(inspectOk.Success);
        Assert.NotNull(inspectOk.DiscoveredClue);
        Assert.Equal("clue-enq-hab1", inspectOk.DiscoveredClue.ClueId);

        var enqSnap = engine.BuildSnapshot(enq, sessionId);
        Assert.Contains(enqSnap.AvailableTargets, t => t.TargetId == "target-labo" && t.IsInspected);
        Assert.Contains(enqSnap.VisibleClues, c => c.ClueId == "clue-enq-hab1");
        Assert.DoesNotContain(enqSnap.VisibleClues, c => c.ClueId == "clue-topsecret");
        Assert.DoesNotContain(enqSnap.VisibleClues, c => c.ClueId == "clue-agent-secret");

        // AgentDouble sabotages target-coffre, then Enqueteur inspects it
        await engine.SaboterAsync(agent, new SabotageRequest(sessionId, "target-coffre"));
        var sabotagedResult = await engine.InspecterAsync(enq, new InspectRequest(sessionId, "target-coffre"));

        Assert.True(sabotagedResult.Success);
        Assert.Equal("Inspection effectuée : la piste semble altérée ou inexploitable.", sabotagedResult.Message);
        Assert.Null(sabotagedResult.DiscoveredClue);
        Assert.True(store.TryRead(sessionId, s => s.Players["enq-1"].InspectedTargetIds.Contains("target-coffre"), out var markedInspected));
        Assert.True(markedInspected);

        var enqSnapAfter = engine.BuildSnapshot(enq, sessionId);
        Assert.DoesNotContain(enqSnapAfter.VisibleClues, c => c.ClueId == "clue-coffre");
    }

    [Fact]
    public async Task TransmettreIndiceAsync_RejectsUnownedClue_AndSendsTargetedClueAndEvent()
    {
        var (engine, _, dispatcher, _) = CreateEngine(minPlayers: 3, maxPlayers: 4, firstPhase: GamePhase.Enquete);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Confidentiel);
        var lowEnq = CreatePrincipal("enq-0", "Marc", [EnqueteRoles.Enqueteur], HabilitationLevel.Public);
        var agent = CreatePrincipal("ad-1", "Eve", [EnqueteRoles.AgentDouble], HabilitationLevel.Secret);

        var sessionId = (await engine.CreateSessionAsync(mj, "c1", new CreateSessionRequest("scen-test"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "c2", sessionId);
        await engine.JoinSessionAsync(lowEnq, "c3", sessionId);
        await engine.JoinSessionAsync(agent, "c4", sessionId);
        await engine.StartSessionAsync(mj, sessionId);

        // AgentDouble discovers SecretCamp clue
        await engine.InspecterAsync(agent, new InspectRequest(sessionId, "target-labo"));
        // Alice (Enqueteur hab=1) discovers clue-enq-hab1
        await engine.InspecterAsync(enq, new InspectRequest(sessionId, "target-labo"));

        // Alice cannot transmit SecretCamp clue she does not see
        await Assert.ThrowsAsync<HubException>(() =>
            engine.TransmettreIndiceAsync(enq, new TransmitClueRequest(sessionId, "clue-agent-secret", "enq-0")));

        // Cannot transmit to self
        await Assert.ThrowsAsync<HubException>(() =>
            engine.TransmettreIndiceAsync(enq, new TransmitClueRequest(sessionId, "clue-enq-hab1", "enq-1")));

        dispatcher.Clear();

        // Alice transmits clue-enq-hab1 to Marc (hab=0)
        var transmitResult = await engine.TransmettreIndiceAsync(
            enq,
            new TransmitClueRequest(sessionId, "clue-enq-hab1", "enq-0"));

        Assert.True(transmitResult.Success);

        var directClue = Assert.Single(dispatcher.DirectClues);
        Assert.Equal("enq-0", directClue.UserId);
        Assert.Equal("clue-enq-hab1", directClue.Clue.ClueId);
        Assert.Equal("enq-1", directClue.Clue.SharedByUserId);

        // Targeted event visible only to sender, recipient, and MJ (never AgentDouble)
        var dispatchedEvt = Assert.Single(dispatcher.DispatchedEvents);
        Assert.True(dispatchedEvt.StoredEvent.IsEventVisibleTo(CreatePlayerState("enq-1", GameRole.Enqueteur, HabilitationLevel.Confidentiel)));
        Assert.True(dispatchedEvt.StoredEvent.IsEventVisibleTo(CreatePlayerState("enq-0", GameRole.Enqueteur, HabilitationLevel.Public)));
        Assert.True(dispatchedEvt.StoredEvent.IsEventVisibleTo(CreatePlayerState("mj-1", GameRole.MaitreDuJeu, HabilitationLevel.Public)));
        Assert.False(dispatchedEvt.StoredEvent.IsEventVisibleTo(CreatePlayerState("ad-1", GameRole.AgentDouble, HabilitationLevel.TopSecret)));

        // Marc now sees the shared clue in his snapshot despite Habilitation=Public
        var marcSnapshot = engine.BuildSnapshot(lowEnq, sessionId);
        Assert.Contains(marcSnapshot.VisibleClues, c => c.ClueId == "clue-enq-hab1" && c.SharedByUserId == "enq-1");
    }

    [Fact]
    public async Task AccuserAsync_CorrectCulprit_EndsGameWithInvestigatorsVictory()
    {
        var (engine, _, dispatcher, _) = CreateEngine(minPlayers: 2, maxPlayers: 4, firstPhase: GamePhase.Enquete);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Secret);

        var sessionId = (await engine.CreateSessionAsync(mj, "c1", new CreateSessionRequest("scen-test"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "c2", sessionId);
        await engine.StartSessionAsync(mj, sessionId);

        // MJ cannot accuse
        await Assert.ThrowsAsync<HubException>(() => engine.AccuserAsync(mj, new AccuseRequest(sessionId, "suspect-coupable")));

        // Debriefing refused for Enqueteur before Terminee, allowed for MJ
        Assert.Throws<HubException>(() => engine.BuildDebriefing(enq, sessionId));
        var mjMidDebriefing = engine.BuildDebriefing(mj, sessionId);
        Assert.Equal(GameOutcome.EnCours, mjMidDebriefing.Outcome);

        dispatcher.Clear();

        var result = await engine.AccuserAsync(enq, new AccuseRequest(sessionId, "suspect-coupable"));
        Assert.True(result.Success);

        Assert.Contains(dispatcher.PhaseChanges, p => p == (sessionId, GamePhase.Terminee));
        var debriefing = Assert.Single(dispatcher.Debriefings);
        Assert.Equal(GameOutcome.VictoireEnqueteurs, debriefing.Outcome);
        Assert.Equal(FixedUtcNow, debriefing.EndedAtUtc);

        var enqDebriefing = engine.BuildDebriefing(enq, sessionId);
        Assert.Equal(GameOutcome.VictoireEnqueteurs, enqDebriefing.Outcome);
        Assert.Equal(2, enqDebriefing.Players.Count);

        var finalSnapshot = engine.BuildSnapshot(enq, sessionId);
        Assert.Equal(GamePhase.Terminee, finalSnapshot.Phase);
        Assert.NotNull(finalSnapshot.Debriefing);
    }

    [Fact]
    public async Task AccuserAsync_ReachingMaxFalseAccusations_EndsGameWithAgentDoubleVictory()
    {
        var (engine, _, dispatcher, _) = CreateEngine(minPlayers: 2, maxPlayers: 4, firstPhase: GamePhase.Deliberation, maxFalseAccusations: 2);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Secret);

        var sessionId = (await engine.CreateSessionAsync(mj, "c1", new CreateSessionRequest("scen-test"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "c2", sessionId);
        await engine.StartSessionAsync(mj, sessionId);
        dispatcher.Clear();

        var firstMiss = await engine.AccuserAsync(enq, new AccuseRequest(sessionId, "suspect-innocent"));
        Assert.False(firstMiss.Success);
        Assert.Empty(dispatcher.PhaseChanges);
        Assert.Empty(dispatcher.Debriefings);

        var secondMiss = await engine.AccuserAsync(enq, new AccuseRequest(sessionId, "suspect-innocent"));
        Assert.False(secondMiss.Success);
        Assert.Contains(dispatcher.PhaseChanges, p => p == (sessionId, GamePhase.Terminee));
        var debriefing = Assert.Single(dispatcher.Debriefings);
        Assert.Equal(GameOutcome.VictoireAgentDouble, debriefing.Outcome);
    }

    [Fact]
    public async Task SaboterAsync_StrictlyAgentDouble_EmitsSecretCampEventAndTriggersVictoryAtThreshold()
    {
        var (engine, _, dispatcher, _) = CreateEngine(minPlayers: 3, maxPlayers: 4, firstPhase: GamePhase.Enquete, sabotagesRequired: 2);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.TopSecret);
        var ana = CreatePrincipal("ana-1", "Bob", [EnqueteRoles.Analyste], HabilitationLevel.TopSecret);
        var agent = CreatePrincipal("ad-1", "Eve", [EnqueteRoles.AgentDouble], HabilitationLevel.Public);

        var sessionId = (await engine.CreateSessionAsync(mj, "c1", new CreateSessionRequest("scen-test"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "c2", sessionId);
        await engine.JoinSessionAsync(ana, "c3", sessionId);
        await engine.JoinSessionAsync(agent, "c4", sessionId);
        await engine.StartSessionAsync(mj, sessionId);
        dispatcher.Clear();

        // Enqueteur, Analyste, MJ strictly forbidden from SaboterAsync
        await Assert.ThrowsAsync<HubException>(() => engine.SaboterAsync(enq, new SabotageRequest(sessionId, "target-labo")));
        await Assert.ThrowsAsync<HubException>(() => engine.SaboterAsync(ana, new SabotageRequest(sessionId, "target-labo")));
        await Assert.ThrowsAsync<HubException>(() => engine.SaboterAsync(mj, new SabotageRequest(sessionId, "target-labo")));

        // Non-sabotable target rejected
        await Assert.ThrowsAsync<HubException>(() => engine.SaboterAsync(agent, new SabotageRequest(sessionId, "target-archives")));

        // First sabotage succeeds and emits SecretCamp event only
        var sab1 = await engine.SaboterAsync(agent, new SabotageRequest(sessionId, "target-labo"));
        Assert.True(sab1.Success);

        // Duplicate sabotage on same target rejected
        await Assert.ThrowsAsync<HubException>(() => engine.SaboterAsync(agent, new SabotageRequest(sessionId, "target-labo")));

        var secretEvt = Assert.Single(dispatcher.DispatchedEvents).StoredEvent;
        Assert.Equal(ConfidentialityLevel.SecretCamp, secretEvt.Confidentiality);
        Assert.Contains(GameRole.AgentDouble, secretEvt.AllowedRoles);
        Assert.False(secretEvt.IsEventVisibleTo(CreatePlayerState("enq-1", GameRole.Enqueteur, HabilitationLevel.TopSecret)));
        Assert.False(secretEvt.IsEventVisibleTo(CreatePlayerState("ana-1", GameRole.Analyste, HabilitationLevel.TopSecret)));
        Assert.True(secretEvt.IsEventVisibleTo(CreatePlayerState("ad-1", GameRole.AgentDouble, HabilitationLevel.Public)));
        Assert.True(secretEvt.IsEventVisibleTo(CreatePlayerState("mj-1", GameRole.MaitreDuJeu, HabilitationLevel.Public)));

        // Enqueteur snapshot does NOT see SecretCamp event or any IsSabotaged flag
        var enqSnap = engine.BuildSnapshot(enq, sessionId);
        Assert.DoesNotContain(enqSnap.RecentEvents, e => e.EventId == secretEvt.Event.EventId);

        // Second sabotage reaches threshold -> Game ends with VictoireAgentDouble
        var sab2 = await engine.SaboterAsync(agent, new SabotageRequest(sessionId, "target-coffre"));
        Assert.True(sab2.Success);
        Assert.Contains(dispatcher.PhaseChanges, p => p == (sessionId, GamePhase.Terminee));
        var debriefing = Assert.Single(dispatcher.Debriefings);
        Assert.Equal(GameOutcome.VictoireAgentDouble, debriefing.Outcome);
    }

    [Fact]
    public async Task HandleReconnectAsync_UserOutsideSession_ReturnsEmptyList_AndInvalidCallerThrows()
    {
        var (engine, _, dispatcher, _) = CreateEngine();
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var outsider = CreatePrincipal("enq-outsider", "Outsider", [EnqueteRoles.Enqueteur], HabilitationLevel.Public);
        var unauthenticated = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "enq-1")
        ]));

        await engine.CreateSessionAsync(mj, "conn-mj", new CreateSessionRequest("scen-test"));
        dispatcher.Clear();

        var results = await engine.HandleReconnectAsync(outsider, "conn-outsider");

        Assert.Empty(results);
        Assert.Empty(dispatcher.LobbyBroadcasts);

        await Assert.ThrowsAsync<HubException>(() => engine.HandleReconnectAsync(unauthenticated, "conn-unauth"));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.HandleReconnectAsync(outsider, " "));
    }

    [Fact]
    public async Task HandleReconnectAsync_InLobby_UpdatesConnectionRejoinsGroupsAndBroadcastsLobbyWithoutSnapshot()
    {
        var (engine, store, dispatcher, _) = CreateEngine();
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Confidentiel);

        var sessionId = (await engine.CreateSessionAsync(mj, "conn-mj", new CreateSessionRequest("scen-test"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "conn-enq-1", sessionId);

        // Simule une perte de connexion transitoire avant reconnexion en Lobby
        Assert.True(store.TryUpdate(sessionId, s =>
        {
            s.Players["enq-1"].IsConnected = false;
            return true;
        }, out _));
        dispatcher.Clear();

        var updatedEnq = CreatePrincipal("enq-1", "Alice Renommée", [EnqueteRoles.Enqueteur], HabilitationLevel.Confidentiel);
        var results = await engine.HandleReconnectAsync(updatedEnq, "conn-enq-2");

        var reconnected = Assert.Single(results);
        Assert.Equal(sessionId, reconnected.SessionId);
        Assert.Null(reconnected.Snapshot);
        Assert.Equal(
            [
                $"session:{sessionId}",
                $"session:{sessionId}:role:enqueteur",
                $"session:{sessionId}:hab:0",
                $"session:{sessionId}:hab:1"
            ],
            reconnected.SessionGroups);

        Assert.True(store.TryRead(sessionId, s =>
            s.Players["enq-1"].IsConnected
            && s.Players["enq-1"].ConnectionIds.Contains("conn-enq-2")
            && s.Players["enq-1"].DisplayName == "Alice Renommée", out var updated));
        Assert.True(updated);

        var lobbyBroadcast = Assert.Single(dispatcher.LobbyBroadcasts);
        Assert.Equal(sessionId, lobbyBroadcast.SessionId);
        var publicEnq = Assert.Single(lobbyBroadcast.LobbyState.Players, p => p.UserId == "enq-1");
        Assert.True(publicEnq.IsConnected);
        Assert.Equal("Alice Renommée", publicEnq.DisplayName);
    }

    [Fact]
    public async Task HandleReconnectAsync_InEnquete_StrictlyFiltersCluesEventsAndRoles()
    {
        var (engine, store, dispatcher, _) = CreateEngine(minPlayers: 3, maxPlayers: 4, firstPhase: GamePhase.Enquete);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Confidentiel);
        var ana = CreatePrincipal("ana-1", "Bob", [EnqueteRoles.Analyste], HabilitationLevel.Secret);
        var agent = CreatePrincipal("ad-1", "Eve", [EnqueteRoles.AgentDouble], HabilitationLevel.Secret);

        var sessionId = (await engine.CreateSessionAsync(mj, "conn-mj", new CreateSessionRequest("scen-test"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "conn-enq", sessionId);
        await engine.JoinSessionAsync(ana, "conn-ana", sessionId);
        await engine.JoinSessionAsync(agent, "conn-ad", sessionId);
        await engine.StartSessionAsync(mj, sessionId);

        await engine.InspecterAsync(enq, new InspectRequest(sessionId, "target-labo"));
        await engine.SaboterAsync(agent, new SabotageRequest(sessionId, "target-coffre"));
        await engine.HandleDisconnectAsync("conn-enq");
        await engine.TickActiveSessionsAsync();

        Assert.True(store.TryRead(sessionId, s => s.Players["enq-1"].IsConnected, out var connectedBeforeReconnect));
        Assert.False(connectedBeforeReconnect);

        dispatcher.Clear();

        var results = await engine.HandleReconnectAsync(enq, "conn-enq-reconnected");

        var reconnected = Assert.Single(results);
        Assert.Equal(sessionId, reconnected.SessionId);
        Assert.Equal(
            [
                $"session:{sessionId}",
                $"session:{sessionId}:role:enqueteur",
                $"session:{sessionId}:hab:0",
                $"session:{sessionId}:hab:1"
            ],
            reconnected.SessionGroups);

        Assert.Empty(dispatcher.LobbyBroadcasts);

        var snapshot = reconnected.Snapshot;
        Assert.NotNull(snapshot);
        Assert.Equal(GamePhase.Enquete, snapshot.Phase);
        Assert.Equal(599, snapshot.RemainingSeconds);
        Assert.Equal(GameRole.Enqueteur, snapshot.Self.Role);
        Assert.Equal(HabilitationLevel.Confidentiel, snapshot.Self.Habilitation);
        Assert.Null(snapshot.Debriefing);

        Assert.Contains(snapshot.VisibleClues, c => c.ClueId == "clue-enq-hab1");
        Assert.DoesNotContain(snapshot.VisibleClues, c => c.ClueId == "clue-topsecret");
        Assert.DoesNotContain(snapshot.VisibleClues, c => c.ClueId == "clue-agent-secret");
        Assert.DoesNotContain(snapshot.VisibleClues, c => c.ClueId == "clue-briefing-mj");
        Assert.DoesNotContain(snapshot.RecentEvents, e => e.Category == "Sabotage");

        Assert.Equal(4, snapshot.Players.Count);
        Assert.True(Assert.Single(snapshot.Players, p => p.UserId == "enq-1").IsConnected);
        Assert.True(Assert.Single(snapshot.Players, p => p.UserId == "mj-1").IsGameMaster);
        Assert.All(snapshot.Players.Where(p => p.UserId != "mj-1"), p => Assert.False(p.IsGameMaster));
    }

    [Fact]
    public async Task HandleReconnectAsync_InTerminee_IncludesDebriefing()
    {
        var (engine, _, _, _) = CreateEngine(minPlayers: 2, maxPlayers: 4, firstPhase: GamePhase.Enquete);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Secret);

        var sessionId = (await engine.CreateSessionAsync(mj, "conn-mj", new CreateSessionRequest("scen-test"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "conn-enq", sessionId);
        await engine.StartSessionAsync(mj, sessionId);

        var accuseResult = await engine.AccuserAsync(enq, new AccuseRequest(sessionId, "suspect-coupable"));
        Assert.True(accuseResult.Success);

        await engine.HandleDisconnectAsync("conn-enq");

        var results = await engine.HandleReconnectAsync(enq, "conn-enq-end");

        var reconnected = Assert.Single(results);
        Assert.NotNull(reconnected.Snapshot);
        Assert.Equal(GamePhase.Terminee, reconnected.Snapshot.Phase);
        Assert.Equal(GameOutcome.VictoireEnqueteurs, reconnected.Snapshot.Outcome);
        Assert.NotNull(reconnected.Snapshot.Debriefing);
        Assert.Equal(GameOutcome.VictoireEnqueteurs, reconnected.Snapshot.Debriefing.Outcome);
        Assert.Equal(2, reconnected.Snapshot.Debriefing.Players.Count);
    }

    [Fact]
    public void AddGameEngine_RegistersSingletonService()
    {
        var services = new ServiceCollection();
        services.AddGameSessionStore();
        services.AddSingleton<IScenarioProvider>(new JsonScenarioLoader([CreateTestScenario()]));
        services.AddSingleton<IClueDispatcher>(new SpyClueDispatcher());
        services.AddGameEngine();

        using var provider = services.BuildServiceProvider();
        var engine1 = provider.GetRequiredService<IGameEngine>();
        var engine2 = provider.GetRequiredService<IGameEngine>();

        Assert.IsType<GameEngine>(engine1);
        Assert.Same(engine1, engine2);
    }

    private static (
        GameEngine Engine,
        InMemoryGameSessionStore Store,
        SpyClueDispatcher Dispatcher,
        TimeProvider TimeProvider) CreateEngine(
        int minPlayers = 2,
        int maxPlayers = 4,
        GamePhase firstPhase = GamePhase.Briefing,
        int maxFalseAccusations = 2,
        int sabotagesRequired = 2)
    {
        var timeProvider = new FixedTimeProvider(FixedUtcNow);
        var store = new InMemoryGameSessionStore(timeProvider);
        var scenario = CreateTestScenario(minPlayers, maxPlayers, firstPhase, maxFalseAccusations, sabotagesRequired);
        var scenarioProvider = new JsonScenarioLoader([scenario]);
        var dispatcher = new SpyClueDispatcher();
        var engine = new GameEngine(store, scenarioProvider, dispatcher, timeProvider);
        return (engine, store, dispatcher, timeProvider);
    }

    private static ScenarioDefinition CreateTestScenario(
        int minPlayers = 2,
        int maxPlayers = 4,
        GamePhase firstPhase = GamePhase.Briefing,
        int maxFalseAccusations = 2,
        int sabotagesRequired = 2)
    {
        var phases = firstPhase switch
        {
            GamePhase.Briefing => new ScenarioPhaseDefinition[]
            {
                new() { Phase = GamePhase.Briefing, DurationSeconds = 90 },
                new() { Phase = GamePhase.Enquete, DurationSeconds = 600 },
                new() { Phase = GamePhase.Deliberation, DurationSeconds = 120 }
            },
            GamePhase.Enquete => new ScenarioPhaseDefinition[]
            {
                new() { Phase = GamePhase.Enquete, DurationSeconds = 600 },
                new() { Phase = GamePhase.Deliberation, DurationSeconds = 120 }
            },
            _ => new ScenarioPhaseDefinition[]
            {
                new() { Phase = GamePhase.Deliberation, DurationSeconds = 120 }
            }
        };

        return new ScenarioDefinition
        {
            ScenarioId = "scen-test",
            Title = "Scénario Test",
            Description = "Scénario complet pour tests unitaires du moteur.",
            MinPlayers = minPlayers,
            MaxPlayers = maxPlayers,
            Phases = phases,
            Targets =
            [
                new ScenarioTargetDefinition
                {
                    TargetId = "target-labo",
                    Label = "Laboratoire",
                    IsInspectable = true,
                    IsSabotable = true
                },
                new ScenarioTargetDefinition
                {
                    TargetId = "target-coffre",
                    Label = "Coffre",
                    IsInspectable = true,
                    IsSabotable = true
                },
                new ScenarioTargetDefinition
                {
                    TargetId = "target-archives",
                    Label = "Archives",
                    IsInspectable = true,
                    IsSabotable = false
                },
                new ScenarioTargetDefinition
                {
                    TargetId = "target-analyste-only",
                    Label = "Terminal Analyste",
                    IsInspectable = true,
                    IsSabotable = false,
                    AllowedRoles = [GameRole.Analyste]
                }
            ],
            Suspects =
            [
                new ScenarioSuspectDefinition
                {
                    SuspectId = "suspect-coupable",
                    DisplayName = "Henri Delacroix",
                    IsCulprit = true,
                    Motive = "Revente de brevets"
                },
                new ScenarioSuspectDefinition
                {
                    SuspectId = "suspect-innocent",
                    DisplayName = "Claire Morel",
                    IsCulprit = false
                }
            ],
            Clues =
            [
                new ScenarioClueDefinition
                {
                    ClueId = "clue-briefing-pub",
                    Title = "Note publique",
                    Content = "Briefing public.",
                    Confidentiality = ConfidentialityLevel.Public,
                    RequiredHabilitation = HabilitationLevel.Public,
                    IsInitialBriefingClue = true
                },
                new ScenarioClueDefinition
                {
                    ClueId = "clue-briefing-mj",
                    Title = "Synthèse MJ",
                    Content = "Coupable : Henri.",
                    Confidentiality = ConfidentialityLevel.MaitreDuJeu,
                    RequiredHabilitation = HabilitationLevel.TopSecret,
                    TargetRoles = [GameRole.MaitreDuJeu],
                    IsInitialBriefingClue = true
                },
                new ScenarioClueDefinition
                {
                    ClueId = "clue-enq-hab1",
                    Title = "Indice Enquêteur",
                    Content = "Trace de badge.",
                    Confidentiality = ConfidentialityLevel.Restreint,
                    RequiredHabilitation = HabilitationLevel.Confidentiel,
                    TargetRoles = [GameRole.Enqueteur],
                    SourceTargetId = "target-labo"
                },
                new ScenarioClueDefinition
                {
                    ClueId = "clue-topsecret",
                    Title = "Indice TopSecret",
                    Content = "Audit secret.",
                    Confidentiality = ConfidentialityLevel.Confidentiel,
                    RequiredHabilitation = HabilitationLevel.TopSecret,
                    TargetRoles = [GameRole.Enqueteur],
                    SourceTargetId = "target-labo"
                },
                new ScenarioClueDefinition
                {
                    ClueId = "clue-agent-secret",
                    Title = "Canal Agent Double",
                    Content = "Instructions secrètes.",
                    Confidentiality = ConfidentialityLevel.SecretCamp,
                    RequiredHabilitation = HabilitationLevel.Confidentiel,
                    TargetRoles = [GameRole.AgentDouble],
                    SourceTargetId = "target-labo"
                },
                new ScenarioClueDefinition
                {
                    ClueId = "clue-coffre",
                    Title = "Indice Coffre",
                    Content = "Preuve coffre.",
                    Confidentiality = ConfidentialityLevel.Public,
                    RequiredHabilitation = HabilitationLevel.Public,
                    SourceTargetId = "target-coffre"
                }
            ],
            VictoryConditions = new ScenarioVictoryConditions
            {
                CulpritSuspectId = "suspect-coupable",
                MaxFalseAccusations = maxFalseAccusations,
                SabotagesRequiredForAgentDouble = sabotagesRequired,
                InvestigatorsVictorySummary = "Victoire des enquêteurs.",
                AgentDoubleVictorySummary = "Victoire de l'agent double."
            }
        };
    }

    private static ClaimsPrincipal CreatePrincipal(
        string userId,
        string displayName,
        IEnumerable<string> roles,
        HabilitationLevel habilitation)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(KeycloakClaimsTransformation.PreferredUsernameClaimType, displayName),
            new(EnqueteClaimTypes.Habilitation, ((int)habilitation).ToString(CultureInfo.InvariantCulture))
        };

        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Bearer"));
    }

    private static SessionPlayerState CreatePlayerState(
        string userId,
        GameRole role,
        HabilitationLevel habilitation) =>
        new()
        {
            UserId = userId,
            DisplayName = userId,
            Role = role,
            Habilitation = habilitation,
            IsConnected = true
        };

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class SpyClueDispatcher : IClueDispatcher
    {
        public List<(string SessionId, StoredClue StoredClue, IReadOnlyCollection<SessionPlayerState> Players)> DispatchedClues { get; } = [];
        public List<(string SessionId, StoredEvent StoredEvent, IReadOnlyCollection<SessionPlayerState> Players)> DispatchedEvents { get; } = [];
        public List<(string UserId, ClueDto Clue)> DirectClues { get; } = [];
        public List<(string UserId, GameSnapshotDto Snapshot)> UserSnapshots { get; } = [];
        public List<(string SessionId, SessionLobbyStateDto LobbyState)> LobbyBroadcasts { get; } = [];
        public List<(string SessionId, GamePhase Phase)> PhaseChanges { get; } = [];
        public List<DebriefingDto> Debriefings { get; } = [];

        public void Clear()
        {
            DispatchedClues.Clear();
            DispatchedEvents.Clear();
            DirectClues.Clear();
            UserSnapshots.Clear();
            LobbyBroadcasts.Clear();
            PhaseChanges.Clear();
            Debriefings.Clear();
        }

        public Task DispatchClueAsync(string sessionId, StoredClue storedClue, IReadOnlyCollection<SessionPlayerState> sessionPlayers, CancellationToken cancellationToken = default)
        {
            DispatchedClues.Add((sessionId, storedClue, sessionPlayers));
            return Task.CompletedTask;
        }

        public Task DispatchEventAsync(string sessionId, StoredEvent storedEvent, IReadOnlyCollection<SessionPlayerState> sessionPlayers, CancellationToken cancellationToken = default)
        {
            DispatchedEvents.Add((sessionId, storedEvent, sessionPlayers));
            return Task.CompletedTask;
        }

        public Task SendClueToUserAsync(string userId, ClueDto clue, CancellationToken cancellationToken = default)
        {
            DirectClues.Add((userId, clue));
            return Task.CompletedTask;
        }

        public Task SendEventToUserAsync(string userId, GameEventDto gameEvent, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SendSnapshotToUserAsync(string userId, GameSnapshotDto snapshot, CancellationToken cancellationToken = default)
        {
            UserSnapshots.Add((userId, snapshot));
            return Task.CompletedTask;
        }

        public Task SendSessionErrorToUserAsync(string userId, string sessionId, string message, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task BroadcastLobbyStateAsync(string sessionId, SessionLobbyStateDto lobbyState, CancellationToken cancellationToken = default)
        {
            LobbyBroadcasts.Add((sessionId, lobbyState));
            return Task.CompletedTask;
        }

        public Task BroadcastPhaseChangedAsync(string sessionId, GamePhase newPhase, CancellationToken cancellationToken = default)
        {
            PhaseChanges.Add((sessionId, newPhase));
            return Task.CompletedTask;
        }

        public Task BroadcastTimerTickAsync(TimerTickDto timerTick, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task BroadcastDebriefingAsync(DebriefingDto debriefing, CancellationToken cancellationToken = default)
        {
            Debriefings.Add(debriefing);
            return Task.CompletedTask;
        }
    }
}
