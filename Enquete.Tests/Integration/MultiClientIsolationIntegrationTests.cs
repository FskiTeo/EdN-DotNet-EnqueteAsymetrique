using System.Threading.Channels;
using Enquete.Server.Sessions;
using Enquete.Shared.Constants;
using Enquete.Shared.Contracts;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Enquete.Tests.Integration;

/// <summary>
/// Tests d'intégration multi-clients vérifiant le cloisonnement strict entre camps,
/// niveaux d'habilitation et sessions parallèles sur le scénario réel "operation-verre-brise".
/// </summary>
public sealed class MultiClientIsolationIntegrationTests(EnqueteWebApplicationFactory factory)
    : IClassFixture<EnqueteWebApplicationFactory>
{
    private const string ScenarioId = "operation-verre-brise";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NegativeWaitDelay = TimeSpan.FromMilliseconds(150);

    private readonly EnqueteWebApplicationFactory _factory = factory;

    [Fact]
    public async Task OperationVerreBrise_FourClientsAndParallelSession_EnforcesStrictIsolationWithoutLeaks()
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        var runId = Guid.NewGuid().ToString("N")[..8];

        await using var mj = CreateClient($"mj-s1-{runId}", "mj.s1", EnqueteRoles.MaitreDuJeu, "3");
        await using var enqueteur = CreateClient($"enq-s1-{runId}", "enqueteur.s1", EnqueteRoles.Enqueteur, "1");
        await using var analyste = CreateClient($"ana-s1-{runId}", "analyste.s1", EnqueteRoles.Analyste, "2");
        await using var agentDouble = CreateClient($"ad-s1-{runId}", "agentdouble.s1", EnqueteRoles.AgentDouble, "2");

        await Task.WhenAll(
            mj.StartAsync(cts.Token),
            enqueteur.StartAsync(cts.Token),
            analyste.StartAsync(cts.Token),
            agentDouble.StartAsync(cts.Token));

        // =====================================================================
        // 1. Lobby & Démarrage sans fuite
        // =====================================================================
        await Assert.ThrowsAsync<HubException>(() =>
            enqueteur.Connection.InvokeAsync<SessionLobbyStateDto>(
                nameof(IEnqueteHub.CreateSessionAsync),
                new CreateSessionRequest(ScenarioId),
                cts.Token));

        var createdLobby = await mj.Connection.InvokeAsync<SessionLobbyStateDto>(
            nameof(IEnqueteHub.CreateSessionAsync),
            new CreateSessionRequest(ScenarioId),
            cts.Token);

        var sessionId = createdLobby.SessionId;
        Assert.Equal(ScenarioId, createdLobby.ScenarioId);
        Assert.Equal(GamePhase.Lobby, createdLobby.Phase);
        Assert.Single(createdLobby.Players);
        Assert.False(createdLobby.CanStart);

        var enqJoinLobby = await enqueteur.Connection.InvokeAsync<SessionLobbyStateDto>(
            nameof(IEnqueteHub.JoinSessionAsync),
            sessionId,
            cts.Token);
        Assert.Equal(2, enqJoinLobby.Players.Count);

        await Assert.ThrowsAsync<HubException>(() =>
            enqueteur.Connection.InvokeAsync(
                nameof(IEnqueteHub.StartSessionAsync),
                sessionId,
                cts.Token));

        var anaJoinLobby = await analyste.Connection.InvokeAsync<SessionLobbyStateDto>(
            nameof(IEnqueteHub.JoinSessionAsync),
            sessionId,
            cts.Token);
        Assert.Equal(3, anaJoinLobby.Players.Count);
        Assert.True(anaJoinLobby.CanStart);

        var adJoinLobby = await agentDouble.Connection.InvokeAsync<SessionLobbyStateDto>(
            nameof(IEnqueteHub.JoinSessionAsync),
            sessionId,
            cts.Token);

        var mjLobby4 = await ReadNextForSessionAsync(
            mj.LobbyStates.Reader,
            l => l.SessionId,
            sessionId,
            cts.Token,
            l => l.Players.Count == 4);
        var enqLobby4 = await ReadNextForSessionAsync(
            enqueteur.LobbyStates.Reader,
            l => l.SessionId,
            sessionId,
            cts.Token,
            l => l.Players.Count == 4);
        var anaLobby4 = await ReadNextForSessionAsync(
            analyste.LobbyStates.Reader,
            l => l.SessionId,
            sessionId,
            cts.Token,
            l => l.Players.Count == 4);

        AssertLobbyWithoutRoleOrHabilitationLeak(mjLobby4, mj.UserId);
        AssertLobbyWithoutRoleOrHabilitationLeak(enqLobby4, mj.UserId);
        AssertLobbyWithoutRoleOrHabilitationLeak(anaLobby4, mj.UserId);
        AssertLobbyWithoutRoleOrHabilitationLeak(adJoinLobby, mj.UserId);

        await mj.Connection.InvokeAsync(nameof(IEnqueteHub.StartSessionAsync), sessionId, cts.Token);

        foreach (var client in new[] { mj, enqueteur, analyste, agentDouble })
        {
            var phaseChange = await ReadNextForSessionAsync(
                client.PhaseChanges.Reader,
                p => p.SessionId,
                sessionId,
                cts.Token);
            Assert.Equal(GamePhase.Briefing, phaseChange.NewPhase);
        }

        var mjSnapshot = await ReadNextForSessionAsync(mj.Snapshots.Reader, s => s.SessionId, sessionId, cts.Token);
        var enqSnapshot = await ReadNextForSessionAsync(enqueteur.Snapshots.Reader, s => s.SessionId, sessionId, cts.Token);
        var anaSnapshot = await ReadNextForSessionAsync(analyste.Snapshots.Reader, s => s.SessionId, sessionId, cts.Token);
        var adSnapshot = await ReadNextForSessionAsync(agentDouble.Snapshots.Reader, s => s.SessionId, sessionId, cts.Token);

        Assert.Equal(GameRole.MaitreDuJeu, mjSnapshot.Self.Role);
        Assert.Equal(HabilitationLevel.TopSecret, mjSnapshot.Self.Habilitation);
        Assert.Contains(mjSnapshot.VisibleClues, c =>
            c.ClueId == "clue_dossier_mj" && c.Confidentiality == ConfidentialityLevel.MaitreDuJeu);

        Assert.Equal(GameRole.Enqueteur, enqSnapshot.Self.Role);
        Assert.Equal(HabilitationLevel.Confidentiel, enqSnapshot.Self.Habilitation);
        Assert.Equal(GameRole.Analyste, anaSnapshot.Self.Role);
        Assert.Equal(HabilitationLevel.Secret, anaSnapshot.Self.Habilitation);
        Assert.Equal(GameRole.AgentDouble, adSnapshot.Self.Role);
        Assert.Equal(HabilitationLevel.Secret, adSnapshot.Self.Habilitation);

        foreach (var nonMjSnapshot in new[] { enqSnapshot, anaSnapshot, adSnapshot })
        {
            Assert.Null(nonMjSnapshot.Debriefing);
            Assert.DoesNotContain(nonMjSnapshot.VisibleClues, c => c.ClueId == "clue_dossier_mj");
            Assert.Contains(nonMjSnapshot.VisibleClues, c => c.ClueId == "clue_badge_nocturne");
            Assert.Single(nonMjSnapshot.Players, p => p.IsGameMaster && p.UserId == mj.UserId);
            Assert.Equal(3, nonMjSnapshot.Players.Count(p => !p.IsGameMaster));
        }

        await Task.Delay(NegativeWaitDelay, cts.Token);
        AssertNoUnreadCluesOrEvents(mj, enqueteur, analyste, agentDouble);

        await Assert.ThrowsAsync<HubException>(() =>
            enqueteur.Connection.InvokeAsync<DebriefingDto?>(
                nameof(IEnqueteHub.RequestDebriefingAsync),
                sessionId,
                cts.Token));

        await Assert.ThrowsAsync<HubException>(() =>
            agentDouble.Connection.InvokeAsync<DebriefingDto?>(
                nameof(IEnqueteHub.RequestDebriefingAsync),
                sessionId,
                cts.Token));

        // =====================================================================
        // 2. Inspection & Cloisonnement par rôle et habilitation
        // =====================================================================
        TransitionSessionToEnquete(sessionId);

        var enqEnqueteSnapshot = await RequestSnapshotAsync(enqueteur, sessionId, cts.Token);
        var anaEnqueteSnapshot = await RequestSnapshotAsync(analyste, sessionId, cts.Token);
        var adEnqueteSnapshot = await RequestSnapshotAsync(agentDouble, sessionId, cts.Token);
        Assert.Equal(GamePhase.Enquete, enqEnqueteSnapshot.Phase);
        Assert.Equal(GamePhase.Enquete, anaEnqueteSnapshot.Phase);
        Assert.Equal(GamePhase.Enquete, adEnqueteSnapshot.Phase);
        Assert.Contains(ActionType.Inspecter, enqEnqueteSnapshot.Self.AllowedActions);

        // Analyste (hab=2) inspecte serveur_logs -> clue_logs_ssh uniquement pour analyste + mj
        var anaInspectResult = await analyste.Connection.InvokeAsync<ActionResultDto>(
            nameof(IEnqueteHub.InspecterAsync),
            new InspectRequest(sessionId, "serveur_logs"),
            cts.Token);
        Assert.True(anaInspectResult.Success);
        Assert.NotNull(anaInspectResult.DiscoveredClue);
        Assert.Equal("clue_logs_ssh", anaInspectResult.DiscoveredClue.ClueId);

        var anaClue = await ReadNextForSessionAsync(analyste.Clues.Reader, c => c.SessionId, sessionId, cts.Token);
        var mjLogsClue = await ReadNextForSessionAsync(mj.Clues.Reader, c => c.SessionId, sessionId, cts.Token);
        Assert.Equal("clue_logs_ssh", anaClue.ClueId);
        Assert.Equal(ConfidentialityLevel.Restreint, anaClue.Confidentiality);
        Assert.Equal("clue_logs_ssh", mjLogsClue.ClueId);

        await DrainPublicEventsAsync(sessionId, "Inspection", cts.Token, mj, enqueteur, analyste, agentDouble);

        await Task.Delay(NegativeWaitDelay, cts.Token);
        AssertNoUnreadCluesOrEvents(mj, enqueteur, analyste, agentDouble);

        Assert.DoesNotContain(
            (await RequestSnapshotAsync(enqueteur, sessionId, cts.Token)).VisibleClues,
            c => c.ClueId == "clue_logs_ssh");
        Assert.DoesNotContain(
            (await RequestSnapshotAsync(agentDouble, sessionId, cts.Token)).VisibleClues,
            c => c.ClueId == "clue_logs_ssh");
        Assert.DoesNotContain(
            (await RequestSnapshotAsync(analyste, sessionId, cts.Token)).VisibleClues,
            c => c.ClueId == "clue_canal_exfiltration");

        // AgentDouble (hab=2) inspecte serveur_logs -> clue_canal_exfiltration uniquement pour agentDouble + mj
        var adInspectResult = await agentDouble.Connection.InvokeAsync<ActionResultDto>(
            nameof(IEnqueteHub.InspecterAsync),
            new InspectRequest(sessionId, "serveur_logs"),
            cts.Token);
        Assert.True(adInspectResult.Success);
        Assert.NotNull(adInspectResult.DiscoveredClue);
        Assert.Equal("clue_canal_exfiltration", adInspectResult.DiscoveredClue.ClueId);

        var adClue = await ReadNextForSessionAsync(agentDouble.Clues.Reader, c => c.SessionId, sessionId, cts.Token);
        var mjSecretCampClue = await ReadNextForSessionAsync(mj.Clues.Reader, c => c.SessionId, sessionId, cts.Token);
        Assert.Equal("clue_canal_exfiltration", adClue.ClueId);
        Assert.Equal(ConfidentialityLevel.SecretCamp, adClue.Confidentiality);
        Assert.Equal("clue_canal_exfiltration", mjSecretCampClue.ClueId);

        await DrainPublicEventsAsync(sessionId, "Inspection", cts.Token, mj, enqueteur, analyste, agentDouble);

        await Task.Delay(NegativeWaitDelay, cts.Token);
        AssertNoUnreadCluesOrEvents(mj, enqueteur, analyste, agentDouble);

        Assert.DoesNotContain(
            (await RequestSnapshotAsync(enqueteur, sessionId, cts.Token)).VisibleClues,
            c => c.ClueId == "clue_canal_exfiltration");
        Assert.DoesNotContain(
            (await RequestSnapshotAsync(analyste, sessionId, cts.Token)).VisibleClues,
            c => c.ClueId == "clue_canal_exfiltration");

        // Enquêteur (hab=1) inspecte coffre_direction -> habilitation insuffisante pour clue_coffre_empreintes (Secret=2)
        var enqCoffreResult = await enqueteur.Connection.InvokeAsync<ActionResultDto>(
            nameof(IEnqueteHub.InspecterAsync),
            new InspectRequest(sessionId, "coffre_direction"),
            cts.Token);
        Assert.True(enqCoffreResult.Success);
        Assert.Null(enqCoffreResult.DiscoveredClue);

        await DrainPublicEventsAsync(sessionId, "Inspection", cts.Token, mj, enqueteur, analyste, agentDouble);

        await Task.Delay(NegativeWaitDelay, cts.Token);
        AssertNoUnreadCluesOrEvents(mj, enqueteur, analyste, agentDouble);

        Assert.DoesNotContain(
            (await RequestSnapshotAsync(enqueteur, sessionId, cts.Token)).VisibleClues,
            c => c.ClueId == "clue_coffre_empreintes");

        // =====================================================================
        // 3. Transmission ciblée d'indice
        // =====================================================================
        await Assert.ThrowsAsync<HubException>(() =>
            enqueteur.Connection.InvokeAsync<ActionResultDto>(
                nameof(IEnqueteHub.TransmettreIndiceAsync),
                new TransmitClueRequest(sessionId, "clue_canal_exfiltration", analyste.UserId),
                cts.Token));

        var transmitResult = await analyste.Connection.InvokeAsync<ActionResultDto>(
            nameof(IEnqueteHub.TransmettreIndiceAsync),
            new TransmitClueRequest(sessionId, "clue_logs_ssh", enqueteur.UserId),
            cts.Token);
        Assert.True(transmitResult.Success);

        var sharedClue = await ReadNextForSessionAsync(enqueteur.Clues.Reader, c => c.SessionId, sessionId, cts.Token);
        Assert.Equal("clue_logs_ssh", sharedClue.ClueId);
        Assert.Equal(analyste.UserId, sharedClue.SharedByUserId);

        await DrainPublicEventsAsync(sessionId, "Transmission", cts.Token, mj, analyste, enqueteur);

        await Task.Delay(NegativeWaitDelay, cts.Token);
        AssertNoUnreadCluesOrEvents(mj, enqueteur, analyste, agentDouble);

        var adSnapshotAfterTransmit = await RequestSnapshotAsync(agentDouble, sessionId, cts.Token);
        Assert.DoesNotContain(adSnapshotAfterTransmit.VisibleClues, c => c.ClueId == "clue_logs_ssh");
        Assert.DoesNotContain(adSnapshotAfterTransmit.RecentEvents, e => e.Category == "Transmission");

        // =====================================================================
        // 4. Sabotage clandestin et masquage
        // =====================================================================
        await Assert.ThrowsAsync<HubException>(() =>
            enqueteur.Connection.InvokeAsync<ActionResultDto>(
                nameof(IEnqueteHub.SaboterAsync),
                new SabotageRequest(sessionId, "atelier_prototypes"),
                cts.Token));

        await Assert.ThrowsAsync<HubException>(() =>
            analyste.Connection.InvokeAsync<ActionResultDto>(
                nameof(IEnqueteHub.SaboterAsync),
                new SabotageRequest(sessionId, "atelier_prototypes"),
                cts.Token));

        var sabotageResult = await agentDouble.Connection.InvokeAsync<ActionResultDto>(
            nameof(IEnqueteHub.SaboterAsync),
            new SabotageRequest(sessionId, "atelier_prototypes"),
            cts.Token);
        Assert.True(sabotageResult.Success);

        await DrainPublicEventsAsync(sessionId, "Sabotage", cts.Token, agentDouble, mj);

        await Task.Delay(NegativeWaitDelay, cts.Token);
        AssertNoUnreadCluesOrEvents(mj, enqueteur, analyste, agentDouble);

        Assert.DoesNotContain(
            (await RequestSnapshotAsync(enqueteur, sessionId, cts.Token)).RecentEvents,
            e => e.Category == "Sabotage");
        Assert.DoesNotContain(
            (await RequestSnapshotAsync(analyste, sessionId, cts.Token)).RecentEvents,
            e => e.Category == "Sabotage");

        var enqAtelierResult = await enqueteur.Connection.InvokeAsync<ActionResultDto>(
            nameof(IEnqueteHub.InspecterAsync),
            new InspectRequest(sessionId, "atelier_prototypes"),
            cts.Token);
        Assert.True(enqAtelierResult.Success);
        Assert.Null(enqAtelierResult.DiscoveredClue);
        Assert.DoesNotContain("sabot", enqAtelierResult.Message, StringComparison.OrdinalIgnoreCase);

        await Task.Delay(NegativeWaitDelay, cts.Token);
        AssertNoUnreadCluesOrEvents(mj, enqueteur, analyste, agentDouble);

        var enqSnapshotAfterSabotagedInspect = await RequestSnapshotAsync(enqueteur, sessionId, cts.Token);
        Assert.DoesNotContain(enqSnapshotAfterSabotagedInspect.VisibleClues, c => c.ClueId == "clue_prototype_fissure");
        Assert.Contains(enqSnapshotAfterSabotagedInspect.AvailableTargets, t =>
            t.TargetId == "atelier_prototypes" && t.IsInspected);

        // =====================================================================
        // 5. Isolation stricte inter-sessions (S1 vs S2 simultanées)
        // =====================================================================
        await using var s2Mj = CreateClient($"mj-s2-{runId}", "mj.s2", EnqueteRoles.MaitreDuJeu, "3");
        await using var s2Enqueteur = CreateClient($"enq-s2-{runId}", "enqueteur.s2", EnqueteRoles.Enqueteur, "1");
        await using var s2Analyste = CreateClient($"ana-s2-{runId}", "analyste.s2", EnqueteRoles.Analyste, "2");
        await using var s2AgentDouble = CreateClient($"ad-s2-{runId}", "agentdouble.s2", EnqueteRoles.AgentDouble, "2");

        await Task.WhenAll(
            s2Mj.StartAsync(cts.Token),
            s2Enqueteur.StartAsync(cts.Token),
            s2Analyste.StartAsync(cts.Token),
            s2AgentDouble.StartAsync(cts.Token));

        var s2Lobby = await s2Mj.Connection.InvokeAsync<SessionLobbyStateDto>(
            nameof(IEnqueteHub.CreateSessionAsync),
            new CreateSessionRequest(ScenarioId),
            cts.Token);
        var sessionId2 = s2Lobby.SessionId;
        Assert.NotEqual(sessionId, sessionId2);

        await s2Enqueteur.Connection.InvokeAsync<SessionLobbyStateDto>(nameof(IEnqueteHub.JoinSessionAsync), sessionId2, cts.Token);
        await s2Analyste.Connection.InvokeAsync<SessionLobbyStateDto>(nameof(IEnqueteHub.JoinSessionAsync), sessionId2, cts.Token);
        await s2AgentDouble.Connection.InvokeAsync<SessionLobbyStateDto>(nameof(IEnqueteHub.JoinSessionAsync), sessionId2, cts.Token);

        await ReadNextForSessionAsync(s2Mj.LobbyStates.Reader, l => l.SessionId, sessionId2, cts.Token, l => l.Players.Count == 4);
        await ReadNextForSessionAsync(s2Enqueteur.LobbyStates.Reader, l => l.SessionId, sessionId2, cts.Token, l => l.Players.Count == 4);
        await ReadNextForSessionAsync(s2Analyste.LobbyStates.Reader, l => l.SessionId, sessionId2, cts.Token, l => l.Players.Count == 4);

        await s2Mj.Connection.InvokeAsync(nameof(IEnqueteHub.StartSessionAsync), sessionId2, cts.Token);

        foreach (var s2Client in new[] { s2Mj, s2Enqueteur, s2Analyste, s2AgentDouble })
        {
            var phase = await ReadNextForSessionAsync(s2Client.PhaseChanges.Reader, p => p.SessionId, sessionId2, cts.Token);
            Assert.Equal(GamePhase.Briefing, phase.NewPhase);
            await ReadNextForSessionAsync(s2Client.Snapshots.Reader, s => s.SessionId, sessionId2, cts.Token);
        }

        TransitionSessionToEnquete(sessionId2);

        await Task.Delay(NegativeWaitDelay, cts.Token);
        AssertAllChannelsEmpty(mj, enqueteur, analyste, agentDouble);
        AssertAllChannelsEmpty(s2Mj, s2Enqueteur, s2Analyste, s2AgentDouble);

        // Actions & fausse accusation dans S1 -> aucune fuite sur S2
        var falseAccusationResult = await enqueteur.Connection.InvokeAsync<ActionResultDto>(
            nameof(IEnqueteHub.AccuserAsync),
            new AccuseRequest(sessionId, "suspect_morel"),
            cts.Token);
        Assert.False(falseAccusationResult.Success);

        await DrainPublicEventsAsync(sessionId, "Accusation", cts.Token, mj, enqueteur, analyste, agentDouble);

        var adReinspectResult = await agentDouble.Connection.InvokeAsync<ActionResultDto>(
            nameof(IEnqueteHub.InspecterAsync),
            new InspectRequest(sessionId, "serveur_logs"),
            cts.Token);
        Assert.True(adReinspectResult.Success);

        var adS1Clue = await ReadNextForSessionAsync(agentDouble.Clues.Reader, c => c.SessionId, sessionId, cts.Token);
        var mjS1Clue = await ReadNextForSessionAsync(mj.Clues.Reader, c => c.SessionId, sessionId, cts.Token);
        Assert.Equal("clue_canal_exfiltration", adS1Clue.ClueId);
        Assert.Equal("clue_canal_exfiltration", mjS1Clue.ClueId);
        await DrainPublicEventsAsync(sessionId, "Inspection", cts.Token, mj, enqueteur, analyste, agentDouble);

        await Task.Delay(NegativeWaitDelay, cts.Token);
        AssertAllChannelsEmpty(mj, enqueteur, analyste, agentDouble);
        AssertAllChannelsEmpty(s2Mj, s2Enqueteur, s2Analyste, s2AgentDouble);

        // Réciproquement : action dans S2 -> aucune fuite sur S1
        var s2AnaInspectResult = await s2Analyste.Connection.InvokeAsync<ActionResultDto>(
            nameof(IEnqueteHub.InspecterAsync),
            new InspectRequest(sessionId2, "serveur_logs"),
            cts.Token);
        Assert.True(s2AnaInspectResult.Success);

        var s2AnaClue = await ReadNextForSessionAsync(s2Analyste.Clues.Reader, c => c.SessionId, sessionId2, cts.Token);
        var s2MjClue = await ReadNextForSessionAsync(s2Mj.Clues.Reader, c => c.SessionId, sessionId2, cts.Token);
        Assert.Equal("clue_logs_ssh", s2AnaClue.ClueId);
        Assert.Equal("clue_logs_ssh", s2MjClue.ClueId);
        await DrainPublicEventsAsync(sessionId2, "Inspection", cts.Token, s2Mj, s2Enqueteur, s2Analyste, s2AgentDouble);

        await Task.Delay(NegativeWaitDelay, cts.Token);
        AssertAllChannelsEmpty(mj, enqueteur, analyste, agentDouble);
        AssertAllChannelsEmpty(s2Mj, s2Enqueteur, s2Analyste, s2AgentDouble);

        // =====================================================================
        // 6. Résolution & Débriefing final
        // =====================================================================
        var finalAccusationResult = await enqueteur.Connection.InvokeAsync<ActionResultDto>(
            nameof(IEnqueteHub.AccuserAsync),
            new AccuseRequest(sessionId, "suspect_delacroix"),
            cts.Token);
        Assert.True(finalAccusationResult.Success);

        await DrainPublicEventsAsync(sessionId, "Accusation", cts.Token, mj, enqueteur, analyste, agentDouble);

        foreach (var s1Client in new[] { mj, enqueteur, analyste, agentDouble })
        {
            var phaseChanged = await ReadNextForSessionAsync(
                s1Client.PhaseChanges.Reader,
                p => p.SessionId,
                sessionId,
                cts.Token);
            Assert.Equal(GamePhase.Terminee, phaseChanged.NewPhase);

            var debriefing = await ReadNextForSessionAsync(
                s1Client.Debriefings.Reader,
                d => d.SessionId,
                sessionId,
                cts.Token);
            Assert.Equal(GameOutcome.VictoireEnqueteurs, debriefing.Outcome);
            Assert.Equal(4, debriefing.Players.Count);

            AssertContainsReveal(debriefing.Players, mj.UserId, GameRole.MaitreDuJeu, HabilitationLevel.TopSecret);
            AssertContainsReveal(debriefing.Players, enqueteur.UserId, GameRole.Enqueteur, HabilitationLevel.Confidentiel);
            AssertContainsReveal(debriefing.Players, analyste.UserId, GameRole.Analyste, HabilitationLevel.Secret);
            AssertContainsReveal(debriefing.Players, agentDouble.UserId, GameRole.AgentDouble, HabilitationLevel.Secret);
        }

        await Task.Delay(NegativeWaitDelay, cts.Token);
        AssertAllChannelsEmpty(mj, enqueteur, analyste, agentDouble);
        AssertAllChannelsEmpty(s2Mj, s2Enqueteur, s2Analyste, s2AgentDouble);
    }

    private TestSignalRClient CreateClient(string userId, string userName, string role, string habilitation)
    {
        var token = TestJwtTokenFactory.CreateValidToken(
            subject: userId,
            preferredUsername: userName,
            roles: [role],
            habilitation: habilitation);

        return new TestSignalRClient(userId, _factory.CreateHubConnection(token));
    }

    private void TransitionSessionToEnquete(string sessionId)
    {
        var sessionStore = _factory.Services.GetRequiredService<IGameSessionStore>();
        var found = sessionStore.TryUpdate(
            sessionId,
            state =>
            {
                state.Phase = GamePhase.Enquete;
                state.RemainingSeconds = 600;
                return true;
            },
            out var updated);

        Assert.True(found && updated);
    }

    private static Task<GameSnapshotDto> RequestSnapshotAsync(
        TestSignalRClient client,
        string sessionId,
        CancellationToken cancellationToken) =>
        client.Connection.InvokeAsync<GameSnapshotDto>(
            nameof(IEnqueteHub.RequestSnapshotAsync),
            sessionId,
            cancellationToken);

    private static void AssertLobbyWithoutRoleOrHabilitationLeak(
        SessionLobbyStateDto lobby,
        string expectedMjUserId)
    {
        var playerPropertyNames = typeof(PlayerPublicDto)
            .GetProperties()
            .Select(static p => p.Name)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            ["DisplayName", "IsConnected", "IsGameMaster", "UserId"],
            playerPropertyNames);

        Assert.Equal(4, lobby.Players.Count);
        Assert.Single(lobby.Players, p => p.IsGameMaster && p.UserId == expectedMjUserId);
        Assert.Equal(3, lobby.Players.Count(p => !p.IsGameMaster));
    }

    private static void AssertContainsReveal(
        IReadOnlyList<PlayerRevealDto> players,
        string userId,
        GameRole expectedRole,
        HabilitationLevel expectedHabilitation)
    {
        var reveal = Assert.Single(players, p => p.UserId == userId);
        Assert.Equal(expectedRole, reveal.Role);
        Assert.Equal(expectedHabilitation, reveal.Habilitation);
    }

    private static async Task<T> ReadNextForSessionAsync<T>(
        ChannelReader<T> reader,
        Func<T, string> getSessionId,
        string expectedSessionId,
        CancellationToken cancellationToken,
        Func<T, bool>? predicate = null)
    {
        while (true)
        {
            var item = await reader.ReadAsync(cancellationToken).AsTask().WaitAsync(cancellationToken);
            Assert.Equal(expectedSessionId, getSessionId(item));

            if (predicate is null || predicate(item))
            {
                return item;
            }
        }
    }

    private static async Task DrainPublicEventsAsync(
        string sessionId,
        string expectedCategory,
        CancellationToken cancellationToken,
        params TestSignalRClient[] clients)
    {
        foreach (var client in clients)
        {
            var evt = await ReadNextForSessionAsync(
                client.Events.Reader,
                e => e.SessionId,
                sessionId,
                cancellationToken);
            Assert.Equal(expectedCategory, evt.Category);
        }
    }

    private static void AssertNoUnreadCluesOrEvents(params TestSignalRClient[] clients)
    {
        foreach (var client in clients)
        {
            Assert.False(
                client.Clues.Reader.TryRead(out var unexpectedClue),
                $"Client '{client.UserId}' ne devait pas recevoir l'indice '{unexpectedClue?.ClueId}' (session '{unexpectedClue?.SessionId}').");
            Assert.False(
                client.Events.Reader.TryRead(out var unexpectedEvent),
                $"Client '{client.UserId}' ne devait pas recevoir l'événement '{unexpectedEvent?.Category}' : '{unexpectedEvent?.Message}'.");
        }
    }

    private static void AssertAllChannelsEmpty(params TestSignalRClient[] clients)
    {
        foreach (var client in clients)
        {
            Assert.False(
                client.LobbyStates.Reader.TryRead(out var lobby),
                $"Client '{client.UserId}' ne devait pas recevoir ReceiveLobbyState (session '{lobby?.SessionId}').");
            Assert.False(
                client.PhaseChanges.Reader.TryRead(out var phase),
                $"Client '{client.UserId}' ne devait pas recevoir ReceivePhaseChanged (session '{phase.SessionId}', phase '{phase.NewPhase}').");
            Assert.False(
                client.Clues.Reader.TryRead(out var clue),
                $"Client '{client.UserId}' ne devait pas recevoir ReceiveClue ('{clue?.ClueId}', session '{clue?.SessionId}').");
            Assert.False(
                client.Events.Reader.TryRead(out var evt),
                $"Client '{client.UserId}' ne devait pas recevoir ReceiveEvent ('{evt?.Category}', session '{evt?.SessionId}').");
            Assert.False(
                client.TimerTicks.Reader.TryRead(out var tick),
                $"Client '{client.UserId}' ne devait pas recevoir ReceiveTimerTick (session '{tick?.SessionId}').");
            Assert.False(
                client.Snapshots.Reader.TryRead(out var snapshot),
                $"Client '{client.UserId}' ne devait pas recevoir ReceiveSnapshot (session '{snapshot?.SessionId}').");
            Assert.False(
                client.Debriefings.Reader.TryRead(out var debriefing),
                $"Client '{client.UserId}' ne devait pas recevoir ReceiveDebriefing (session '{debriefing?.SessionId}').");
            Assert.False(
                client.SessionErrors.Reader.TryRead(out var err),
                $"Client '{client.UserId}' ne devait pas recevoir ReceiveSessionError ('{err.Message}', session '{err.SessionId}').");
        }
    }

    private sealed class TestSignalRClient : IAsyncDisposable
    {
        private readonly IDisposable[] _subscriptions;

        public TestSignalRClient(string userId, HubConnection connection)
        {
            UserId = userId;
            Connection = connection;

            _subscriptions =
            [
                connection.On<SessionLobbyStateDto>(
                    nameof(IEnqueteClient.ReceiveLobbyState),
                    dto => LobbyStates.Writer.TryWrite(dto)),
                connection.On<string, GamePhase>(
                    nameof(IEnqueteClient.ReceivePhaseChanged),
                    (sessionId, newPhase) => PhaseChanges.Writer.TryWrite((sessionId, newPhase))),
                connection.On<ClueDto>(
                    nameof(IEnqueteClient.ReceiveClue),
                    clue => Clues.Writer.TryWrite(clue)),
                connection.On<GameEventDto>(
                    nameof(IEnqueteClient.ReceiveEvent),
                    evt => Events.Writer.TryWrite(evt)),
                connection.On<TimerTickDto>(
                    nameof(IEnqueteClient.ReceiveTimerTick),
                    tick => TimerTicks.Writer.TryWrite(tick)),
                connection.On<GameSnapshotDto>(
                    nameof(IEnqueteClient.ReceiveSnapshot),
                    snapshot => Snapshots.Writer.TryWrite(snapshot)),
                connection.On<DebriefingDto>(
                    nameof(IEnqueteClient.ReceiveDebriefing),
                    debriefing => Debriefings.Writer.TryWrite(debriefing)),
                connection.On<string, string>(
                    nameof(IEnqueteClient.ReceiveSessionError),
                    (sessionId, message) => SessionErrors.Writer.TryWrite((sessionId, message)))
            ];
        }

        public string UserId { get; }

        public HubConnection Connection { get; }

        public Channel<SessionLobbyStateDto> LobbyStates { get; } = Channel.CreateUnbounded<SessionLobbyStateDto>();

        public Channel<(string SessionId, GamePhase NewPhase)> PhaseChanges { get; } =
            Channel.CreateUnbounded<(string SessionId, GamePhase NewPhase)>();

        public Channel<ClueDto> Clues { get; } = Channel.CreateUnbounded<ClueDto>();

        public Channel<GameEventDto> Events { get; } = Channel.CreateUnbounded<GameEventDto>();

        public Channel<TimerTickDto> TimerTicks { get; } = Channel.CreateUnbounded<TimerTickDto>();

        public Channel<GameSnapshotDto> Snapshots { get; } = Channel.CreateUnbounded<GameSnapshotDto>();

        public Channel<DebriefingDto> Debriefings { get; } = Channel.CreateUnbounded<DebriefingDto>();

        public Channel<(string SessionId, string Message)> SessionErrors { get; } =
            Channel.CreateUnbounded<(string SessionId, string Message)>();

        public Task StartAsync(CancellationToken cancellationToken) =>
            Connection.StartAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            foreach (var subscription in _subscriptions)
            {
                subscription.Dispose();
            }

            await Connection.DisposeAsync();
        }
    }
}
