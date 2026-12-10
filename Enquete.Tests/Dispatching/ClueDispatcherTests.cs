using Enquete.Server.Dispatching;
using Enquete.Server.Hubs;
using Enquete.Server.Scenarios;
using Enquete.Server.Sessions;
using Enquete.Shared.Constants;
using Enquete.Shared.Contracts;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;
using Enquete.Tests.Integration;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace Enquete.Tests.Dispatching;

public sealed class ClueDispatcherTests
{
    private static readonly DateTimeOffset FixedUtcNow = new(2026, 12, 13, 17, 30, 0, TimeSpan.Zero);

    [Fact]
    public void FakeHubClients_ForbiddenBroadcastTargets_ThrowInvalidOperationException()
    {
        var hubContext = new FakeHubContext();
        var callerClients = (IHubCallerClients<IEnqueteClient>)hubContext.Clients;

        Assert.Throws<InvalidOperationException>(() => _ = hubContext.Clients.All);
        Assert.Throws<InvalidOperationException>(() => _ = callerClients.Others);
        Assert.Throws<InvalidOperationException>(() => hubContext.Clients.AllExcept(["conn-1"]));
    }

    [Fact]
    public async Task DispatchClueAsync_PublicWithoutAllowedUsers_BroadcastsToSessionGroupOnly()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);
        var players = CreateStandardRoster();
        var storedClue = CreateStoredClue(
            clueId: "clue-pub",
            confidentiality: ConfidentialityLevel.Public,
            requiredHabilitation: HabilitationLevel.Public);

        await dispatcher.DispatchClueAsync("sess-1", storedClue, players);

        var call = Assert.Single(hubContext.RecordedCalls);
        Assert.Equal(TargetScope.Group, call.Scope);
        Assert.Equal(EnqueteGroups.Session("sess-1"), call.Target);
        Assert.Equal(nameof(IEnqueteClient.ReceiveClue), call.MethodName);
        Assert.Same(storedClue.Clue, call.Payload);
    }

    [Fact]
    public async Task DispatchClueAsync_MaitreDuJeuWithoutAllowedUsers_BroadcastsToGameMasterGroupOnly()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);
        var players = CreateStandardRoster();
        var storedClue = CreateStoredClue(
            clueId: "clue-mj",
            confidentiality: ConfidentialityLevel.MaitreDuJeu,
            requiredHabilitation: HabilitationLevel.TopSecret);

        await dispatcher.DispatchClueAsync("sess-1", storedClue, players);

        var call = Assert.Single(hubContext.RecordedCalls);
        Assert.Equal(TargetScope.Group, call.Scope);
        Assert.Equal(EnqueteGroups.SessionRole("sess-1", GameRole.MaitreDuJeu), call.Target);
        Assert.Equal(nameof(IEnqueteClient.ReceiveClue), call.MethodName);
        Assert.Same(storedClue.Clue, call.Payload);
    }

    [Fact]
    public async Task DispatchClueAsync_SecretCampAgentDoubleHab2_SendsOnlyToEligibleAgentDoubleAndMaitreDuJeu()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);
        var players = CreateStandardRoster();
        var storedClue = CreateStoredClue(
            clueId: "clue-secret-camp",
            confidentiality: ConfidentialityLevel.SecretCamp,
            requiredHabilitation: HabilitationLevel.Secret,
            allowedRoles: [GameRole.AgentDouble]);

        await dispatcher.DispatchClueAsync("sess-1", storedClue, players);

        Assert.DoesNotContain(hubContext.RecordedCalls, c => c.Scope == TargetScope.Group);
        var recipients = hubContext.RecordedCalls.Select(c => c.Target).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(["ad-2", "ad-3", "mj-0"], recipients);
        Assert.All(hubContext.RecordedCalls, c =>
        {
            Assert.Equal(TargetScope.User, c.Scope);
            Assert.Equal(nameof(IEnqueteClient.ReceiveClue), c.MethodName);
            Assert.Same(storedClue.Clue, c.Payload);
        });
    }

    [Fact]
    public async Task DispatchClueAsync_ConfidentielHab2_SendsOnlyToPlayersWithSufficientHabilitationAndMaitreDuJeu()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);
        var players = CreateStandardRoster();
        var storedClue = CreateStoredClue(
            clueId: "clue-conf-2",
            confidentiality: ConfidentialityLevel.Confidentiel,
            requiredHabilitation: HabilitationLevel.Secret);

        await dispatcher.DispatchClueAsync("sess-1", storedClue, players);

        Assert.DoesNotContain(hubContext.RecordedCalls, c => c.Scope == TargetScope.Group);
        var recipients = hubContext.RecordedCalls.Select(c => c.Target).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(["ad-2", "ad-3", "ana-2", "enq-3", "mj-0"], recipients);
    }

    [Fact]
    public async Task DispatchClueAsync_RestreintWithRoleAndHabilitation_EnforcesIntersectionAndMaitreDuJeu()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);
        var players = CreateStandardRoster();
        var storedClue = CreateStoredClue(
            clueId: "clue-restreint",
            confidentiality: ConfidentialityLevel.Restreint,
            requiredHabilitation: HabilitationLevel.Secret,
            allowedRoles: [GameRole.Analyste]);

        await dispatcher.DispatchClueAsync("sess-1", storedClue, players);

        Assert.DoesNotContain(hubContext.RecordedCalls, c => c.Scope == TargetScope.Group);
        var recipients = hubContext.RecordedCalls.Select(c => c.Target).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(["ana-2", "mj-0"], recipients);
    }

    [Fact]
    public async Task DispatchClueAsync_SharedViaAllowedUserIds_SendsToTargetRecipientAndMaitreDuJeuOnly()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);
        var players = new[]
        {
            CreatePlayer("enq-0", "Alice", GameRole.Enqueteur, HabilitationLevel.Public),
            CreatePlayer("enq-1", "Bob", GameRole.Enqueteur, HabilitationLevel.Confidentiel),
            CreatePlayer("ana-1", "Chloé", GameRole.Analyste, HabilitationLevel.Confidentiel),
            CreatePlayer("mj-0", "MJ", GameRole.MaitreDuJeu, HabilitationLevel.Public)
        };
        var storedClue = CreateStoredClue(
            clueId: "clue-shared",
            confidentiality: ConfidentialityLevel.Confidentiel,
            requiredHabilitation: HabilitationLevel.TopSecret,
            allowedUserIds: ["enq-0"]);

        await dispatcher.DispatchClueAsync("sess-1", storedClue, players);

        Assert.DoesNotContain(hubContext.RecordedCalls, c => c.Scope == TargetScope.Group);
        var recipients = hubContext.RecordedCalls.Select(c => c.Target).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(["enq-0", "mj-0"], recipients);
    }

    [Fact]
    public async Task DispatchClueAsync_PublicOrMaitreDuJeuWithAllowedUserIds_RoutesIndividuallyViaUserTargets()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);
        var players = new[]
        {
            CreatePlayer("enq-0", "Alice", GameRole.Enqueteur, HabilitationLevel.Public),
            CreatePlayer("ana-1", "Chloé", GameRole.Analyste, HabilitationLevel.Confidentiel),
            CreatePlayer("mj-0", "MJ", GameRole.MaitreDuJeu, HabilitationLevel.Public)
        };
        var mjSharedClue = CreateStoredClue(
            clueId: "clue-mj-shared",
            confidentiality: ConfidentialityLevel.MaitreDuJeu,
            requiredHabilitation: HabilitationLevel.TopSecret,
            allowedUserIds: ["enq-0"]);

        await dispatcher.DispatchClueAsync("sess-1", mjSharedClue, players);

        Assert.DoesNotContain(hubContext.RecordedCalls, c => c.Scope == TargetScope.Group);
        var recipients = hubContext.RecordedCalls.Select(c => c.Target).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(["enq-0", "mj-0"], recipients);
    }

    [Fact]
    public async Task DispatchClueAsync_DuplicatePlayersInCollection_DeduplicatesUserDispatches()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);
        var enq = CreatePlayer("enq-2", "Alice", GameRole.Enqueteur, HabilitationLevel.Secret);
        var mj = CreatePlayer("mj-0", "MJ", GameRole.MaitreDuJeu, HabilitationLevel.Public);
        var storedClue = CreateStoredClue(
            clueId: "clue-dedup",
            confidentiality: ConfidentialityLevel.Confidentiel,
            requiredHabilitation: HabilitationLevel.Secret);

        await dispatcher.DispatchClueAsync("sess-1", storedClue, [enq, enq, mj]);

        var recipients = hubContext.RecordedCalls.Select(c => c.Target).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(["enq-2", "mj-0"], recipients);
    }

    [Fact]
    public async Task DispatchEventAsync_PublicAndMaitreDuJeu_RouteToExpectedSessionGroups()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);
        var players = CreateStandardRoster();

        var publicEvent = CreateStoredEvent(
            eventId: "evt-pub",
            confidentiality: ConfidentialityLevel.Public,
            requiredHabilitation: HabilitationLevel.Public);
        var mjEvent = CreateStoredEvent(
            eventId: "evt-mj",
            confidentiality: ConfidentialityLevel.MaitreDuJeu,
            requiredHabilitation: HabilitationLevel.TopSecret);

        await dispatcher.DispatchEventAsync("sess-1", publicEvent, players);
        await dispatcher.DispatchEventAsync("sess-1", mjEvent, players);

        Assert.Equal(2, hubContext.RecordedCalls.Count);

        var pubCall = hubContext.RecordedCalls[0];
        Assert.Equal(TargetScope.Group, pubCall.Scope);
        Assert.Equal(EnqueteGroups.Session("sess-1"), pubCall.Target);
        Assert.Equal(nameof(IEnqueteClient.ReceiveEvent), pubCall.MethodName);
        Assert.Same(publicEvent.Event, pubCall.Payload);

        var mjCall = hubContext.RecordedCalls[1];
        Assert.Equal(TargetScope.Group, mjCall.Scope);
        Assert.Equal(EnqueteGroups.SessionRole("sess-1", GameRole.MaitreDuJeu), mjCall.Target);
        Assert.Equal(nameof(IEnqueteClient.ReceiveEvent), mjCall.MethodName);
        Assert.Same(mjEvent.Event, mjCall.Payload);
    }

    [Fact]
    public async Task DispatchEventAsync_SecretCampAndConfidentiel_RouteStrictlyToAuthorizedUsers()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);
        var players = CreateStandardRoster();

        var secretCampEvent = CreateStoredEvent(
            eventId: "evt-secret-camp",
            confidentiality: ConfidentialityLevel.SecretCamp,
            requiredHabilitation: HabilitationLevel.Secret,
            allowedRoles: [GameRole.AgentDouble]);

        await dispatcher.DispatchEventAsync("sess-1", secretCampEvent, players);

        Assert.DoesNotContain(hubContext.RecordedCalls, c => c.Scope == TargetScope.Group);
        Assert.Equal(
            ["ad-2", "ad-3", "mj-0"],
            hubContext.RecordedCalls.Select(c => c.Target).OrderBy(x => x, StringComparer.Ordinal).ToArray());

        hubContext.RecordedCalls.Clear();

        var confidentielEvent = CreateStoredEvent(
            eventId: "evt-conf-2",
            confidentiality: ConfidentialityLevel.Confidentiel,
            requiredHabilitation: HabilitationLevel.Secret);

        await dispatcher.DispatchEventAsync("sess-1", confidentielEvent, players);

        Assert.DoesNotContain(hubContext.RecordedCalls, c => c.Scope == TargetScope.Group);
        Assert.Equal(
            ["ad-2", "ad-3", "ana-2", "enq-3", "mj-0"],
            hubContext.RecordedCalls.Select(c => c.Target).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task SendMethods_SendStrictlyToTargetUser()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);

        var clue = CreateStoredClue("c-1", ConfidentialityLevel.Confidentiel, HabilitationLevel.Secret).Clue;
        var gameEvent = CreateStoredEvent("e-1", ConfidentialityLevel.Confidentiel, HabilitationLevel.Secret).Event;
        var snapshot = new GameSnapshotDto(
            "sess-1",
            "scen-1",
            GamePhase.Enquete,
            600,
            new PlayerProfileDto("user-42", "Alice", GameRole.Enqueteur, HabilitationLevel.Secret, [ActionType.Inspecter]),
            [new PlayerPublicDto("user-42", "Alice", true, false)],
            [clue],
            [gameEvent],
            [],
            [],
            GameOutcome.EnCours,
            "Opération Verre Brisé");

        await dispatcher.SendClueToUserAsync("user-42", clue);
        await dispatcher.SendEventToUserAsync("user-42", gameEvent);
        await dispatcher.SendSnapshotToUserAsync("user-42", snapshot);
        await dispatcher.SendSessionErrorToUserAsync("user-42", "sess-1", "Action refusée.");

        Assert.Equal(4, hubContext.RecordedCalls.Count);
        Assert.All(hubContext.RecordedCalls, call =>
        {
            Assert.Equal(TargetScope.User, call.Scope);
            Assert.Equal("user-42", call.Target);
        });

        Assert.Equal(nameof(IEnqueteClient.ReceiveClue), hubContext.RecordedCalls[0].MethodName);
        Assert.Same(clue, hubContext.RecordedCalls[0].Payload);

        Assert.Equal(nameof(IEnqueteClient.ReceiveEvent), hubContext.RecordedCalls[1].MethodName);
        Assert.Same(gameEvent, hubContext.RecordedCalls[1].Payload);

        Assert.Equal(nameof(IEnqueteClient.ReceiveSnapshot), hubContext.RecordedCalls[2].MethodName);
        Assert.Same(snapshot, hubContext.RecordedCalls[2].Payload);

        Assert.Equal(nameof(IEnqueteClient.ReceiveSessionError), hubContext.RecordedCalls[3].MethodName);
        Assert.Equal(("sess-1", "Action refusée."), hubContext.RecordedCalls[3].Payload);
    }

    [Fact]
    public async Task BroadcastMethods_BroadcastStrictlyToSessionGroup()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);

        var lobbyState = new SessionLobbyStateDto(
            "sess-1",
            "scen-1",
            GamePhase.Lobby,
            [new PlayerPublicDto("user-1", "Alice", true, false)],
            CanStart: false,
            HostUserId: "user-1",
            ScenarioTitle: "Opération Verre Brisé");
        var timerTick = new TimerTickDto("sess-1", GamePhase.Enquete, 420, FixedUtcNow);
        var debriefing = new DebriefingDto(
            "sess-1",
            "scen-1",
            GameOutcome.VictoireEnqueteurs,
            "Le coupable a été démasqué.",
            [new PlayerRevealDto("user-1", "Alice", GameRole.Enqueteur, HabilitationLevel.Secret)],
            [],
            [],
            FixedUtcNow,
            "Opération Verre Brisé");

        await dispatcher.BroadcastLobbyStateAsync("sess-1", lobbyState);
        await dispatcher.BroadcastPhaseChangedAsync("sess-1", GamePhase.Enquete);
        await dispatcher.BroadcastTimerTickAsync(timerTick);
        await dispatcher.BroadcastDebriefingAsync(debriefing);

        var expectedGroup = EnqueteGroups.Session("sess-1");
        Assert.Equal(4, hubContext.RecordedCalls.Count);
        Assert.All(hubContext.RecordedCalls, call =>
        {
            Assert.Equal(TargetScope.Group, call.Scope);
            Assert.Equal(expectedGroup, call.Target);
        });

        Assert.Equal(nameof(IEnqueteClient.ReceiveLobbyState), hubContext.RecordedCalls[0].MethodName);
        Assert.Same(lobbyState, hubContext.RecordedCalls[0].Payload);

        Assert.Equal(nameof(IEnqueteClient.ReceivePhaseChanged), hubContext.RecordedCalls[1].MethodName);
        Assert.Equal(("sess-1", GamePhase.Enquete), hubContext.RecordedCalls[1].Payload);

        Assert.Equal(nameof(IEnqueteClient.ReceiveTimerTick), hubContext.RecordedCalls[2].MethodName);
        Assert.Same(timerTick, hubContext.RecordedCalls[2].Payload);

        Assert.Equal(nameof(IEnqueteClient.ReceiveDebriefing), hubContext.RecordedCalls[3].MethodName);
        Assert.Same(debriefing, hubContext.RecordedCalls[3].Payload);
    }

    [Fact]
    public async Task ArgumentValidation_InvalidInputsOrCancellation_ThrowsExpectedExceptions()
    {
        var hubContext = new FakeHubContext();
        var dispatcher = new ClueDispatcher(hubContext);
        var clue = CreateStoredClue("c-1", ConfidentialityLevel.Public, HabilitationLevel.Public);
        var evt = CreateStoredEvent("e-1", ConfidentialityLevel.Public, HabilitationLevel.Public);
        var players = CreateStandardRoster();

        Assert.Throws<ArgumentNullException>(() => new ClueDispatcher(null!));

        await Assert.ThrowsAsync<ArgumentException>(() => dispatcher.DispatchClueAsync(" ", clue, players));
        await Assert.ThrowsAsync<ArgumentNullException>(() => dispatcher.DispatchClueAsync("sess-1", null!, players));
        await Assert.ThrowsAsync<ArgumentNullException>(() => dispatcher.DispatchClueAsync("sess-1", clue, null!));

        await Assert.ThrowsAsync<ArgumentException>(() => dispatcher.DispatchEventAsync("", evt, players));
        await Assert.ThrowsAsync<ArgumentNullException>(() => dispatcher.DispatchEventAsync("sess-1", null!, players));
        await Assert.ThrowsAsync<ArgumentNullException>(() => dispatcher.DispatchEventAsync("sess-1", evt, null!));

        await Assert.ThrowsAsync<ArgumentException>(() => dispatcher.SendClueToUserAsync(" ", clue.Clue));
        await Assert.ThrowsAsync<ArgumentNullException>(() => dispatcher.SendClueToUserAsync("user-1", null!));
        await Assert.ThrowsAsync<ArgumentException>(() => dispatcher.SendSessionErrorToUserAsync("user-1", " ", "err"));
        await Assert.ThrowsAsync<ArgumentException>(() => dispatcher.SendSessionErrorToUserAsync("user-1", "sess-1", " "));

        await Assert.ThrowsAsync<ArgumentNullException>(() => dispatcher.BroadcastTimerTickAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            dispatcher.BroadcastTimerTickAsync(new TimerTickDto(" ", GamePhase.Enquete, 10, FixedUtcNow)));

        await Assert.ThrowsAsync<ArgumentNullException>(() => dispatcher.BroadcastDebriefingAsync(null!));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            dispatcher.DispatchClueAsync("sess-1", clue, players, cts.Token));
    }

    [Fact]
    public void DependencyInjection_AddClueDispatcherAndProgram_ResolveSingletonsCorrectly()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHubContext<EnqueteHub, IEnqueteClient>>(new FakeHubContext());
        services.AddClueDispatcher();

        using var provider = services.BuildServiceProvider();
        var first = provider.GetRequiredService<IClueDispatcher>();
        var second = provider.GetRequiredService<IClueDispatcher>();

        Assert.IsType<ClueDispatcher>(first);
        Assert.Same(first, second);

        using var factory = new EnqueteWebApplicationFactory();
        var store1 = factory.Services.GetRequiredService<IGameSessionStore>();
        var store2 = factory.Services.GetRequiredService<IGameSessionStore>();
        var scenario1 = factory.Services.GetRequiredService<IScenarioProvider>();
        var scenario2 = factory.Services.GetRequiredService<IScenarioProvider>();
        var dispatcher1 = factory.Services.GetRequiredService<IClueDispatcher>();
        var dispatcher2 = factory.Services.GetRequiredService<IClueDispatcher>();

        Assert.IsType<InMemoryGameSessionStore>(store1);
        Assert.Same(store1, store2);
        Assert.IsType<JsonScenarioLoader>(scenario1);
        Assert.Same(scenario1, scenario2);
        Assert.IsType<ClueDispatcher>(dispatcher1);
        Assert.Same(dispatcher1, dispatcher2);
    }

    private static IReadOnlyCollection<SessionPlayerState> CreateStandardRoster() =>
    [
        CreatePlayer("enq-0", "Enquêteur Hab0", GameRole.Enqueteur, HabilitationLevel.Public),
        CreatePlayer("enq-3", "Enquêteur Hab3", GameRole.Enqueteur, HabilitationLevel.TopSecret),
        CreatePlayer("ana-1", "Analyste Hab1", GameRole.Analyste, HabilitationLevel.Confidentiel),
        CreatePlayer("ana-2", "Analyste Hab2", GameRole.Analyste, HabilitationLevel.Secret),
        CreatePlayer("ad-1", "Agent Double Hab1", GameRole.AgentDouble, HabilitationLevel.Confidentiel),
        CreatePlayer("ad-2", "Agent Double Hab2", GameRole.AgentDouble, HabilitationLevel.Secret),
        CreatePlayer("ad-3", "Agent Double Hab3", GameRole.AgentDouble, HabilitationLevel.TopSecret),
        CreatePlayer("mj-0", "Maître du Jeu", GameRole.MaitreDuJeu, HabilitationLevel.Public)
    ];

    private static SessionPlayerState CreatePlayer(
        string userId,
        string displayName,
        GameRole role,
        HabilitationLevel habilitation) =>
        new()
        {
            UserId = userId,
            DisplayName = displayName,
            Role = role,
            Habilitation = habilitation,
            IsConnected = true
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
                $"Événement {eventId}",
                GamePhase.Enquete,
                FixedUtcNow),
            confidentiality,
            requiredHabilitation,
            allowedRoles is null ? new HashSet<GameRole>() : new HashSet<GameRole>(allowedRoles),
            allowedUserIds is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(allowedUserIds, StringComparer.Ordinal));

    private enum TargetScope
    {
        Group,
        User
    }

    private sealed record DispatchedCall(
        TargetScope Scope,
        string Target,
        string MethodName,
        object? Payload);

    private sealed class FakeHubContext : IHubContext<EnqueteHub, IEnqueteClient>
    {
        private readonly FakeHubClients _clients;

        public FakeHubContext()
        {
            _clients = new FakeHubClients(RecordedCalls);
        }

        public List<DispatchedCall> RecordedCalls { get; } = [];

        public IHubClients<IEnqueteClient> Clients => _clients;

        public IGroupManager Groups { get; } = new NoopGroupManager();
    }

    private sealed class FakeHubClients(List<DispatchedCall> recordedCalls) : IHubCallerClients<IEnqueteClient>
    {
        public IEnqueteClient All =>
            throw new InvalidOperationException("Accès interdit à Clients.All : utiliser Group ou User.");

        public IEnqueteClient Others =>
            throw new InvalidOperationException("Accès interdit à Clients.Others : utiliser Group ou User.");

        public IEnqueteClient Caller =>
            throw new InvalidOperationException("Accès interdit à Clients.Caller dans ClueDispatcher.");

        public IEnqueteClient AllExcept(IReadOnlyList<string> excludedConnectionIds) =>
            throw new InvalidOperationException("Accès interdit à Clients.AllExcept : utiliser Group ou User.");

        public IEnqueteClient OthersInGroup(string groupName) =>
            throw new InvalidOperationException("Accès interdit à Clients.OthersInGroup : utiliser Group ou User.");

        public IEnqueteClient Client(string connectionId) =>
            throw new InvalidOperationException("Accès inattendu à Clients.Client.");

        public IEnqueteClient Clients(IReadOnlyList<string> connectionIds) =>
            throw new InvalidOperationException("Accès inattendu à Clients.Clients.");

        public IEnqueteClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) =>
            throw new InvalidOperationException("Accès inattendu à Clients.GroupExcept.");

        public IEnqueteClient Groups(IReadOnlyList<string> groupNames) =>
            throw new InvalidOperationException("Accès inattendu à Clients.Groups.");

        public IEnqueteClient Users(IReadOnlyList<string> userIds) =>
            throw new InvalidOperationException("Accès inattendu à Clients.Users.");

        public IEnqueteClient Group(string groupName) =>
            new RecordingEnqueteClient(recordedCalls, TargetScope.Group, groupName);

        public IEnqueteClient User(string userId) =>
            new RecordingEnqueteClient(recordedCalls, TargetScope.User, userId);
    }

    private sealed class RecordingEnqueteClient(
        List<DispatchedCall> recordedCalls,
        TargetScope scope,
        string target) : IEnqueteClient
    {
        public Task ReceiveLobbyState(SessionLobbyStateDto lobbyState) =>
            Record(nameof(ReceiveLobbyState), lobbyState);

        public Task ReceivePhaseChanged(string sessionId, GamePhase newPhase) =>
            Record(nameof(ReceivePhaseChanged), (sessionId, newPhase));

        public Task ReceiveClue(ClueDto clue) =>
            Record(nameof(ReceiveClue), clue);

        public Task ReceiveEvent(GameEventDto gameEvent) =>
            Record(nameof(ReceiveEvent), gameEvent);

        public Task ReceiveTimerTick(TimerTickDto timerTick) =>
            Record(nameof(ReceiveTimerTick), timerTick);

        public Task ReceiveSnapshot(GameSnapshotDto snapshot) =>
            Record(nameof(ReceiveSnapshot), snapshot);

        public Task ReceiveDebriefing(DebriefingDto debriefing) =>
            Record(nameof(ReceiveDebriefing), debriefing);

        public Task ReceiveSessionError(string sessionId, string message) =>
            Record(nameof(ReceiveSessionError), (sessionId, message));

        private Task Record(string methodName, object? payload)
        {
            recordedCalls.Add(new DispatchedCall(scope, target, methodName, payload));
            return Task.CompletedTask;
        }
    }

    private sealed class NoopGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
