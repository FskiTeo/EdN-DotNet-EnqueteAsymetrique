using System.Reflection;
using System.Security.Claims;
using Enquete.Server.Auth;
using Enquete.Server.Hubs;
using Enquete.Shared.Constants;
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
    public async Task OnDisconnectedAsync_WithAndWithoutException_CompletesCleanly()
    {
        var user = CreatePrincipal(userId: "user-1", roles: [EnqueteRoles.Enqueteur], habilitation: "0");
        var context = new FakeHubCallerContext("conn-1", user);
        var groups = new FakeGroupManager();

        using var hub = CreateHub(context, groups);

        await hub.OnDisconnectedAsync(null);
        await hub.OnDisconnectedAsync(new InvalidOperationException("transport fermé"));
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
    public async Task Milestone2Methods_ThrowHubException()
    {
        var user = CreatePrincipal(userId: "user-1", roles: [EnqueteRoles.Enqueteur], habilitation: "1");
        using var hub = CreateHub(new FakeHubCallerContext("conn-m2", user), new FakeGroupManager());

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
            Assert.Equal("Fonctionnalité non disponible dans ce jalon.", ex.Message);
        }
    }

    private static EnqueteHub CreateHub(
        FakeHubCallerContext context,
        FakeGroupManager groups,
        TimeProvider? timeProvider = null)
    {
        var hub = new EnqueteHub(
            timeProvider ?? new FixedTimeProvider(DateTimeOffset.UnixEpoch),
            NullLogger<EnqueteHub>.Instance)
        {
            Context = context,
            Groups = groups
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
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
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
}
