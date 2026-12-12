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

namespace Enquete.Tests.Scenarios;

public sealed class ProtocoleEclipsePlaythroughTests
{
    private static readonly DateTimeOffset InitialUtcNow = new(2026, 12, 13, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ScenariosDirectory_LoadsAllScenariosAndValidatesProtocoleEclipsePlayability()
    {
        var scenariosDir = FindScenariosDirectory();
        var provider = new JsonScenarioLoader(scenariosDir);

        var summaries = provider.ListScenarios();
        Assert.Contains(summaries, s => s.ScenarioId == "operation-verre-brise");
        Assert.Contains(summaries, s => s.ScenarioId == "protocole-eclipse");

        Assert.True(provider.TryGetScenario("protocole-eclipse", out var scenario));
        Assert.NotNull(scenario);

        Assert.Equal("Protocole Éclipse", scenario.Title);
        Assert.Equal(3, scenario.MinPlayers);
        Assert.Equal(4, scenario.MaxPlayers);

        var totalSeconds = scenario.Phases.Sum(static p => p.DurationSeconds);
        Assert.InRange(totalSeconds, 300, 480);
        Assert.Equal(390, totalSeconds);
        Assert.Equal(45, scenario.Phases.Single(static p => p.Phase == GamePhase.Briefing).DurationSeconds);
        Assert.Equal(270, scenario.Phases.Single(static p => p.Phase == GamePhase.Enquete).DurationSeconds);
        Assert.Equal(75, scenario.Phases.Single(static p => p.Phase == GamePhase.Deliberation).DurationSeconds);
        Assert.Equal(7, scenario.ToSummaryDto().DurationMinutes);

        // 4 suspects dont exactement 1 coupable
        Assert.Equal(4, scenario.Suspects.Count);
        var culprit = Assert.Single(scenario.Suspects, static s => s.IsCulprit);
        Assert.Equal("suspect_lefevre", culprit.SuspectId);
        Assert.Equal("suspect_lefevre", scenario.VictoryConditions.CulpritSuspectId);
        Assert.False(string.IsNullOrWhiteSpace(culprit.Motive));

        // 5 cibles inspectables : 3 sabotables + 2 non sabotables pour éviter tout softlock
        Assert.Equal(5, scenario.Targets.Count);
        Assert.All(scenario.Targets, static t => Assert.True(t.IsInspectable));
        Assert.Equal(3, scenario.Targets.Count(static t => t.IsSabotable));
        var nonSabotableTargets = scenario.Targets.Where(static t => !t.IsSabotable).ToArray();
        Assert.Equal(2, nonSabotableTargets.Length);
        Assert.Contains(nonSabotableTargets, static t => t.TargetId == "registre_habilitations");
        Assert.Contains(nonSabotableTargets, static t => t.TargetId == "boite_noire_liaison");

        // Les cibles non sabotables fournissent bien des indices exploitables même après sabotages
        var nonSabotableClues = scenario.Clues
            .Where(c => c.SourceTargetId is "registre_habilitations" or "boite_noire_liaison")
            .ToArray();
        Assert.Equal(2, nonSabotableClues.Length);

        // 11 indices uniques et calibrés
        Assert.Equal(11, scenario.Clues.Count);
        Assert.Equal(11, scenario.Clues.Select(static c => c.ClueId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(3, scenario.Clues.Count(static c => c.IsInitialBriefingClue));

        // 4 événements scriptés strictement dans les bornes de leur phase
        Assert.Equal(4, scenario.ScriptedEvents.Count);
        foreach (var evt in scenario.ScriptedEvents)
        {
            var phaseDuration = scenario.Phases.Single(p => p.Phase == evt.TriggerPhase).DurationSeconds;
            Assert.InRange(evt.TriggerAfterSeconds, 0, phaseDuration - 1);
        }
    }

    [Fact]
    public async Task Playthrough_InvestigatorsVictory_FullFlowWithAsymmetricIsolation()
    {
        var (engine, _, dispatcher, timeProvider) = CreateEngineFromScenariosDirectory();
        var (mj, enqueteur, analyste, agentDouble) = CreateKeycloakDemoPrincipals();

        // 1. Création du lobby et adhésion des 4 profils alignés sur realm-enquete.json
        var created = await engine.CreateSessionAsync(mj, "conn-mj", new CreateSessionRequest("protocole-eclipse"));
        var sessionId = created.LobbyState.SessionId;
        Assert.Equal("protocole-eclipse", created.LobbyState.ScenarioId);
        Assert.False(created.LobbyState.CanStart);

        await engine.JoinSessionAsync(enqueteur, "conn-enq", sessionId);
        await engine.JoinSessionAsync(analyste, "conn-ana", sessionId);
        var joinedAgent = await engine.JoinSessionAsync(agentDouble, "conn-ad", sessionId);
        Assert.True(joinedAgent.LobbyState.CanStart);
        Assert.Equal(4, joinedAgent.LobbyState.Players.Count);

        // 2. Démarrage : Briefing (45s), evt_eclipse_ouverture_briefing, séparation des indices initiaux
        await engine.StartSessionAsync(mj, sessionId);

        Assert.Contains(dispatcher.PhaseChanges, p => p == (sessionId, GamePhase.Briefing));
        Assert.Contains(
            dispatcher.DispatchedEvents,
            e => e.StoredEvent.Event.Phase == GamePhase.Briefing && e.StoredEvent.Event.Category == "Phase");

        var enqBriefing = engine.BuildSnapshot(enqueteur, sessionId);
        var anaBriefing = engine.BuildSnapshot(analyste, sessionId);
        var adBriefing = engine.BuildSnapshot(agentDouble, sessionId);
        var mjBriefing = engine.BuildSnapshot(mj, sessionId);

        Assert.Equal(GamePhase.Briefing, enqBriefing.Phase);
        Assert.Equal(45, enqBriefing.RemainingSeconds);

        Assert.Contains(enqBriefing.VisibleClues, static c => c.ClueId == "clue_eclipse_briefing_public");
        Assert.DoesNotContain(enqBriefing.VisibleClues, static c => c.ClueId == "clue_eclipse_mission_agent_double");
        Assert.DoesNotContain(enqBriefing.VisibleClues, static c => c.ClueId == "clue_eclipse_dossier_mj");

        Assert.Contains(anaBriefing.VisibleClues, static c => c.ClueId == "clue_eclipse_briefing_public");
        Assert.DoesNotContain(anaBriefing.VisibleClues, static c => c.ClueId == "clue_eclipse_mission_agent_double");
        Assert.DoesNotContain(anaBriefing.VisibleClues, static c => c.ClueId == "clue_eclipse_dossier_mj");

        Assert.Contains(adBriefing.VisibleClues, static c => c.ClueId == "clue_eclipse_mission_agent_double");
        Assert.DoesNotContain(adBriefing.VisibleClues, static c => c.ClueId == "clue_eclipse_dossier_mj");

        Assert.Contains(mjBriefing.VisibleClues, static c => c.ClueId == "clue_eclipse_dossier_mj");

        // 3. Ticks jusqu'à Enquete (45s)
        dispatcher.Clear();
        await AdvanceTicksAsync(engine, timeProvider, 45);

        Assert.Contains(dispatcher.PhaseChanges, p => p == (sessionId, GamePhase.Enquete));
        var enqStartEnquete = engine.BuildSnapshot(enqueteur, sessionId);
        Assert.Equal(GamePhase.Enquete, enqStartEnquete.Phase);
        Assert.Equal(270, enqStartEnquete.RemainingSeconds);

        // 4. Inspections enqueteur1 / analyste1 et 1 sabotage covert par agentdouble1
        var inspectConsole = await engine.InspecterAsync(analyste, new InspectRequest(sessionId, "console_telemetrie"));
        Assert.True(inspectConsole.Success);
        Assert.Equal("clue_eclipse_patch_fantome", inspectConsole.DiscoveredClue?.ClueId);

        var inspectSas = await engine.InspecterAsync(enqueteur, new InspectRequest(sessionId, "sas_salle_blanche"));
        Assert.True(inspectSas.Success);
        Assert.Equal("clue_eclipse_badge_nuit", inspectSas.DiscoveredClue?.ClueId);

        var inspectRegistre = await engine.InspecterAsync(analyste, new InspectRequest(sessionId, "registre_habilitations"));
        Assert.True(inspectRegistre.Success);
        Assert.Equal("clue_eclipse_compte_propulsion", inspectRegistre.DiscoveredClue?.ClueId);

        var inspectBoiteNoire = await engine.InspecterAsync(enqueteur, new InspectRequest(sessionId, "boite_noire_liaison"));
        Assert.True(inspectBoiteNoire.Success);
        Assert.Equal("clue_eclipse_journal_conformite", inspectBoiteNoire.DiscoveredClue?.ClueId);

        // Vérifie la séparation stricte entre Enquêteur, Analyste et Agent Double
        Assert.DoesNotContain(
            engine.BuildSnapshot(enqueteur, sessionId).VisibleClues,
            static c => c.ClueId == "clue_eclipse_patch_fantome");
        Assert.DoesNotContain(
            engine.BuildSnapshot(analyste, sessionId).VisibleClues,
            static c => c.ClueId == "clue_eclipse_badge_nuit");
        Assert.DoesNotContain(
            engine.BuildSnapshot(agentDouble, sessionId).VisibleClues,
            static c => c.ClueId is "clue_eclipse_patch_fantome" or "clue_eclipse_badge_nuit");

        dispatcher.Clear();
        var sab1 = await engine.SaboterAsync(agentDouble, new SabotageRequest(sessionId, "baie_maintenance_b"));
        Assert.True(sab1.Success);

        // Zéro fuite du sabotage vers enqueteur1 et analyste1
        var sabotageEvent = Assert.Single(dispatcher.DispatchedEvents).StoredEvent;
        Assert.Equal(ConfidentialityLevel.SecretCamp, sabotageEvent.Confidentiality);
        Assert.False(sabotageEvent.IsEventVisibleTo(CreatePlayerState("enqueteur1", GameRole.Enqueteur, HabilitationLevel.Confidentiel)));
        Assert.False(sabotageEvent.IsEventVisibleTo(CreatePlayerState("analyste1", GameRole.Analyste, HabilitationLevel.Secret)));

        Assert.DoesNotContain(engine.BuildSnapshot(enqueteur, sessionId).RecentEvents, static e => e.Category == "Sabotage");
        Assert.DoesNotContain(engine.BuildSnapshot(analyste, sessionId).RecentEvents, static e => e.Category == "Sabotage");

        // Inspecter la baie sabotée renvoie le message neutre sans révéler le sabotage
        var sabotagedInspect = await engine.InspecterAsync(enqueteur, new InspectRequest(sessionId, "baie_maintenance_b"));
        Assert.True(sabotagedInspect.Success);
        Assert.Null(sabotagedInspect.DiscoveredClue);
        Assert.Equal("Inspection effectuée : la piste semble altérée ou inexploitable.", sabotagedInspect.Message);

        // 5. Avance horloge jusqu'à 90s d'enquête -> evt_eclipse_alerte_orbite + clue_eclipse_signature_console
        dispatcher.Clear();
        await AdvanceTicksAsync(engine, timeProvider, 90);

        Assert.Contains(
            dispatcher.DispatchedEvents,
            e => e.StoredEvent.Event.Category == "Alerte"
                 && !e.StoredEvent.IsEventVisibleTo(CreatePlayerState("agentdouble1", GameRole.AgentDouble, HabilitationLevel.Secret)));

        var enqAfter90 = engine.BuildSnapshot(enqueteur, sessionId);
        var anaAfter90 = engine.BuildSnapshot(analyste, sessionId);
        var adAfter90 = engine.BuildSnapshot(agentDouble, sessionId);

        Assert.Contains(enqAfter90.VisibleClues, static c => c.ClueId == "clue_eclipse_signature_console");
        Assert.Contains(anaAfter90.VisibleClues, static c => c.ClueId == "clue_eclipse_signature_console");
        Assert.DoesNotContain(adAfter90.VisibleClues, static c => c.ClueId == "clue_eclipse_signature_console");
        Assert.DoesNotContain(adAfter90.RecentEvents, static e => e.Category == "Alerte");

        // 6. Transmission d'indice analyste1 -> enqueteur1
        dispatcher.Clear();
        var transmitResult = await engine.TransmettreIndiceAsync(
            analyste,
            new TransmitClueRequest(sessionId, "clue_eclipse_patch_fantome", "enqueteur1"));
        Assert.True(transmitResult.Success);

        var directClue = Assert.Single(dispatcher.DirectClues);
        Assert.Equal("enqueteur1", directClue.UserId);
        Assert.Equal("clue_eclipse_patch_fantome", directClue.Clue.ClueId);
        Assert.Equal("analyste1", directClue.Clue.SharedByUserId);

        var enqAfterShare = engine.BuildSnapshot(enqueteur, sessionId);
        Assert.Contains(
            enqAfterShare.VisibleClues,
            static c => c.ClueId == "clue_eclipse_patch_fantome" && c.SharedByUserId == "analyste1");
        Assert.DoesNotContain(
            engine.BuildSnapshot(agentDouble, sessionId).VisibleClues,
            static c => c.ClueId == "clue_eclipse_patch_fantome");

        // 7. Avance horloge sur les 180s restants (inclut evt_eclipse_fenetre_brouillage à 180s) -> transition auto Deliberation
        dispatcher.Clear();
        await AdvanceTicksAsync(engine, timeProvider, 180);

        // L'événement covert et l'indice clue_eclipse_canal_brouillage ne fuient jamais aux enquêteurs
        var enqDelib = engine.BuildSnapshot(enqueteur, sessionId);
        var anaDelib = engine.BuildSnapshot(analyste, sessionId);
        var adDelib = engine.BuildSnapshot(agentDouble, sessionId);

        Assert.Equal(GamePhase.Deliberation, enqDelib.Phase);
        Assert.Equal(75, enqDelib.RemainingSeconds);
        Assert.Contains(enqDelib.RecentEvents, static e => e.Category == "Phase" && e.Phase == GamePhase.Deliberation);
        Assert.DoesNotContain(enqDelib.VisibleClues, static c => c.ClueId == "clue_eclipse_canal_brouillage");
        Assert.DoesNotContain(anaDelib.VisibleClues, static c => c.ClueId == "clue_eclipse_canal_brouillage");
        Assert.DoesNotContain(enqDelib.RecentEvents, static e => e.Category == "Covert");
        Assert.DoesNotContain(anaDelib.RecentEvents, static e => e.Category == "Covert");
        Assert.Contains(adDelib.VisibleClues, static c => c.ClueId == "clue_eclipse_canal_brouillage");

        // 8. Accusation finale contre suspect_lefevre -> VictoireEnqueteurs + DebriefingDto complet
        dispatcher.Clear();
        var accusation = await engine.AccuserAsync(enqueteur, new AccuseRequest(sessionId, "suspect_lefevre"));
        Assert.True(accusation.Success);

        Assert.Contains(dispatcher.PhaseChanges, p => p == (sessionId, GamePhase.Terminee));
        var debriefing = Assert.Single(dispatcher.Debriefings);
        Assert.Equal(sessionId, debriefing.SessionId);
        Assert.Equal("protocole-eclipse", debriefing.ScenarioId);
        Assert.Equal(GameOutcome.VictoireEnqueteurs, debriefing.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(debriefing.Summary));
        Assert.Equal(4, debriefing.Players.Count);
        Assert.Contains(debriefing.Players, static p => p.UserId == "agentdouble1" && p.Role == GameRole.AgentDouble);
        Assert.Contains(debriefing.Players, static p => p.UserId == "enqueteur1" && p.Role == GameRole.Enqueteur);
        Assert.Contains(debriefing.Players, static p => p.UserId == "analyste1" && p.Role == GameRole.Analyste);
        Assert.Contains(debriefing.Players, static p => p.UserId == "mj1" && p.Role == GameRole.MaitreDuJeu);
        Assert.NotEmpty(debriefing.AllClues);
        Assert.NotEmpty(debriefing.Timeline);

        var finalSnapshot = engine.BuildSnapshot(enqueteur, sessionId);
        Assert.Equal(GamePhase.Terminee, finalSnapshot.Phase);
        Assert.Equal(GameOutcome.VictoireEnqueteurs, finalSnapshot.Outcome);
        Assert.NotNull(finalSnapshot.Debriefing);
    }

    [Fact]
    public async Task Playthrough_AgentDoubleVictory_TwoSabotagesEndGameImmediatelyWithLeakIsolationBeforeReveal()
    {
        var (engine, _, dispatcher, timeProvider) = CreateEngineFromScenariosDirectory();
        var (mj, enqueteur, analyste, agentDouble) = CreateKeycloakDemoPrincipals();

        var sessionId = (await engine.CreateSessionAsync(mj, "conn-mj", new CreateSessionRequest("protocole-eclipse")))
            .LobbyState.SessionId;
        await engine.JoinSessionAsync(enqueteur, "conn-enq", sessionId);
        await engine.JoinSessionAsync(analyste, "conn-ana", sessionId);
        await engine.JoinSessionAsync(agentDouble, "conn-ad", sessionId);
        await engine.StartSessionAsync(mj, sessionId);

        // Passer la phase de Briefing (45s) pour entrer en Enquete
        await AdvanceTicksAsync(engine, timeProvider, 45);
        dispatcher.Clear();

        // 1er sabotage en phase Enquete
        var sab1 = await engine.SaboterAsync(agentDouble, new SabotageRequest(sessionId, "console_telemetrie"));
        Assert.True(sab1.Success);
        Assert.Empty(dispatcher.PhaseChanges);
        Assert.Empty(dispatcher.Debriefings);

        // Étanchéité stricte avant la révélation finale
        Assert.Throws<HubException>(() => engine.BuildDebriefing(enqueteur, sessionId));
        Assert.Throws<HubException>(() => engine.BuildDebriefing(analyste, sessionId));
        Assert.Throws<HubException>(() => engine.BuildDebriefing(agentDouble, sessionId));

        var enqMid = engine.BuildSnapshot(enqueteur, sessionId);
        var anaMid = engine.BuildSnapshot(analyste, sessionId);
        Assert.Equal(GamePhase.Enquete, enqMid.Phase);
        Assert.DoesNotContain(enqMid.RecentEvents, static e => e.Category == "Sabotage");
        Assert.DoesNotContain(anaMid.RecentEvents, static e => e.Category == "Sabotage");
        Assert.DoesNotContain(enqMid.VisibleClues, static c => c.Confidentiality is ConfidentialityLevel.SecretCamp or ConfidentialityLevel.MaitreDuJeu);
        Assert.DoesNotContain(anaMid.VisibleClues, static c => c.Confidentiality is ConfidentialityLevel.SecretCamp or ConfidentialityLevel.MaitreDuJeu);

        // L'inspection de la cible sabotée ne divulgue ni l'indice ni l'existence d'un sabotage
        var inspectSabotaged = await engine.InspecterAsync(analyste, new InspectRequest(sessionId, "console_telemetrie"));
        Assert.True(inspectSabotaged.Success);
        Assert.Null(inspectSabotaged.DiscoveredClue);
        Assert.Equal("Inspection effectuée : la piste semble altérée ou inexploitable.", inspectSabotaged.Message);

        // 2ème sabotage -> VictoireAgentDouble immédiate
        dispatcher.Clear();
        var sab2 = await engine.SaboterAsync(agentDouble, new SabotageRequest(sessionId, "sas_salle_blanche"));
        Assert.True(sab2.Success);

        Assert.Contains(dispatcher.PhaseChanges, p => p == (sessionId, GamePhase.Terminee));
        var debriefing = Assert.Single(dispatcher.Debriefings);
        Assert.Equal(GameOutcome.VictoireAgentDouble, debriefing.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(debriefing.Summary));
        Assert.Equal(4, debriefing.Players.Count);
        Assert.Contains(debriefing.Players, static p => p.UserId == "agentdouble1" && p.Role == GameRole.AgentDouble);
        Assert.Contains(debriefing.Timeline, static e => e.Category == "Sabotage");

        var enqDebriefing = engine.BuildDebriefing(enqueteur, sessionId);
        Assert.Equal(GameOutcome.VictoireAgentDouble, enqDebriefing.Outcome);
    }

    private static (
        GameEngine Engine,
        InMemoryGameSessionStore Store,
        SpyClueDispatcher Dispatcher,
        MutableTimeProvider TimeProvider) CreateEngineFromScenariosDirectory()
    {
        var timeProvider = new MutableTimeProvider(InitialUtcNow);
        var store = new InMemoryGameSessionStore(timeProvider);
        var scenarioProvider = new JsonScenarioLoader(FindScenariosDirectory());
        var dispatcher = new SpyClueDispatcher();
        var engine = new GameEngine(store, scenarioProvider, dispatcher, timeProvider);
        return (engine, store, dispatcher, timeProvider);
    }

    private static async Task AdvanceTicksAsync(GameEngine engine, MutableTimeProvider timeProvider, int tickCount)
    {
        for (var i = 0; i < tickCount; i++)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(1));
            await engine.TickActiveSessionsAsync();
        }
    }

    private static (ClaimsPrincipal Mj, ClaimsPrincipal Enqueteur, ClaimsPrincipal Analyste, ClaimsPrincipal AgentDouble)
        CreateKeycloakDemoPrincipals() =>
        (
            CreatePrincipal("mj1", "Maitre DuJeu", [EnqueteRoles.MaitreDuJeu], HabilitationLevel.TopSecret),
            CreatePrincipal("enqueteur1", "Enqueteur Un", [EnqueteRoles.Enqueteur], HabilitationLevel.Confidentiel),
            CreatePrincipal("analyste1", "Analyste Un", [EnqueteRoles.Analyste], HabilitationLevel.Secret),
            CreatePrincipal("agentdouble1", "Agent Double", [EnqueteRoles.AgentDouble], HabilitationLevel.Secret)
        );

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

    private static string FindScenariosDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Enquete.Server", "Scenarios");
            if (Directory.Exists(candidate)
                && File.Exists(Path.Combine(candidate, "protocole-eclipse.json")))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException(
            $"Impossible de localiser 'Enquete.Server/Scenarios/protocole-eclipse.json' depuis '{AppContext.BaseDirectory}'.");
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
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
