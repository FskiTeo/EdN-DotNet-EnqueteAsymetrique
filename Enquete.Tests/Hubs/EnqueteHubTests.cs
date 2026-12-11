using System.Reflection;
using System.Security.Claims;
using Enquete.Server.Auth;
using Enquete.Server.Game;
using Enquete.Server.Hubs;
using Enquete.Shared.Constants;
using Enquete.Shared.Contracts;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace Enquete.Tests.Hubs;

public sealed class EnqueteHubTests
{
    [Fact]
    public void ResolveConnectionGroups_EnqueteurWithHabilitation1_ReturnsExpectedGroupsOnly()
    {
        var user = CreatePrincipal(
            userId: "user-1",
            roles: [EnqueteRoles.Enqueteur],
            habilitation: "1");

        var groups = HubGroupResolver.ResolveConnectionGroups(user);

        Assert.Equal(["role:enqueteur", "hab:0", "hab:1"], groups);
        Assert.DoesNotContain("hab:2", groups);
        Assert.DoesNotContain("hab:3", groups);
        Assert.DoesNotContain("role:analyste", groups);
        Assert.DoesNotContain("role:agent_double", groups);
        Assert.DoesNotContain("role:maitre_du_jeu", groups);
    }

    [Fact]
    public void ResolveConnectionGroups_MaitreDuJeuWithHabilitation3_ReturnsExpectedGroups()
    {
        var user = CreatePrincipal(
            userId: "mj-1",
            roles: [EnqueteRoles.MaitreDuJeu],
            habilitation: "3");

        var groups = HubGroupResolver.ResolveConnectionGroups(user);

        Assert.Equal(["role:maitre_du_jeu", "hab:0", "hab:1", "hab:2", "hab:3"], groups);
    }

    [Fact]
    public void ResolveConnectionGroups_NoRoleWithHabilitation0_ReturnsPublicGroupOnly()
    {
        var user = CreatePrincipal(
            userId: "guest-1",
            roles: [],
            habilitation: "0");

        var groups = HubGroupResolver.ResolveConnectionGroups(user);

        Assert.Equal(["hab:0"], groups);
    }

