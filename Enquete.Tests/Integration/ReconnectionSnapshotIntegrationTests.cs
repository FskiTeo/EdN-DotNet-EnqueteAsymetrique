using System.Threading.Channels;
using Enquete.Server.Game;
using Enquete.Server.Sessions;
using Enquete.Shared.Constants;
using Enquete.Shared.Contracts;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Enquete.Tests.Integration;

public sealed class ReconnectionSnapshotIntegrationTests(EnqueteWebApplicationFactory factory)
    : IClassFixture<EnqueteWebApplicationFactory>
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private readonly EnqueteWebApplicationFactory _factory = factory;

    [Fact]
    public async Task Reconnect_InActiveEnqueteAndAfterTerminee_AutomaticallyRejoinsGroupsAndSendsFilteredSnapshot()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        const string mjId = "reconn-mj-1";
        const string enqId = "reconn-enq-1";
        const string anaId = "reconn-ana-1";
        const string adId = "reconn-ad-1";

        var tokenMj = TestJwtTokenFactory.CreateValidToken(
            subject: mjId,
            preferredUsername: "mj.reconn",
            roles: [EnqueteRoles.MaitreDuJeu],
            habilitation: "3");

        var tokenEnq = TestJwtTokenFactory.CreateValidToken(
            subject: enqId,
            preferredUsername: "enq.reconn",
            roles: [EnqueteRoles.Enqueteur],
            habilitation: "1");

        var tokenAna = TestJwtTokenFactory.CreateValidToken(
            subject: anaId,
            preferredUsername: "ana.reconn",
            roles: [EnqueteRoles.Analyste],
            habilitation: "2");

        var tokenAd = TestJwtTokenFactory.CreateValidToken(
            subject: adId,
            preferredUsername: "ad.reconn",
            roles: [EnqueteRoles.AgentDouble],
            habilitation: "2");

        await using var connMj = _factory.CreateHubConnection(tokenMj);
        var connEnq1 = _factory.CreateHubConnection(tokenEnq);
        await using var connAna = _factory.CreateHubConnection(tokenAna);
        var connAd1 = _factory.CreateHubConnection(tokenAd);

        var mjSnapshots = Channel.CreateUnbounded<GameSnapshotDto>();
        var anaSnapshots = Channel.CreateUnbounded<GameSnapshotDto>();
        var enqInitialSnapshots = Channel.CreateUnbounded<GameSnapshotDto>();
        var adInitialSnapshots = Channel.CreateUnbounded<GameSnapshotDto>();

        using var subMjSnap = connMj.On<GameSnapshotDto>(
            nameof(IEnqueteClient.ReceiveSnapshot),
            snapshot => mjSnapshots.Writer.TryWrite(snapshot));
        using var subAnaSnap = connAna.On<GameSnapshotDto>(
            nameof(IEnqueteClient.ReceiveSnapshot),
            snapshot => anaSnapshots.Writer.TryWrite(snapshot));
        using var subEnqSnap = connEnq1.On<GameSnapshotDto>(
            nameof(IEnqueteClient.ReceiveSnapshot),
            snapshot => enqInitialSnapshots.Writer.TryWrite(snapshot));
        using var subAdSnap = connAd1.On<GameSnapshotDto>(
            nameof(IEnqueteClient.ReceiveSnapshot),
            snapshot => adInitialSnapshots.Writer.TryWrite(snapshot));

        try
        {
            await Task.WhenAll(
                connMj.StartAsync(cts.Token),
                connEnq1.StartAsync(cts.Token),
                connAna.StartAsync(cts.Token),
                connAd1.StartAsync(cts.Token));

            var lobby = await connMj.InvokeAsync<SessionLobbyStateDto>(
                nameof(IEnqueteHub.CreateSessionAsync),
                new CreateSessionRequest("operation-verre-brise"),
                cts.Token);

            var sessionId = lobby.SessionId;

            await connEnq1.InvokeAsync<SessionLobbyStateDto>(nameof(IEnqueteHub.JoinSessionAsync), sessionId, cts.Token);
            await connAna.InvokeAsync<SessionLobbyStateDto>(nameof(IEnqueteHub.JoinSessionAsync), sessionId, cts.Token);
            await connAd1.InvokeAsync<SessionLobbyStateDto>(nameof(IEnqueteHub.JoinSessionAsync), sessionId, cts.Token);

            await connMj.InvokeAsync(nameof(IEnqueteHub.StartSessionAsync), sessionId, cts.Token);

            // Lecture des snapshots initiaux de Briefing
            await ReadSnapshotAsync(mjSnapshots, cts.Token);
            await ReadSnapshotAsync(anaSnapshots, cts.Token);
            await ReadSnapshotAsync(enqInitialSnapshots, cts.Token);
            await ReadSnapshotAsync(adInitialSnapshots, cts.Token);

            var engine = _factory.Services.GetRequiredService<IGameEngine>();
            var store = _factory.Services.GetRequiredService<IGameSessionStore>();

            // Passage de Briefing (90s) vers Enquete (600s)
            for (var i = 0; i < 90; i++)
            {
                await engine.TickActiveSessionsAsync(cts.Token);
            }

            // Lecture des snapshots de transition vers Enquete
            await ReadSnapshotAsync(mjSnapshots, cts.Token);
            await ReadSnapshotAsync(anaSnapshots, cts.Token);
            await ReadSnapshotAsync(enqInitialSnapshots, cts.Token);
            await ReadSnapshotAsync(adInitialSnapshots, cts.Token);

            // Actions en phase Enquete
            var anaInspect = await connAna.InvokeAsync<ActionResultDto>(
                nameof(IEnqueteHub.InspecterAsync),
                new InspectRequest(sessionId, "serveur_logs"),
                cts.Token);
            Assert.True(anaInspect.Success);

            var adSabotage = await connAd1.InvokeAsync<ActionResultDto>(
                nameof(IEnqueteHub.SaboterAsync),
                new SabotageRequest(sessionId, "coffre_direction"),
                cts.Token);
            Assert.True(adSabotage.Success);

            var enqInspect = await connEnq1.InvokeAsync<ActionResultDto>(
                nameof(IEnqueteHub.InspecterAsync),
                new InspectRequest(sessionId, "atelier_prototypes"),
                cts.Token);
            Assert.True(enqInspect.Success);

            var transmit = await connAna.InvokeAsync<ActionResultDto>(
                nameof(IEnqueteHub.TransmettreIndiceAsync),
                new TransmitClueRequest(sessionId, "clue_logs_ssh", enqId),
                cts.Token);
            Assert.True(transmit.Success);

            // Quelques ticks avant déconnexion (600 -> 595)
            for (var i = 0; i < 5; i++)
            {
                await engine.TickActiveSessionsAsync(cts.Token);
            }

            // Déconnexion de l'enquêteur et de l'agent double
            await connEnq1.DisposeAsync();
            await connAd1.DisposeAsync();

            await WaitUntilDisconnectedAsync(store, sessionId, enqId, cts.Token);
            await WaitUntilDisconnectedAsync(store, sessionId, adId, cts.Token);

            // Ticks pendant la déconnexion (595 -> 480, déclenche evt_coupure_courant à 120s écoulées)
            for (var i = 0; i < 115; i++)
            {
                await engine.TickActiveSessionsAsync(cts.Token);
            }

            // Drain des canaux MJ / Analyste avant reconnexion des joueurs déconnectés
            while (mjSnapshots.Reader.TryRead(out _)) { }
            while (anaSnapshots.Reader.TryRead(out _)) { }

            // Reconnexion avec de NOUVELLES HubConnection (même JWT sub, nouveau ConnectionId),
            // SANS appeler JoinSessionAsync ni RequestSnapshotAsync.
            await using var connEnq2 = _factory.CreateHubConnection(tokenEnq);
            await using var connAd2 = _factory.CreateHubConnection(tokenAd);

            var enqReconnectSnapshots = Channel.CreateUnbounded<GameSnapshotDto>();
            var enqTimerTicks = Channel.CreateUnbounded<TimerTickDto>();
            var adReconnectSnapshots = Channel.CreateUnbounded<GameSnapshotDto>();

            using var subEnqReconnSnap = connEnq2.On<GameSnapshotDto>(
                nameof(IEnqueteClient.ReceiveSnapshot),
                snapshot => enqReconnectSnapshots.Writer.TryWrite(snapshot));
            using var subEnqReconnTick = connEnq2.On<TimerTickDto>(
                nameof(IEnqueteClient.ReceiveTimerTick),
                tick => enqTimerTicks.Writer.TryWrite(tick));
            using var subAdReconnSnap = connAd2.On<GameSnapshotDto>(
                nameof(IEnqueteClient.ReceiveSnapshot),
                snapshot => adReconnectSnapshots.Writer.TryWrite(snapshot));

            await connEnq2.StartAsync(cts.Token);
            await connAd2.StartAsync(cts.Token);

            // 1. Snapshot automatique de l'enquêteur
            var enqSnap = await ReadSnapshotAsync(enqReconnectSnapshots, cts.Token);
            Assert.Equal(sessionId, enqSnap.SessionId);
            Assert.Equal(GamePhase.Enquete, enqSnap.Phase);
            Assert.Equal(480, enqSnap.RemainingSeconds);
            Assert.Equal(GameRole.Enqueteur, enqSnap.Self.Role);
            Assert.Equal(HabilitationLevel.Confidentiel, enqSnap.Self.Habilitation);
            Assert.Null(enqSnap.Debriefing);

            Assert.Contains(enqSnap.VisibleClues, c => c.ClueId == "clue_badge_nocturne");
            Assert.Contains(enqSnap.VisibleClues, c => c.ClueId == "clue_prototype_fissure");
            Assert.Contains(enqSnap.VisibleClues, c => c.ClueId == "clue_logs_ssh" && c.SharedByUserId == anaId);
            Assert.Contains(enqSnap.VisibleClues, c => c.ClueId == "clue_alerte_intrusion");

            Assert.DoesNotContain(enqSnap.VisibleClues, c => c.ClueId == "clue_dossier_mj");
            Assert.DoesNotContain(enqSnap.VisibleClues, c => c.ClueId == "clue_canal_exfiltration");
            Assert.DoesNotContain(enqSnap.VisibleClues, c => c.ClueId == "clue_audit_financier");
            Assert.DoesNotContain(enqSnap.RecentEvents, e => e.Category == "Sabotage");

            Assert.Equal(4, enqSnap.Players.Count);
            Assert.True(Assert.Single(enqSnap.Players, p => p.UserId == mjId).IsGameMaster);
            Assert.All(enqSnap.Players.Where(p => p.UserId != mjId), p => Assert.False(p.IsGameMaster));
            Assert.True(Assert.Single(enqSnap.Players, p => p.UserId == enqId).IsConnected);

            // 2. Réinscription effective aux groupes de session : réception du TimerTick suivant
            await engine.TickActiveSessionsAsync(cts.Token);
            var nextTick = await enqTimerTicks.Reader.ReadAsync(cts.Token).AsTask().WaitAsync(DefaultTimeout, cts.Token);
            Assert.Equal(sessionId, nextTick.SessionId);
            Assert.Equal(GamePhase.Enquete, nextTick.Phase);
            Assert.Equal(479, nextTick.RemainingSeconds);

            // 3. Snapshot automatique de l'agent double
            var adSnap = await ReadSnapshotAsync(adReconnectSnapshots, cts.Token);
            Assert.Equal(sessionId, adSnap.SessionId);
            Assert.Equal(GamePhase.Enquete, adSnap.Phase);
            Assert.Equal(GameRole.AgentDouble, adSnap.Self.Role);
            Assert.Equal(HabilitationLevel.Secret, adSnap.Self.Habilitation);
            Assert.Null(adSnap.Debriefing);

            Assert.Contains(adSnap.RecentEvents, e => e.Category == "Sabotage");
            Assert.DoesNotContain(adSnap.VisibleClues, c => c.ClueId == "clue_dossier_mj");
            Assert.DoesNotContain(adSnap.VisibleClues, c => c.ClueId == "clue_logs_ssh");
            Assert.DoesNotContain(adSnap.VisibleClues, c => c.ClueId == "clue_alerte_intrusion");

            // 4. MJ et Analyste ne reçoivent aucun snapshot parasite destiné aux reconnectés
            await Task.Delay(TimeSpan.FromMilliseconds(150), cts.Token);
            Assert.False(
                mjSnapshots.Reader.TryRead(out var strayMjSnapshot),
                $"Le MJ ne devait pas recevoir de snapshot parasite (session '{strayMjSnapshot?.SessionId}').");
            Assert.False(
                anaSnapshots.Reader.TryRead(out var strayAnaSnapshot),
                $"L'analyste ne devait pas recevoir de snapshot parasite (session '{strayAnaSnapshot?.SessionId}').");

            // 5. Fin de partie via accusation fondée puis reconnexion en Terminee -> Debriefing inclus
            var accuseResult = await connEnq2.InvokeAsync<ActionResultDto>(
                nameof(IEnqueteHub.AccuserAsync),
                new AccuseRequest(sessionId, "suspect_delacroix"),
                cts.Token);
            Assert.True(accuseResult.Success);

            await connEnq2.DisposeAsync();
            await WaitUntilDisconnectedAsync(store, sessionId, enqId, cts.Token);

            await using var connEnq3 = _factory.CreateHubConnection(tokenEnq);
            var enqEndSnapshots = Channel.CreateUnbounded<GameSnapshotDto>();
            using var subEnqEndSnap = connEnq3.On<GameSnapshotDto>(
                nameof(IEnqueteClient.ReceiveSnapshot),
                snapshot => enqEndSnapshots.Writer.TryWrite(snapshot));

            await connEnq3.StartAsync(cts.Token);

            var endSnap = await ReadSnapshotAsync(enqEndSnapshots, cts.Token);
            Assert.Equal(sessionId, endSnap.SessionId);
            Assert.Equal(GamePhase.Terminee, endSnap.Phase);
            Assert.Equal(GameOutcome.VictoireEnqueteurs, endSnap.Outcome);
            Assert.NotNull(endSnap.Debriefing);
            Assert.Equal(GameOutcome.VictoireEnqueteurs, endSnap.Debriefing.Outcome);
            Assert.Equal(4, endSnap.Debriefing.Players.Count);
        }
        finally
        {
            await connEnq1.DisposeAsync();
            await connAd1.DisposeAsync();
        }
    }

    private static async Task<GameSnapshotDto> ReadSnapshotAsync(
        Channel<GameSnapshotDto> channel,
        CancellationToken cancellationToken) =>
        await channel.Reader.ReadAsync(cancellationToken).AsTask().WaitAsync(DefaultTimeout, cancellationToken);

    private static async Task WaitUntilDisconnectedAsync(
        IGameSessionStore store,
        string sessionId,
        string userId,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.Add(DefaultTimeout);
        while (DateTime.UtcNow < deadline)
        {
            if (store.TryRead(sessionId, s => s.Players.TryGetValue(userId, out var p) && !p.IsConnected, out var isDisconnected)
                && isDisconnected)
            {
                return;
            }

            await Task.Delay(25, cancellationToken);
        }

        throw new TimeoutException($"Le joueur '{userId}' n'a pas été marqué déconnecté dans le délai imparti.");
    }
}
