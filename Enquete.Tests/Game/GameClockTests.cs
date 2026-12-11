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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Enquete.Tests.Game;

public sealed class GameClockTests
{
    private static readonly DateTimeOffset BaseUtcNow = new(2026, 12, 13, 19, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TickActiveSessionsAsync_InLobbyAndTerminee_DoesNotMutateOrEmitTimerTick()
    {
        var (engine, store, dispatcher, timeProvider) = CreateEngine(briefingSeconds: 1);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Secret);

        var sessionId = (await engine.CreateSessionAsync(mj, "c1", new CreateSessionRequest("scen-clock"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "c2", sessionId);
        dispatcher.Clear();

        // Lobby : aucune mutation ni tick
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();

        Assert.True(store.TryRead(sessionId, s => (s.Phase, s.RemainingSeconds), out var lobbyState));
        Assert.Equal((GamePhase.Lobby, 0), lobbyState);
        Assert.Empty(dispatcher.TimerTicks);
        Assert.Empty(dispatcher.PhaseChanges);
        Assert.Empty(dispatcher.DispatchedEvents);
        Assert.Empty(dispatcher.DispatchedClues);
        Assert.Empty(dispatcher.UserSnapshots);
        Assert.Empty(dispatcher.Debriefings);

        // Démarrage (Briefing 1s) -> 1 tick pour passer en Enquete -> accusation fondée -> Terminee
        await engine.StartSessionAsync(mj, sessionId);
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();
        await engine.AccuserAsync(enq, new AccuseRequest(sessionId, "suspect-coupable"));
        dispatcher.Clear();

        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();

        Assert.True(store.TryRead(sessionId, s => (s.Phase, s.RemainingSeconds, s.Outcome), out var endedState));
        Assert.Equal((GamePhase.Terminee, 0, GameOutcome.VictoireEnqueteurs), endedState);
        Assert.Empty(dispatcher.TimerTicks);
        Assert.Empty(dispatcher.PhaseChanges);
        Assert.Empty(dispatcher.DispatchedEvents);
        Assert.Empty(dispatcher.Debriefings);
    }

    [Fact]
    public async Task TickActiveSessionsAsync_InActivePhase_DecrementsRemainingSecondsAndEmitsTimestampedTimerTick()
    {
        var (engine, store, dispatcher, timeProvider) = CreateEngine(briefingSeconds: 10);
        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Confidentiel);

        var sessionId = (await engine.CreateSessionAsync(mj, "c1", new CreateSessionRequest("scen-clock"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "c2", sessionId);
        await engine.StartSessionAsync(mj, sessionId);
        dispatcher.Clear();

        var tickTimestamp = BaseUtcNow.AddSeconds(1);
        timeProvider.SetUtcNow(tickTimestamp);

        await engine.TickActiveSessionsAsync();

        Assert.True(store.TryRead(sessionId, s => (s.Phase, s.RemainingSeconds), out var state));
        Assert.Equal((GamePhase.Briefing, 9), state);

        var tick = Assert.Single(dispatcher.TimerTicks);
        Assert.Equal(sessionId, tick.SessionId);
        Assert.Equal(GamePhase.Briefing, tick.Phase);
        Assert.Equal(9, tick.RemainingSeconds);
        Assert.Equal(tickTimestamp, tick.ServerTimestampUtc);
    }

    [Fact]
    public async Task TickActiveSessionsAsync_ScriptedEventCoupureCourant_IsIdempotentAndStrictlyCompartmentalized()
    {
        var (engine, store, dispatcher, timeProvider) = CreateEngine(
            briefingSeconds: 1,
            enqueteSeconds: 5,
            deliberationSeconds: 2);

        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enqPublic = CreatePrincipal("enq-pub", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Public);
        var anaConfidentiel = CreatePrincipal("ana-conf", "Bob", [EnqueteRoles.Analyste], HabilitationLevel.Confidentiel);
        var agentTopSecret = CreatePrincipal("ad-ts", "Eve", [EnqueteRoles.AgentDouble], HabilitationLevel.TopSecret);

        var sessionId = (await engine.CreateSessionAsync(mj, "c1", new CreateSessionRequest("scen-clock"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enqPublic, "c2", sessionId);
        await engine.JoinSessionAsync(anaConfidentiel, "c3", sessionId);
        await engine.JoinSessionAsync(agentTopSecret, "c4", sessionId);
        await engine.StartSessionAsync(mj, sessionId);

        // Tick 1 : Briefing 1 -> 0 => transition vers Enquete (5s)
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();
        dispatcher.Clear();

        // Tick 2 : Enquete 5 -> 4 (elapsed = 1s, pas encore evt_coupure_courant à 2s)
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();
        Assert.Empty(dispatcher.DispatchedEvents);
        Assert.Empty(dispatcher.DispatchedClues);
        dispatcher.Clear();

        // Tick 3 : Enquete 4 -> 3 (elapsed = 2s => déclenche evt_coupure_courant + débloque clue_alerte_intrusion)
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();

        var dispatchedClue = Assert.Single(dispatcher.DispatchedClues);
        var dispatchedEvt = Assert.Single(dispatcher.DispatchedEvents);

        Assert.Equal("clue_alerte_intrusion", dispatchedClue.StoredClue.Clue.ClueId);
        Assert.Equal(ConfidentialityLevel.Restreint, dispatchedEvt.StoredEvent.Confidentiality);
        Assert.NotEqual(ConfidentialityLevel.Public, dispatchedEvt.StoredEvent.Confidentiality);

        // Ordre hors verrou : Clues -> Events -> TimerTick
        Assert.Equal(
            [nameof(IClueDispatcher.DispatchClueAsync), nameof(IClueDispatcher.DispatchEventAsync), nameof(IClueDispatcher.BroadcastTimerTickAsync)],
            dispatcher.DispatchOrder);

        // Cloisonnement strict :
        // - AgentDouble (même TopSecret) ne voit ni l'événement restreint ni l'indice
        // - Enqueteur (Public) ne voit pas l'indice Confidentiel
        // - Analyste (Confidentiel) et MaitreDuJeu voient événement et indice
        var agentPlayer = CreatePlayerState("ad-ts", GameRole.AgentDouble, HabilitationLevel.TopSecret);
        var enqPlayer = CreatePlayerState("enq-pub", GameRole.Enqueteur, HabilitationLevel.Public);
        var anaPlayer = CreatePlayerState("ana-conf", GameRole.Analyste, HabilitationLevel.Confidentiel);
        var mjPlayer = CreatePlayerState("mj-1", GameRole.MaitreDuJeu, HabilitationLevel.TopSecret);

        Assert.False(dispatchedEvt.StoredEvent.IsEventVisibleTo(agentPlayer));
        Assert.False(dispatchedClue.StoredClue.IsClueVisibleTo(agentPlayer));

        Assert.False(dispatchedClue.StoredClue.IsClueVisibleTo(enqPlayer));

        Assert.True(dispatchedEvt.StoredEvent.IsEventVisibleTo(anaPlayer));
        Assert.True(dispatchedClue.StoredClue.IsClueVisibleTo(anaPlayer));

        Assert.True(dispatchedEvt.StoredEvent.IsEventVisibleTo(mjPlayer));
        Assert.True(dispatchedClue.StoredClue.IsClueVisibleTo(mjPlayer));

        var adSnap = engine.BuildSnapshot(agentTopSecret, sessionId);
        var enqSnap = engine.BuildSnapshot(enqPublic, sessionId);
        var anaSnap = engine.BuildSnapshot(anaConfidentiel, sessionId);
        var mjSnap = engine.BuildSnapshot(mj, sessionId);

        Assert.DoesNotContain(adSnap.RecentEvents, e => e.Message.Contains("micro-coupure", StringComparison.Ordinal));
        Assert.DoesNotContain(adSnap.VisibleClues, c => c.ClueId == "clue_alerte_intrusion");
        Assert.DoesNotContain(enqSnap.VisibleClues, c => c.ClueId == "clue_alerte_intrusion");
        Assert.Contains(anaSnap.RecentEvents, e => e.Message.Contains("micro-coupure", StringComparison.Ordinal));
        Assert.Contains(anaSnap.VisibleClues, c => c.ClueId == "clue_alerte_intrusion");
        Assert.Contains(mjSnap.RecentEvents, e => e.Message.Contains("micro-coupure", StringComparison.Ordinal));
        Assert.Contains(mjSnap.VisibleClues, c => c.ClueId == "clue_alerte_intrusion");

        // Idempotence : un tick supplémentaire ne redéclenche ni evt_coupure_courant ni clue_alerte_intrusion
        dispatcher.Clear();
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();

        Assert.Empty(dispatcher.DispatchedClues);
        // Au tick 4 (elapsed = 3s), evt_fenetre_sabotage se déclenche, mais pas evt_coupure_courant
        Assert.DoesNotContain(
            dispatcher.DispatchedEvents,
            e => e.StoredEvent.Event.Message.Contains("micro-coupure", StringComparison.Ordinal));
        Assert.True(store.TryRead(sessionId, s => s.TriggeredScriptedEventIds.Contains("evt_coupure_courant"), out var tracked));
        Assert.True(tracked);
    }

    [Fact]
    public async Task TickActiveSessionsAsync_SecretCampAndMjScriptedEvents_EnforceRoleIsolation()
    {
        var (engine, _, dispatcher, timeProvider) = CreateEngine(
            briefingSeconds: 1,
            enqueteSeconds: 5,
            deliberationSeconds: 2,
            includeMjScriptedEvent: true);

        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.TopSecret);
        var ana = CreatePrincipal("ana-1", "Bob", [EnqueteRoles.Analyste], HabilitationLevel.TopSecret);
        var agent = CreatePrincipal("ad-1", "Eve", [EnqueteRoles.AgentDouble], HabilitationLevel.Public);

        var sessionId = (await engine.CreateSessionAsync(mj, "c1", new CreateSessionRequest("scen-clock"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "c2", sessionId);
        await engine.JoinSessionAsync(ana, "c3", sessionId);
        await engine.JoinSessionAsync(agent, "c4", sessionId);
        await engine.StartSessionAsync(mj, sessionId);

        // Tick 1: Briefing -> Enquete (5s)
        // Ticks 2..4: elapsed 1s, 2s, 3s (evt_fenetre_sabotage à 3s, evt_mj_brief à 1s)
        for (var i = 0; i < 4; i++)
        {
            if (i == 3)
            {
                dispatcher.Clear();
            }

            timeProvider.Advance(TimeSpan.FromSeconds(1));
            await engine.TickActiveSessionsAsync();
        }

        var sabotageEvt = Assert.Single(dispatcher.DispatchedEvents).StoredEvent;
        Assert.Equal(ConfidentialityLevel.SecretCamp, sabotageEvt.Confidentiality);
        Assert.Equal([GameRole.AgentDouble], sabotageEvt.AllowedRoles);

        var enqState = CreatePlayerState("enq-1", GameRole.Enqueteur, HabilitationLevel.TopSecret);
        var anaState = CreatePlayerState("ana-1", GameRole.Analyste, HabilitationLevel.TopSecret);
        var adState = CreatePlayerState("ad-1", GameRole.AgentDouble, HabilitationLevel.Public);
        var mjState = CreatePlayerState("mj-1", GameRole.MaitreDuJeu, HabilitationLevel.Public);

        Assert.False(sabotageEvt.IsEventVisibleTo(enqState));
        Assert.False(sabotageEvt.IsEventVisibleTo(anaState));
        Assert.True(sabotageEvt.IsEventVisibleTo(adState));
        Assert.True(sabotageEvt.IsEventVisibleTo(mjState));

        Assert.DoesNotContain(engine.BuildSnapshot(enq, sessionId).RecentEvents, e => e.EventId == sabotageEvt.Event.EventId);
        Assert.DoesNotContain(engine.BuildSnapshot(ana, sessionId).RecentEvents, e => e.EventId == sabotageEvt.Event.EventId);
        Assert.Contains(engine.BuildSnapshot(agent, sessionId).RecentEvents, e => e.EventId == sabotageEvt.Event.EventId);
        Assert.Contains(engine.BuildSnapshot(mj, sessionId).RecentEvents, e => e.EventId == sabotageEvt.Event.EventId);

        // Vérifie aussi que l'événement MJ-only est bien ConfidentialityLevel.MaitreDuJeu
        var mjOnlyEvents = engine.BuildSnapshot(mj, sessionId).RecentEvents
            .Where(e => e.Category == "MjOnly")
            .ToArray();
        Assert.Single(mjOnlyEvents);
        Assert.DoesNotContain(engine.BuildSnapshot(agent, sessionId).RecentEvents, e => e.Category == "MjOnly");
        Assert.DoesNotContain(engine.BuildSnapshot(enq, sessionId).RecentEvents, e => e.Category == "MjOnly");
    }

    [Fact]
    public async Task TickActiveSessionsAsync_AutoTransitionsThroughAllPhasesToTempsEcouleAndDebriefing()
    {
        var (engine, store, dispatcher, timeProvider) = CreateEngine(
            briefingSeconds: 2,
            enqueteSeconds: 4,
            deliberationSeconds: 2);

        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Secret);
        var ad = CreatePrincipal("ad-1", "Eve", [EnqueteRoles.AgentDouble], HabilitationLevel.Confidentiel);

        var sessionId = (await engine.CreateSessionAsync(mj, "c1", new CreateSessionRequest("scen-clock"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "c2", sessionId);
        await engine.JoinSessionAsync(ad, "c3", sessionId);
        await engine.StartSessionAsync(mj, sessionId);
        dispatcher.Clear();

        // Tick 1 : Briefing 2 -> 1
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();
        Assert.Empty(dispatcher.PhaseChanges);
        Assert.Equal(1, Assert.Single(dispatcher.TimerTicks).RemainingSeconds);
        dispatcher.Clear();

        // Tick 2 : Briefing 1 -> 0 => Enquete (4s) + snapshots mis à jour
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();

        Assert.Equal((sessionId, GamePhase.Enquete), Assert.Single(dispatcher.PhaseChanges));
        var enqueteTick = Assert.Single(dispatcher.TimerTicks);
        Assert.Equal(GamePhase.Enquete, enqueteTick.Phase);
        Assert.Equal(4, enqueteTick.RemainingSeconds);
        Assert.Equal(3, dispatcher.UserSnapshots.Count);
        Assert.All(dispatcher.UserSnapshots, s => Assert.Equal(GamePhase.Enquete, s.Snapshot.Phase));
        Assert.Contains(
            ActionType.Inspecter,
            Assert.Single(dispatcher.UserSnapshots, s => s.UserId == "enq-1").Snapshot.Self.AllowedActions);
        Assert.Equal(
            [
                nameof(IClueDispatcher.BroadcastPhaseChangedAsync),
                nameof(IClueDispatcher.BroadcastTimerTickAsync),
                nameof(IClueDispatcher.SendSnapshotToUserAsync),
                nameof(IClueDispatcher.SendSnapshotToUserAsync),
                nameof(IClueDispatcher.SendSnapshotToUserAsync)
            ],
            dispatcher.DispatchOrder);

        // Ticks 3, 4, 5 : Enquete 4 -> 3 -> 2 -> 1
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();
        dispatcher.Clear();

        // Tick 6 : Enquete 1 -> 0 => Deliberation (2s) + evt_ouverture_deliberation (0s) + snapshots
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();

        Assert.Equal((sessionId, GamePhase.Deliberation), Assert.Single(dispatcher.PhaseChanges));
        var delibTick = Assert.Single(dispatcher.TimerTicks);
        Assert.Equal(GamePhase.Deliberation, delibTick.Phase);
        Assert.Equal(2, delibTick.RemainingSeconds);

        var openDelibEvt = Assert.Single(dispatcher.DispatchedEvents);
        Assert.Equal(ConfidentialityLevel.Public, openDelibEvt.StoredEvent.Confidentiality);
        Assert.Contains("délibération", openDelibEvt.StoredEvent.Event.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(3, dispatcher.UserSnapshots.Count);
        Assert.All(dispatcher.UserSnapshots, s =>
        {
            Assert.Equal(GamePhase.Deliberation, s.Snapshot.Phase);
            Assert.Contains(s.Snapshot.RecentEvents, e => e.EventId == openDelibEvt.StoredEvent.Event.EventId);
        });

        Assert.Equal(
            [
                nameof(IClueDispatcher.DispatchEventAsync),
                nameof(IClueDispatcher.BroadcastPhaseChangedAsync),
                nameof(IClueDispatcher.BroadcastTimerTickAsync),
                nameof(IClueDispatcher.SendSnapshotToUserAsync),
                nameof(IClueDispatcher.SendSnapshotToUserAsync),
                nameof(IClueDispatcher.SendSnapshotToUserAsync)
            ],
            dispatcher.DispatchOrder);

        // Tick 7 : Deliberation 2 -> 1
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await engine.TickActiveSessionsAsync();
        dispatcher.Clear();

        // Tick 8 : Deliberation 1 -> 0 => Terminee (TempsEcoule, RemainingSeconds == 0, événement public FinDePartie, DebriefingDto)
        var endTimestamp = timeProvider.GetUtcNow().AddSeconds(1);
        timeProvider.SetUtcNow(endTimestamp);
        await engine.TickActiveSessionsAsync();

        Assert.True(store.TryRead(sessionId, s => (s.Phase, s.Outcome, s.RemainingSeconds, s.EndedAtUtc), out var finalState));
        Assert.Equal((GamePhase.Terminee, GameOutcome.TempsEcoule, 0, endTimestamp), finalState);

        var endEvent = Assert.Single(dispatcher.DispatchedEvents).StoredEvent;
        Assert.Equal(ConfidentialityLevel.Public, endEvent.Confidentiality);
        Assert.Equal(HabilitationLevel.Public, endEvent.RequiredHabilitation);
        Assert.Equal("FinDePartie", endEvent.Event.Category);
        Assert.Equal("Le temps imparti est écoulé — la partie est terminée.", endEvent.Event.Message);

        Assert.Equal((sessionId, GamePhase.Terminee), Assert.Single(dispatcher.PhaseChanges));
        var endTick = Assert.Single(dispatcher.TimerTicks);
        Assert.Equal(GamePhase.Terminee, endTick.Phase);
        Assert.Equal(0, endTick.RemainingSeconds);
        Assert.Empty(dispatcher.UserSnapshots);

        var debriefing = Assert.Single(dispatcher.Debriefings);
        Assert.Equal(sessionId, debriefing.SessionId);
        Assert.Equal(GameOutcome.TempsEcoule, debriefing.Outcome);
        Assert.Equal("Le délai d'enquête est écoulé.", debriefing.Summary);
        Assert.Equal(endTimestamp, debriefing.EndedAtUtc);
        Assert.Equal(3, debriefing.Players.Count);
        Assert.Contains(debriefing.Timeline, e => e.EventId == endEvent.Event.EventId);

        Assert.Equal(
            [
                nameof(IClueDispatcher.DispatchEventAsync),
                nameof(IClueDispatcher.BroadcastPhaseChangedAsync),
                nameof(IClueDispatcher.BroadcastTimerTickAsync),
                nameof(IClueDispatcher.BroadcastDebriefingAsync)
            ],
            dispatcher.DispatchOrder);
    }

    [Fact]
    public async Task StartSessionAsync_TriggersZeroSecondScriptedEventsOnFirstPhaseBeforeSnapshots()
    {
        var (engine, _, dispatcher, _) = CreateEngine(
            briefingSeconds: 30,
            includeBriefingZeroSecondEvent: true);

        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Confidentiel);

        var sessionId = (await engine.CreateSessionAsync(mj, "c1", new CreateSessionRequest("scen-clock"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "c2", sessionId);

        await engine.StartSessionAsync(mj, sessionId);

        Assert.Contains(dispatcher.DispatchedClues, c => c.StoredClue.Clue.ClueId == "clue_briefing_scripted");
        Assert.Contains(dispatcher.DispatchedEvents, e => e.StoredEvent.Event.Category == "BriefingAuto");

        var enqSnap = Assert.Single(dispatcher.UserSnapshots, s => s.UserId == "enq-1").Snapshot;
        Assert.Contains(enqSnap.VisibleClues, c => c.ClueId == "clue_briefing_scripted");
        Assert.Contains(enqSnap.RecentEvents, e => e.Category == "BriefingAuto");
    }

    [Fact]
    public async Task TickActiveSessionsAsync_WhenOneSessionFails_ContinuesTickingOtherSessions()
    {
        var timeProvider = new MutableTimeProvider(BaseUtcNow);
        var store = new InMemoryGameSessionStore(timeProvider);
        var scenario = CreateClockTestScenario(briefingSeconds: 10);
        var scenarioProvider = new JsonScenarioLoader([scenario]);
        var failingDispatcher = new FailingFirstSessionDispatcher();
        var engine = new GameEngine(store, scenarioProvider, failingDispatcher, timeProvider);

        var mj = CreatePrincipal("mj-1", "MJ", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret);
        var enq = CreatePrincipal("enq-1", "Alice", [EnqueteRoles.Enqueteur], HabilitationLevel.Confidentiel);

        var s1 = (await engine.CreateSessionAsync(mj, "c1", new CreateSessionRequest("scen-clock"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "c2", s1);
        await engine.StartSessionAsync(mj, s1);

        var s2 = (await engine.CreateSessionAsync(mj, "c3", new CreateSessionRequest("scen-clock"))).LobbyState.SessionId;
        await engine.JoinSessionAsync(enq, "c4", s2);
        await engine.StartSessionAsync(mj, s2);

        failingDispatcher.FailingSessionId = s1;

        await engine.TickActiveSessionsAsync();

        Assert.DoesNotContain(failingDispatcher.SucceededTimerTicks, t => t.SessionId == s1);
        Assert.Contains(failingDispatcher.SucceededTimerTicks, t => t.SessionId == s2 && t.RemainingSeconds == 9);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public void GameClockService_InvalidTickInterval_ThrowsArgumentOutOfRangeException(int milliseconds)
    {
        var engine = new StubTickEngine();
        var options = Options.Create(new GameClockOptions
        {
            TickInterval = TimeSpan.FromMilliseconds(milliseconds)
        });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new GameClockService(
                engine,
                TimeProvider.System,
                options,
                NullLogger<GameClockService>.Instance));
    }

    [Fact]
    public async Task GameClockService_With20MsInterval_TicksPeriodicallySurvivesExceptionsAndStopsOnCancellation()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), new GameClockOptions().TickInterval);

        var targetReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new StubTickEngine(
            throwOnCallNumber: 2,
            onTickCountReached: (4, targetReached));

        using var service = new GameClockService(
            engine,
            TimeProvider.System,
            Options.Create(new GameClockOptions { TickInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<GameClockService>.Instance);

        using var runCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await service.StartAsync(runCts.Token);

        await targetReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(engine.CallCount >= 4);

        await service.StopAsync(CancellationToken.None);
        var countAtStop = engine.CallCount;
        await Task.Delay(TimeSpan.FromMilliseconds(60));
        Assert.Equal(countAtStop, engine.CallCount);
    }

    [Fact]
    public void AddGameClock_RegistersHostedServiceAndOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IGameEngine>(new StubTickEngine());
        services.AddGameClock(options => options.TickInterval = TimeSpan.FromMilliseconds(250));

        using var provider = services.BuildServiceProvider();
        var hostedServices = provider.GetServices<IHostedService>();
        var clockOptions = provider.GetRequiredService<IOptions<GameClockOptions>>().Value;

        Assert.Contains(hostedServices, static s => s is GameClockService);
        Assert.Equal(TimeSpan.FromMilliseconds(250), clockOptions.TickInterval);
    }

    private static (
        GameEngine Engine,
        InMemoryGameSessionStore Store,
        SpyClueDispatcher Dispatcher,
        MutableTimeProvider TimeProvider) CreateEngine(
        int briefingSeconds = 2,
        int enqueteSeconds = 5,
        int deliberationSeconds = 2,
        bool includeMjScriptedEvent = false,
        bool includeBriefingZeroSecondEvent = false)
    {
        var timeProvider = new MutableTimeProvider(BaseUtcNow);
        var store = new InMemoryGameSessionStore(timeProvider);
        var scenario = CreateClockTestScenario(
            briefingSeconds,
            enqueteSeconds,
            deliberationSeconds,
            includeMjScriptedEvent,
            includeBriefingZeroSecondEvent);
        var scenarioProvider = new JsonScenarioLoader([scenario]);
        var dispatcher = new SpyClueDispatcher();
        var engine = new GameEngine(store, scenarioProvider, dispatcher, timeProvider);
        return (engine, store, dispatcher, timeProvider);
    }

    private static ScenarioDefinition CreateClockTestScenario(
        int briefingSeconds = 2,
        int enqueteSeconds = 5,
        int deliberationSeconds = 2,
        bool includeMjScriptedEvent = false,
        bool includeBriefingZeroSecondEvent = false)
    {
        var scriptedEvents = new List<ScenarioScriptedEventDefinition>
        {
            new()
            {
                EventId = "evt_coupure_courant",
                TriggerPhase = GamePhase.Enquete,
                TriggerAfterSeconds = 2,
                Message = "Alerte technique : une micro-coupure électrique vient de réinitialiser le contrôleur Nord.",
                Category = "Alerte",
                UnlockClueId = "clue_alerte_intrusion",
                TargetRoles = [GameRole.Enqueteur, GameRole.Analyste]
            },
            new()
            {
                EventId = "evt_fenetre_sabotage",
                TriggerPhase = GamePhase.Enquete,
                TriggerAfterSeconds = 3,
                Message = "Fenêtre d'opportunité : la supervision automatique est suspendue.",
                Category = "Covert",
                TargetRoles = [GameRole.AgentDouble]
            },
            new()
            {
                EventId = "evt_ouverture_deliberation",
                TriggerPhase = GamePhase.Deliberation,
                TriggerAfterSeconds = 0,
                Message = "La phase de délibération est ouverte : recoupez vos preuves.",
                Category = "Phase",
                TargetRoles = []
            }
        };

        if (includeMjScriptedEvent)
        {
            scriptedEvents.Add(new ScenarioScriptedEventDefinition
            {
                EventId = "evt_mj_brief",
                TriggerPhase = GamePhase.Enquete,
                TriggerAfterSeconds = 1,
                Message = "Note réservée au Maître du Jeu.",
                Category = "MjOnly",
                TargetRoles = [GameRole.MaitreDuJeu]
            });
        }

        if (includeBriefingZeroSecondEvent)
        {
            scriptedEvents.Add(new ScenarioScriptedEventDefinition
            {
                EventId = "evt_briefing_auto",
                TriggerPhase = GamePhase.Briefing,
                TriggerAfterSeconds = 0,
                Message = "Ouverture automatique du dossier de briefing.",
                Category = "BriefingAuto",
                UnlockClueId = "clue_briefing_scripted",
                TargetRoles = [GameRole.Enqueteur, GameRole.Analyste]
            });
        }

        return new ScenarioDefinition
        {
            ScenarioId = "scen-clock",
            Title = "Scénario Horloge",
            Description = "Scénario de test pour l'horloge de jeu et les transitions automatiques.",
            MinPlayers = 2,
            MaxPlayers = 4,
            Phases =
            [
                new ScenarioPhaseDefinition { Phase = GamePhase.Briefing, DurationSeconds = briefingSeconds },
                new ScenarioPhaseDefinition { Phase = GamePhase.Enquete, DurationSeconds = enqueteSeconds },
                new ScenarioPhaseDefinition { Phase = GamePhase.Deliberation, DurationSeconds = deliberationSeconds }
            ],
            Targets =
            [
                new ScenarioTargetDefinition
                {
                    TargetId = "target-labo",
                    Label = "Laboratoire",
                    IsInspectable = true,
                    IsSabotable = true
                }
            ],
            Suspects =
            [
                new ScenarioSuspectDefinition
                {
                    SuspectId = "suspect-coupable",
                    DisplayName = "Henri Delacroix",
                    IsCulprit = true,
                    Motive = "Revente"
                }
            ],
            Clues =
            [
                new ScenarioClueDefinition
                {
                    ClueId = "clue_alerte_intrusion",
                    Title = "Corrélation électrique et badge maître",
                    Content = "La micro-coupure a forcé le repli sur la clé maître.",
                    Confidentiality = ConfidentialityLevel.Confidentiel,
                    RequiredHabilitation = HabilitationLevel.Confidentiel,
                    TargetRoles = [GameRole.Enqueteur, GameRole.Analyste],
                    IsInitialBriefingClue = false
                },
                new ScenarioClueDefinition
                {
                    ClueId = "clue_briefing_scripted",
                    Title = "Dossier initial scripté",
                    Content = "Dossier débloqué dès le début du briefing.",
                    Confidentiality = ConfidentialityLevel.Restreint,
                    RequiredHabilitation = HabilitationLevel.Confidentiel,
                    TargetRoles = [GameRole.Enqueteur, GameRole.Analyste],
                    IsInitialBriefingClue = false
                }
            ],
            ScriptedEvents = scriptedEvents,
            VictoryConditions = new ScenarioVictoryConditions
            {
                CulpritSuspectId = "suspect-coupable",
                MaxFalseAccusations = 2,
                SabotagesRequiredForAgentDouble = 2,
                TimeExpiredSummary = "Le délai d'enquête est écoulé."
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

    private sealed class MutableTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class SpyClueDispatcher : IClueDispatcher
    {
        public List<string> DispatchOrder { get; } = [];
        public List<(string SessionId, StoredClue StoredClue, IReadOnlyCollection<SessionPlayerState> Players)> DispatchedClues { get; } = [];
        public List<(string SessionId, StoredEvent StoredEvent, IReadOnlyCollection<SessionPlayerState> Players)> DispatchedEvents { get; } = [];
        public List<(string UserId, GameSnapshotDto Snapshot)> UserSnapshots { get; } = [];
        public List<(string SessionId, GamePhase Phase)> PhaseChanges { get; } = [];
        public List<TimerTickDto> TimerTicks { get; } = [];
        public List<DebriefingDto> Debriefings { get; } = [];

        public void Clear()
        {
            DispatchOrder.Clear();
            DispatchedClues.Clear();
            DispatchedEvents.Clear();
            UserSnapshots.Clear();
            PhaseChanges.Clear();
            TimerTicks.Clear();
            Debriefings.Clear();
        }

        public Task DispatchClueAsync(string sessionId, StoredClue storedClue, IReadOnlyCollection<SessionPlayerState> sessionPlayers, CancellationToken cancellationToken = default)
        {
            DispatchOrder.Add(nameof(DispatchClueAsync));
            DispatchedClues.Add((sessionId, storedClue, sessionPlayers));
            return Task.CompletedTask;
        }

        public Task DispatchEventAsync(string sessionId, StoredEvent storedEvent, IReadOnlyCollection<SessionPlayerState> sessionPlayers, CancellationToken cancellationToken = default)
        {
            DispatchOrder.Add(nameof(DispatchEventAsync));
            DispatchedEvents.Add((sessionId, storedEvent, sessionPlayers));
            return Task.CompletedTask;
        }

        public Task SendClueToUserAsync(string userId, ClueDto clue, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SendEventToUserAsync(string userId, GameEventDto gameEvent, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SendSnapshotToUserAsync(string userId, GameSnapshotDto snapshot, CancellationToken cancellationToken = default)
        {
            DispatchOrder.Add(nameof(SendSnapshotToUserAsync));
            UserSnapshots.Add((userId, snapshot));
            return Task.CompletedTask;
        }

        public Task SendSessionErrorToUserAsync(string userId, string sessionId, string message, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task BroadcastLobbyStateAsync(string sessionId, SessionLobbyStateDto lobbyState, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task BroadcastPhaseChangedAsync(string sessionId, GamePhase newPhase, CancellationToken cancellationToken = default)
        {
            DispatchOrder.Add(nameof(BroadcastPhaseChangedAsync));
            PhaseChanges.Add((sessionId, newPhase));
            return Task.CompletedTask;
        }

        public Task BroadcastTimerTickAsync(TimerTickDto timerTick, CancellationToken cancellationToken = default)
        {
            DispatchOrder.Add(nameof(BroadcastTimerTickAsync));
            TimerTicks.Add(timerTick);
            return Task.CompletedTask;
        }

        public Task BroadcastDebriefingAsync(DebriefingDto debriefing, CancellationToken cancellationToken = default)
        {
            DispatchOrder.Add(nameof(BroadcastDebriefingAsync));
            Debriefings.Add(debriefing);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingFirstSessionDispatcher : IClueDispatcher
    {
        public string? FailingSessionId { get; set; }
        public List<TimerTickDto> SucceededTimerTicks { get; } = [];

        public Task DispatchClueAsync(string sessionId, StoredClue storedClue, IReadOnlyCollection<SessionPlayerState> sessionPlayers, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task DispatchEventAsync(string sessionId, StoredEvent storedEvent, IReadOnlyCollection<SessionPlayerState> sessionPlayers, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SendClueToUserAsync(string userId, ClueDto clue, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SendEventToUserAsync(string userId, GameEventDto gameEvent, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SendSnapshotToUserAsync(string userId, GameSnapshotDto snapshot, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SendSessionErrorToUserAsync(string userId, string sessionId, string message, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task BroadcastLobbyStateAsync(string sessionId, SessionLobbyStateDto lobbyState, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task BroadcastPhaseChangedAsync(string sessionId, GamePhase newPhase, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task BroadcastTimerTickAsync(TimerTickDto timerTick, CancellationToken cancellationToken = default)
        {
            if (string.Equals(timerTick.SessionId, FailingSessionId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Erreur simulée sur session 1.");
            }

            SucceededTimerTicks.Add(timerTick);
            return Task.CompletedTask;
        }

        public Task BroadcastDebriefingAsync(DebriefingDto debriefing, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class StubTickEngine(
        int? throwOnCallNumber = null,
        (int TargetCount, TaskCompletionSource Completion)? onTickCountReached = null) : IGameEngine
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public Task TickActiveSessionsAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = Interlocked.Increment(ref _callCount);

            if (onTickCountReached is { } target && current >= target.TargetCount)
            {
                target.Completion.TrySetResult();
            }

            if (throwOnCallNumber == current)
            {
                throw new InvalidOperationException("Erreur simulée sur un tick.");
            }

            return Task.CompletedTask;
        }

        public IReadOnlyList<ScenarioSummaryDto> ListScenarios() => [];
        public IReadOnlyList<SessionSummaryDto> ListSessions() => [];
        public Task<SessionJoinResult> CreateSessionAsync(ClaimsPrincipal caller, string connectionId, CreateSessionRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<SessionJoinResult> JoinSessionAsync(ClaimsPrincipal caller, string connectionId, string sessionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<string>> LeaveSessionAsync(ClaimsPrincipal caller, string connectionId, string sessionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SessionReconnectResult>> HandleReconnectAsync(ClaimsPrincipal caller, string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SessionReconnectResult>>([]);
        public Task HandleDisconnectAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task StartSessionAsync(ClaimsPrincipal caller, string sessionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public GameSnapshotDto BuildSnapshot(ClaimsPrincipal caller, string sessionId) =>
            throw new NotSupportedException();
        public DebriefingDto BuildDebriefing(ClaimsPrincipal caller, string sessionId) =>
            throw new NotSupportedException();
        public Task<ActionResultDto> InspecterAsync(ClaimsPrincipal caller, InspectRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ActionResultDto> TransmettreIndiceAsync(ClaimsPrincipal caller, TransmitClueRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ActionResultDto> AccuserAsync(ClaimsPrincipal caller, AccuseRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ActionResultDto> SaboterAsync(ClaimsPrincipal caller, SabotageRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