    [Fact]
    public void ResolveConnectionGroups_MultipleAndDuplicateRoles_OrdersDeterministicallyWithoutDuplicatesOrLeaks()
    {
        var user = CreatePrincipal(
            userId: "multi-1",
            roles:
            [
                EnqueteRoles.MaitreDuJeu,
                EnqueteRoles.AgentDouble,
                EnqueteRoles.Enqueteur,
                EnqueteRoles.AgentDouble
            ],
            habilitation: "2");

        var groups = HubGroupResolver.ResolveConnectionGroups(user);

        Assert.Equal(
            [
                "role:enqueteur",
                "role:agent_double",
                "role:maitre_du_jeu",
                "hab:0",
                "hab:1",
                "hab:2"
            ],
            groups);
        Assert.Equal(groups.Count, groups.Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain("role:analyste", groups);
        Assert.DoesNotContain("hab:3", groups);
    }

    [Theory]
    [InlineData(0, "hab:0")]
    [InlineData(1, "hab:1")]
    [InlineData(2, "hab:2")]
    [InlineData(3, "hab:3")]
    public void HabilitationGroup_IntAndEnum_ReturnsExpectedFormat(int level, string expected)
    {
        Assert.Equal(expected, HubGroupResolver.HabilitationGroup(level));
        Assert.Equal(expected, HubGroupResolver.HabilitationGroup((HabilitationLevel)level));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(99)]
    public void HabilitationGroup_OutOfRangeLevel_ThrowsArgumentOutOfRangeException(int invalidLevel)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => HubGroupResolver.HabilitationGroup(invalidLevel));
        Assert.Throws<ArgumentOutOfRangeException>(() => HubGroupResolver.HabilitationGroup((HabilitationLevel)invalidLevel));
    }

    [Fact]
    public void ResolveConnectionGroups_NullPrincipal_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => HubGroupResolver.ResolveConnectionGroups(null!));
    }

    [Fact]
    public void EnqueteHub_HasAuthorizeAttribute()
    {
        var authorizeAttribute = typeof(EnqueteHub).GetCustomAttribute<AuthorizeAttribute>(inherit: false);

        Assert.NotNull(authorizeAttribute);
    }

    [Fact]
    public async Task OnConnectedAsync_ValidAuthenticatedPrincipal_AddsExpectedGroupsWithoutAbort()
    {
        var user = CreatePrincipal(
            userId: "user-42",
            userName: "inspecteur.dupont",
            roles: [EnqueteRoles.Analyste, EnqueteRoles.Enqueteur],
            habilitation: "2");

        using var cts = new CancellationTokenSource();
        var context = new FakeHubCallerContext("conn-42", user, cts.Token);
        var groups = new FakeGroupManager();

        using var hub = CreateHub(context, groups);

        await hub.OnConnectedAsync();

        Assert.False(context.Aborted);
        Assert.Equal(
            [
                ("conn-42", "role:enqueteur", cts.Token),
                ("conn-42", "role:analyste", cts.Token),
                ("conn-42", "hab:0", cts.Token),
                ("conn-42", "hab:1", cts.Token),
                ("conn-42", "hab:2", cts.Token)
            ],
            groups.Added);
    }

    [Fact]
    public async Task OnConnectedAsync_MissingUserId_AbortsConnectionAndAddsNoGroups()
    {
        var userWithoutId = CreatePrincipal(
            userId: null,
            roles: [EnqueteRoles.Enqueteur],
            habilitation: "1");

        var context = new FakeHubCallerContext("conn-no-id", userWithoutId);
        var groups = new FakeGroupManager();

        using var hub = CreateHub(context, groups);

        await hub.OnConnectedAsync();

        Assert.True(context.Aborted);
        Assert.Empty(groups.Added);
    }

    [Fact]
    public async Task OnConnectedAsync_UnauthenticatedPrincipal_AbortsConnectionAndAddsNoGroups()
    {
        var unauthenticated = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "user-99"),
            new Claim(ClaimTypes.Role, EnqueteRoles.MaitreDuJeu),
            new Claim(EnqueteClaimTypes.Habilitation, "3")
        ]));

        var context = new FakeHubCallerContext("conn-unauth", unauthenticated);
        var groups = new FakeGroupManager();

        using var hub = CreateHub(context, groups);

        await hub.OnConnectedAsync();

        Assert.True(context.Aborted);
        Assert.Empty(groups.Added);
    }

    [Fact]
    public async Task OnConnectedAsync_NullUser_AbortsConnectionAndAddsNoGroups()
    {
        var context = new FakeHubCallerContext("conn-null-user", user: null);
        var groups = new FakeGroupManager();

        using var hub = CreateHub(context, groups);

        await hub.OnConnectedAsync();

        Assert.True(context.Aborted);
        Assert.Empty(groups.Added);
    }

    [Fact]
    public async Task OnConnectedAsync_WithActiveSessionReconnect_RejoinsSessionGroupsAndSendsSnapshotToCallerOnly()
    {
        var user = CreatePrincipal(
            userId: "enq-1",
            userName: "alice.enqueteur",
            roles: [EnqueteRoles.Enqueteur],
            habilitation: "1");

        using var cts = new CancellationTokenSource();
        var context = new FakeHubCallerContext("conn-reconnected", user, cts.Token);
        var groups = new FakeGroupManager();
        var callerClient = new SpyEnqueteClient();
        var clients = new FakeHubCallerClients(callerClient);

        var expectedSnapshot = new GameSnapshotDto(
            "sess-active",
            "operation-verre-brise",
            GamePhase.Enquete,
            420,
            new PlayerProfileDto("enq-1", "alice.enqueteur", GameRole.Enqueteur, HabilitationLevel.Confidentiel, [ActionType.Inspecter]),
            [new PlayerPublicDto("enq-1", "alice.enqueteur", true, false)],
            [],
            [],
            [],
            [],
            GameOutcome.EnCours,
            "Opération Verre Brisé");

        var engine = new FakeGameEngine
        {
            ReconnectResults =
            [
                new SessionReconnectResult(
                    "sess-active",
                    [
                        "session:sess-active",
                        "session:sess-active:role:enqueteur",
                        "session:sess-active:hab:0",
                        "session:sess-active:hab:1"
                    ],
                    expectedSnapshot)
            ]
        };

        using var hub = CreateHub(context, groups, gameEngine: engine, clients: clients);

        await hub.OnConnectedAsync();

        Assert.False(context.Aborted);
        Assert.Contains("HandleReconnectAsync", engine.Invocations);
        Assert.Same(user, engine.LastCaller);
        Assert.Equal("conn-reconnected", engine.LastConnectionId);
        Assert.Equal(
            [
                ("conn-reconnected", "role:enqueteur", cts.Token),
                ("conn-reconnected", "hab:0", cts.Token),
                ("conn-reconnected", "hab:1", cts.Token),
                ("conn-reconnected", "session:sess-active", cts.Token),
                ("conn-reconnected", "session:sess-active:role:enqueteur", cts.Token),
                ("conn-reconnected", "session:sess-active:hab:0", cts.Token),
                ("conn-reconnected", "session:sess-active:hab:1", cts.Token)
            ],
            groups.Added);

        var receivedSnapshot = Assert.Single(callerClient.ReceivedSnapshots);
        Assert.Same(expectedSnapshot, receivedSnapshot);
        Assert.Equal(1, callerClient.TotalCalls);
    }

    [Fact]
    public async Task OnConnectedAsync_WithLobbyReconnect_RejoinsSessionGroupsWithoutSendingSnapshot()
    {
        var user = CreatePrincipal(
            userId: "enq-1",
            userName: "alice.enqueteur",
            roles: [EnqueteRoles.Enqueteur],
            habilitation: "1");

        using var cts = new CancellationTokenSource();
        var context = new FakeHubCallerContext("conn-lobby-reconnect", user, cts.Token);
        var groups = new FakeGroupManager();
        var callerClient = new SpyEnqueteClient();
        var clients = new FakeHubCallerClients(callerClient);

        var engine = new FakeGameEngine
        {
            ReconnectResults =
            [
                new SessionReconnectResult(
                    "sess-lobby",
                    [
                        "session:sess-lobby",
                        "session:sess-lobby:role:enqueteur",
                        "session:sess-lobby:hab:0",
                        "session:sess-lobby:hab:1"
                    ],
                    Snapshot: null)
            ]
        };

        using var hub = CreateHub(context, groups, gameEngine: engine, clients: clients);

        await hub.OnConnectedAsync();

        Assert.False(context.Aborted);
        Assert.Contains("HandleReconnectAsync", engine.Invocations);
        Assert.Equal(
            [
                ("conn-lobby-reconnect", "role:enqueteur", cts.Token),
                ("conn-lobby-reconnect", "hab:0", cts.Token),
                ("conn-lobby-reconnect", "hab:1", cts.Token),
                ("conn-lobby-reconnect", "session:sess-lobby", cts.Token),
                ("conn-lobby-reconnect", "session:sess-lobby:role:enqueteur", cts.Token),
                ("conn-lobby-reconnect", "session:sess-lobby:hab:0", cts.Token),
                ("conn-lobby-reconnect", "session:sess-lobby:hab:1", cts.Token)
            ],
            groups.Added);
        Assert.Empty(callerClient.ReceivedSnapshots);
        Assert.Equal(0, callerClient.TotalCalls);
    }

    [Fact]
    public void ResolveSessionGroups_ReturnsDeterministicSessionRoleAndHabilitationGroups()
    {
        var groups = HubGroupResolver.ResolveSessionGroups(
            "sess-42",
            GameRole.AgentDouble,
            HabilitationLevel.Secret);

        Assert.Equal(
            [
                "session:sess-42",
                "session:sess-42:role:agent_double",
                "session:sess-42:hab:0",
                "session:sess-42:hab:1",
                "session:sess-42:hab:2"
            ],
            groups);
        Assert.DoesNotContain("session:sess-42:hab:3", groups);
        Assert.DoesNotContain("session:sess-42:role:enqueteur", groups);
    }

    [Fact]
    public void ResolveSessionGroups_InvalidInputs_ThrowsExpectedExceptions()
    {
        Assert.Throws<ArgumentException>(() =>
            HubGroupResolver.ResolveSessionGroups(" ", GameRole.Enqueteur, HabilitationLevel.Public));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            HubGroupResolver.ResolveSessionGroups("sess-1", (GameRole)99, HabilitationLevel.Public));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            HubGroupResolver.ResolveSessionGroups("sess-1", GameRole.Enqueteur, (HabilitationLevel)99));
    }

    [Fact]
    public async Task OnDisconnectedAsync_WithAndWithoutException_DelegatesToEngineAndCompletesCleanly()
    {
        var user = CreatePrincipal(userId: "user-1", roles: [EnqueteRoles.Enqueteur], habilitation: "0");
        var context = new FakeHubCallerContext("conn-1", user);
        var groups = new FakeGroupManager();
        var engine = new FakeGameEngine();

        using var hub = CreateHub(context, groups, gameEngine: engine);

        await hub.OnDisconnectedAsync(null);
        await hub.OnDisconnectedAsync(new InvalidOperationException("transport fermé"));

        Assert.Equal(["conn-1", "conn-1"], engine.DisconnectedConnectionIds);
    }

    [Fact]
    public async Task PingAsync_ValidAuthenticatedPrincipal_ReturnsCompleteDeterministicPingResponse()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 13, 17, 30, 0, TimeSpan.Zero);
        var timeProvider = new FixedTimeProvider(fixedNow);

        var user = CreatePrincipal(
            userId: "sub-123",
            userName: "claire.analyste",
            roles: [EnqueteRoles.MaitreDuJeu, EnqueteRoles.Enqueteur, EnqueteRoles.AgentDouble],
            habilitation: "2");

        var context = new FakeHubCallerContext("conn-ping", user);
        var groups = new FakeGroupManager();

        using var hub = CreateHub(context, groups, timeProvider);

        var response = await hub.PingAsync();

        Assert.Equal("sub-123", response.UserId);
        Assert.Equal("claire.analyste", response.UserName);
        Assert.Equal(
            [EnqueteRoles.AgentDouble, EnqueteRoles.Enqueteur, EnqueteRoles.MaitreDuJeu],
            response.Roles);
        Assert.Equal(2, response.HabilitationLevel);
        Assert.Equal(
            [
                "role:enqueteur",
                "role:agent_double",
                "role:maitre_du_jeu",
                "hab:0",
                "hab:1",
                "hab:2"
            ],
            response.Groups);
        Assert.Equal(fixedNow, response.ServerTimestampUtc);
    }

    [Fact]
    public async Task PingAsync_WithoutUserNameClaim_FallsBackToUserId()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
        var timeProvider = new FixedTimeProvider(fixedNow);

        var user = CreatePrincipal(
            userId: "sub-fallback",
            userName: null,
            roles: [EnqueteRoles.Enqueteur],
            habilitation: "0");

        var context = new FakeHubCallerContext("conn-fallback", user);
        var groups = new FakeGroupManager();

        using var hub = CreateHub(context, groups, timeProvider);

        var response = await hub.PingAsync();

        Assert.Equal("sub-fallback", response.UserId);
        Assert.Equal("sub-fallback", response.UserName);
        Assert.Equal([EnqueteRoles.Enqueteur], response.Roles);
        Assert.Equal(0, response.HabilitationLevel);
        Assert.Equal(["role:enqueteur", "hab:0"], response.Groups);
        Assert.Equal(fixedNow, response.ServerTimestampUtc);
    }

    [Fact]
    public async Task PingAsync_MissingUserIdOrUnauthenticated_ThrowsHubException()
    {
        var userWithoutId = CreatePrincipal(userId: null, roles: [EnqueteRoles.Enqueteur], habilitation: "1");
        using var hubMissingId = CreateHub(new FakeHubCallerContext("conn-1", userWithoutId), new FakeGroupManager());

        var exMissing = await Assert.ThrowsAsync<HubException>(() => hubMissingId.PingAsync());
        Assert.Equal("Identité utilisateur invalide.", exMissing.Message);

        var unauthenticated = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "user-1")
        ]));
        using var hubUnauth = CreateHub(new FakeHubCallerContext("conn-2", unauthenticated), new FakeGroupManager());

        var exUnauth = await Assert.ThrowsAsync<HubException>(() => hubUnauth.PingAsync());
        Assert.Equal("Identité utilisateur invalide.", exUnauth.Message);
    }

    [Fact]
    public async Task SessionLifecycleMethods_DelegateToGameEngineAndManageSessionGroups()
    {
        var user = CreatePrincipal(userId: "mj-1", roles: [EnqueteRoles.MaitreDuJeu], habilitation: "3");
        using var cts = new CancellationTokenSource();
        var context = new FakeHubCallerContext("conn-mj", user, cts.Token);
        var groups = new FakeGroupManager();
        var engine = new FakeGameEngine();

        using var hub = CreateHub(context, groups, gameEngine: engine);

        var createdLobby = await hub.CreateSessionAsync(new CreateSessionRequest("operation-verre-brise"));
        var joinedLobby = await hub.JoinSessionAsync("sess-1");
        await hub.LeaveSessionAsync("sess-1");

        Assert.Equal("sess-created", createdLobby.SessionId);
        Assert.Equal("sess-joined", joinedLobby.SessionId);
        Assert.Contains("CreateSessionAsync", engine.Invocations);
        Assert.Contains("JoinSessionAsync", engine.Invocations);
        Assert.Contains("LeaveSessionAsync", engine.Invocations);
        Assert.Same(user, engine.LastCaller);
        Assert.Equal("conn-mj", engine.LastConnectionId);

        Assert.Equal(
            [
                ("conn-mj", "session:sess-created", cts.Token),
                ("conn-mj", "session:sess-created:role:maitre_du_jeu", cts.Token),
                ("conn-mj", "session:sess-joined", cts.Token),
                ("conn-mj", "session:sess-joined:role:enqueteur", cts.Token)
            ],
            groups.Added);

        Assert.Equal(
            [
                ("conn-mj", "session:sess-1", cts.Token),
                ("conn-mj", "session:sess-1:role:enqueteur", cts.Token)
            ],
            groups.Removed);
    }

    [Fact]
    public async Task GameCommands_DelegateToGameEngineWithAuthenticatedCaller()
    {
        var user = CreatePrincipal(userId: "enq-1", roles: [EnqueteRoles.Enqueteur], habilitation: "2");
        var context = new FakeHubCallerContext("conn-enq", user);
        var groups = new FakeGroupManager();
        var engine = new FakeGameEngine();

        using var hub = CreateHub(context, groups, gameEngine: engine);

        var scenarios = await hub.ListScenariosAsync();
        var sessions = await hub.ListSessionsAsync();
        await hub.StartSessionAsync("sess-1");
        var snapshot = await hub.RequestSnapshotAsync("sess-1");
        var debriefing = await hub.RequestDebriefingAsync("sess-1");
        var inspectResult = await hub.InspecterAsync(new InspectRequest("sess-1", "target-1"));
        var transmitResult = await hub.TransmettreIndiceAsync(new TransmitClueRequest("sess-1", "clue-1", "user-2"));
        var accuseResult = await hub.AccuserAsync(new AccuseRequest("sess-1", "suspect-1"));
        var sabotageResult = await hub.SaboterAsync(new SabotageRequest("sess-1", "target-1"));

        Assert.Single(scenarios);
        Assert.Single(sessions);
        Assert.Equal("sess-1", snapshot.SessionId);
        Assert.NotNull(debriefing);
        Assert.True(inspectResult.Success);
        Assert.True(transmitResult.Success);
        Assert.True(accuseResult.Success);
        Assert.True(sabotageResult.Success);

        Assert.Equal(
            [
                "ListScenarios",
                "ListSessions",
                "StartSessionAsync",
                "BuildSnapshot",
                "BuildDebriefing",
                "InspecterAsync",
                "TransmettreIndiceAsync",
                "AccuserAsync",
                "SaboterAsync"
            ],
            engine.Invocations);
    }

    [Fact]
    public async Task GameCommands_UnauthenticatedCaller_ThrowHubExceptionWithoutInvokingEngine()
    {
        var unauthenticated = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "user-1")
        ]));
        var engine = new FakeGameEngine();
        using var hub = CreateHub(new FakeHubCallerContext("conn-unauth", unauthenticated), new FakeGroupManager(), gameEngine: engine);

        Func<Task>[] calls =
        [
            () => hub.CreateSessionAsync(new CreateSessionRequest("scenario-1")),
            () => hub.JoinSessionAsync("session-1"),
            () => hub.LeaveSessionAsync("session-1"),
            () => hub.ListScenariosAsync(),
            () => hub.ListSessionsAsync(),
            () => hub.StartSessionAsync("session-1"),
            () => hub.RequestSnapshotAsync("session-1"),
            () => hub.RequestDebriefingAsync("session-1"),
            () => hub.InspecterAsync(new InspectRequest("session-1", "target-1")),
            () => hub.TransmettreIndiceAsync(new TransmitClueRequest("session-1", "clue-1", "user-2")),
            () => hub.AccuserAsync(new AccuseRequest("session-1", "suspect-1")),
            () => hub.SaboterAsync(new SabotageRequest("session-1", "target-1"))
        ];

        foreach (var call in calls)
        {
            var ex = await Assert.ThrowsAsync<HubException>(call);
            Assert.Equal("Identité utilisateur invalide.", ex.Message);
        }

        Assert.Empty(engine.Invocations);
    }

    private static EnqueteHub CreateHub(
        FakeHubCallerContext context,
        FakeGroupManager groups,
        TimeProvider? timeProvider = null,
        IGameEngine? gameEngine = null,
        IHubCallerClients<IEnqueteClient>? clients = null)
    {
        var hub = new EnqueteHub(
            gameEngine ?? new FakeGameEngine(),
            timeProvider ?? new FixedTimeProvider(DateTimeOffset.UnixEpoch),
            NullLogger<EnqueteHub>.Instance)
        {
            Context = context,
            Groups = groups,
            Clients = clients ?? new FakeHubCallerClients(new SpyEnqueteClient())
        };

        return hub;
    }

    private static ClaimsPrincipal CreatePrincipal(
        string? userId,
        IEnumerable<string> roles,
        string? habilitation,
        string? userName = null)
    {
        var claims = new List<Claim>();

        if (!string.IsNullOrWhiteSpace(userId))
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, userId));
        }

        if (!string.IsNullOrWhiteSpace(userName))
        {
            claims.Add(new Claim(KeycloakClaimsTransformation.PreferredUsernameClaimType, userName));
        }

        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        if (!string.IsNullOrWhiteSpace(habilitation))
        {
            claims.Add(new Claim(EnqueteClaimTypes.Habilitation, habilitation));
        }

        var identity = new ClaimsIdentity(claims, authenticationType: "Bearer");
        return new ClaimsPrincipal(identity);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeGroupManager : IGroupManager
    {
        public List<(string ConnectionId, string GroupName, CancellationToken CancellationToken)> Added { get; } = [];

        public List<(string ConnectionId, string GroupName, CancellationToken CancellationToken)> Removed { get; } = [];

        public Task AddToGroupAsync(
            string connectionId,
            string groupName,
            CancellationToken cancellationToken = default)
        {
            Added.Add((connectionId, groupName, cancellationToken));
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(
            string connectionId,
            string groupName,
            CancellationToken cancellationToken = default)
        {
            Removed.Add((connectionId, groupName, cancellationToken));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHubCallerContext(
        string connectionId,
        ClaimsPrincipal? user,
        CancellationToken connectionAborted = default) : HubCallerContext
    {
        public bool Aborted { get; private set; }

        public override string ConnectionId => connectionId;

        public override string? UserIdentifier => user?.GetUserId();

        public override ClaimsPrincipal? User => user;

        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();

        public override IFeatureCollection Features { get; } = new FeatureCollection();

        public override CancellationToken ConnectionAborted => connectionAborted;

        public override void Abort() => Aborted = true;
    }

    private sealed class FakeGameEngine : IGameEngine
    {
        public List<string> Invocations { get; } = [];

        public List<string> DisconnectedConnectionIds { get; } = [];

        public ClaimsPrincipal? LastCaller { get; private set; }

        public string? LastConnectionId { get; private set; }

        public IReadOnlyList<SessionReconnectResult> ReconnectResults { get; init; } = [];

        public IReadOnlyList<ScenarioSummaryDto> ListScenarios()
        {
            Invocations.Add(nameof(ListScenarios));
            return [new ScenarioSummaryDto("scen-1", "Scénario 1", "Description", 3, 4, 10)];
        }

        public IReadOnlyList<SessionSummaryDto> ListSessions()
        {
            Invocations.Add(nameof(ListSessions));
            return [new SessionSummaryDto("sess-1", "scen-1", GamePhase.Lobby, 1, 4, DateTimeOffset.UnixEpoch)];
        }

        public Task<SessionJoinResult> CreateSessionAsync(
            ClaimsPrincipal caller,
            string connectionId,
            CreateSessionRequest request,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(nameof(CreateSessionAsync));
            LastCaller = caller;
            LastConnectionId = connectionId;
            return Task.FromResult(new SessionJoinResult(
                new SessionLobbyStateDto("sess-created", request.ScenarioId, GamePhase.Lobby, [], false),
                ["session:sess-created", "session:sess-created:role:maitre_du_jeu"]));
        }

        public Task<SessionJoinResult> JoinSessionAsync(
            ClaimsPrincipal caller,
            string connectionId,
            string sessionId,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(nameof(JoinSessionAsync));
            LastCaller = caller;
            LastConnectionId = connectionId;
            return Task.FromResult(new SessionJoinResult(
                new SessionLobbyStateDto("sess-joined", "scen-1", GamePhase.Lobby, [], false),
                ["session:sess-joined", "session:sess-joined:role:enqueteur"]));
        }

        public Task<IReadOnlyList<string>> LeaveSessionAsync(
            ClaimsPrincipal caller,
            string connectionId,
            string sessionId,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(nameof(LeaveSessionAsync));
            LastCaller = caller;
            LastConnectionId = connectionId;
            return Task.FromResult<IReadOnlyList<string>>(
                [$"session:{sessionId}", $"session:{sessionId}:role:enqueteur"]);
        }

        public Task<IReadOnlyList<SessionReconnectResult>> HandleReconnectAsync(
            ClaimsPrincipal caller,
            string connectionId,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(nameof(HandleReconnectAsync));
            LastCaller = caller;
            LastConnectionId = connectionId;
            return Task.FromResult(ReconnectResults);
        }

        public Task HandleDisconnectAsync(
            string connectionId,
            CancellationToken cancellationToken = default)
        {
            DisconnectedConnectionIds.Add(connectionId);
            return Task.CompletedTask;
        }

        public Task StartSessionAsync(
            ClaimsPrincipal caller,
            string sessionId,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(nameof(StartSessionAsync));
            LastCaller = caller;
            return Task.CompletedTask;
        }

        public Task TickActiveSessionsAsync(CancellationToken cancellationToken = default)
        {
            Invocations.Add(nameof(TickActiveSessionsAsync));
            return Task.CompletedTask;
        }

        public GameSnapshotDto BuildSnapshot(ClaimsPrincipal caller, string sessionId)
        {
            Invocations.Add(nameof(BuildSnapshot));
            LastCaller = caller;
            return new GameSnapshotDto(
                sessionId,
                "scen-1",
                GamePhase.Enquete,
                300,
                new PlayerProfileDto("enq-1", "Alice", GameRole.Enqueteur, HabilitationLevel.Secret, [ActionType.Inspecter]),
                [],
                [],
                [],
                [],
                [],
                GameOutcome.EnCours);
        }

        public DebriefingDto BuildDebriefing(ClaimsPrincipal caller, string sessionId)
        {
            Invocations.Add(nameof(BuildDebriefing));
            LastCaller = caller;
            return new DebriefingDto(
                sessionId,
                "scen-1",
                GameOutcome.VictoireEnqueteurs,
                "Résumé",
                [],
                [],
                [],
                DateTimeOffset.UnixEpoch);
        }

        public Task<ActionResultDto> InspecterAsync(
            ClaimsPrincipal caller,
            InspectRequest request,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(nameof(InspecterAsync));
            LastCaller = caller;
            return Task.FromResult(new ActionResultDto(true, "Inspecté"));
        }

        public Task<ActionResultDto> TransmettreIndiceAsync(
            ClaimsPrincipal caller,
            TransmitClueRequest request,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(nameof(TransmettreIndiceAsync));
            LastCaller = caller;
            return Task.FromResult(new ActionResultDto(true, "Transmis"));
        }

        public Task<ActionResultDto> AccuserAsync(
            ClaimsPrincipal caller,
            AccuseRequest request,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(nameof(AccuserAsync));
            LastCaller = caller;
            return Task.FromResult(new ActionResultDto(true, "Accusé"));
        }

        public Task<ActionResultDto> SaboterAsync(
            ClaimsPrincipal caller,
            SabotageRequest request,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(nameof(SaboterAsync));
            LastCaller = caller;
            return Task.FromResult(new ActionResultDto(true, "Saboté"));
        }
    }

    private sealed class FakeHubCallerClients(IEnqueteClient callerClient) : IHubCallerClients<IEnqueteClient>
    {
        public IEnqueteClient Caller => callerClient;

        public IEnqueteClient All =>
            throw new InvalidOperationException("Accès interdit à Clients.All.");

        public IEnqueteClient Others =>
            throw new InvalidOperationException("Accès interdit à Clients.Others.");

        public IEnqueteClient AllExcept(IReadOnlyList<string> excludedConnectionIds) =>
            throw new InvalidOperationException("Accès interdit à Clients.AllExcept.");

        public IEnqueteClient OthersInGroup(string groupName) =>
            throw new InvalidOperationException("Accès interdit à Clients.OthersInGroup.");

        public IEnqueteClient Client(string connectionId) =>
            throw new InvalidOperationException("Accès interdit à Clients.Client.");

        public IEnqueteClient Clients(IReadOnlyList<string> connectionIds) =>
            throw new InvalidOperationException("Accès interdit à Clients.Clients.");

        public IEnqueteClient Group(string groupName) =>
            throw new InvalidOperationException("Accès interdit à Clients.Group.");

        public IEnqueteClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) =>
            throw new InvalidOperationException("Accès interdit à Clients.GroupExcept.");

        public IEnqueteClient Groups(IReadOnlyList<string> groupNames) =>
            throw new InvalidOperationException("Accès interdit à Clients.Groups.");

        public IEnqueteClient User(string userId) =>
            throw new InvalidOperationException("Accès interdit à Clients.User.");

        public IEnqueteClient Users(IReadOnlyList<string> userIds) =>
            throw new InvalidOperationException("Accès interdit à Clients.Users.");
    }

    private sealed class SpyEnqueteClient : IEnqueteClient
    {
        public List<GameSnapshotDto> ReceivedSnapshots { get; } = [];

        public int TotalCalls { get; private set; }

        public Task ReceiveLobbyState(SessionLobbyStateDto lobbyState)
        {
            TotalCalls++;
            return Task.CompletedTask;
        }

        public Task ReceivePhaseChanged(string sessionId, GamePhase newPhase)
        {
            TotalCalls++;
            return Task.CompletedTask;
        }

        public Task ReceiveClue(ClueDto clue)
        {
            TotalCalls++;
            return Task.CompletedTask;
        }

        public Task ReceiveEvent(GameEventDto gameEvent)
        {
            TotalCalls++;
            return Task.CompletedTask;
        }

        public Task ReceiveTimerTick(TimerTickDto timerTick)
        {
            TotalCalls++;
            return Task.CompletedTask;
        }

        public Task ReceiveSnapshot(GameSnapshotDto snapshot)
        {
            TotalCalls++;
            ReceivedSnapshots.Add(snapshot);
            return Task.CompletedTask;
        }

        public Task ReceiveDebriefing(DebriefingDto debriefing)
        {
            TotalCalls++;
            return Task.CompletedTask;
        }

        public Task ReceiveSessionError(string sessionId, string message)
        {
            TotalCalls++;
            return Task.CompletedTask;
        }
    }
}
