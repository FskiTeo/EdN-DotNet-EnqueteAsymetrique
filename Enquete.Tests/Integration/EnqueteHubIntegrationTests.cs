using System.Net;
using System.Threading.Channels;
using Enquete.Server.Hubs;
using Enquete.Shared.Constants;
using Enquete.Shared.Contracts;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Enquete.Tests.Integration;

public sealed class EnqueteHubIntegrationTests(EnqueteWebApplicationFactory factory)
    : IClassFixture<EnqueteWebApplicationFactory>
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly EnqueteWebApplicationFactory _factory = factory;

    public static TheoryData<string, string> InvalidJwtTokens() => new()
    {
        {
            "signature invalide",
            TestJwtTokenFactory.CreateInvalidSignatureToken(
                subject: "user-bad-sig",
                roles: [EnqueteRoles.Enqueteur],
                habilitation: "1")
        },
        {
            "mauvaise audience",
            TestJwtTokenFactory.CreateWrongAudienceToken(
                subject: "user-bad-aud",
                roles: [EnqueteRoles.Enqueteur],
                habilitation: "1")
        },
        {
            "jeton expiré",
            TestJwtTokenFactory.CreateExpiredToken(
                subject: "user-expired",
                roles: [EnqueteRoles.Enqueteur],
                habilitation: "1")
        }
    };

    [Fact]
    public async Task HealthEndpoint_WithoutAuthentication_ReturnsOk()
    {
        using var cts = new CancellationTokenSource(DefaultTimeout);
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/health", cts.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task HubConnection_WithoutToken_IsRejectedWithUnauthorized()
    {
        using var cts = new CancellationTokenSource(DefaultTimeout);
        await using var connection = _factory.CreateHubConnection();

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => connection.StartAsync(cts.Token));

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
    }

    [Theory]
    [MemberData(nameof(InvalidJwtTokens))]
    public async Task HubConnection_WithInvalidToken_IsRejectedWithUnauthorized(
        string scenario,
        string invalidToken)
    {
        Assert.False(string.IsNullOrWhiteSpace(scenario));

        using var cts = new CancellationTokenSource(DefaultTimeout);
        await using var connection = _factory.CreateHubConnection(invalidToken);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => connection.StartAsync(cts.Token));

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
    }

    [Fact]
    public async Task HubConnection_AuthenticatedViaAccessTokenProvider_PingReturnsFilteredRolesAndGroups()
    {
        using var cts = new CancellationTokenSource(DefaultTimeout);
        var token = TestJwtTokenFactory.CreateValidToken(
            subject: "user-ping-1",
            preferredUsername: "alice.enqueteur",
            roles:
            [
                EnqueteRoles.Enqueteur,
                "offline_access",
                "uma_authorization",
                "default-roles-enquete",
                EnqueteRoles.Analyste
            ],
            habilitation: "2");

        await using var connection = _factory.CreateHubConnection(token);
        await connection.StartAsync(cts.Token);

        var response = await connection.InvokeAsync<PingResponse>(
            nameof(IEnqueteHub.PingAsync),
            cts.Token);

        Assert.Equal("user-ping-1", response.UserId);
        Assert.Equal("alice.enqueteur", response.UserName);
        Assert.Equal([EnqueteRoles.Analyste, EnqueteRoles.Enqueteur], response.Roles);
        Assert.DoesNotContain("offline_access", response.Roles);
        Assert.DoesNotContain("uma_authorization", response.Roles);
        Assert.Equal(2, response.HabilitationLevel);
        Assert.Equal(
            [
                "role:enqueteur",
                "role:analyste",
                "hab:0",
                "hab:1",
                "hab:2"
            ],
            response.Groups);
    }

    [Fact]
    public async Task HubConnection_AuthenticatedViaQueryStringAccessToken_PingReturnsExactProfile()
    {
        using var cts = new CancellationTokenSource(DefaultTimeout);
        var token = TestJwtTokenFactory.CreateValidToken(
            subject: "user-qs-1",
            preferredUsername: "bob.querystring",
            roles: [EnqueteRoles.AgentDouble, "offline_access"],
            habilitation: "1");

        await using var connection = _factory.CreateHubConnection(
            accessToken: token,
            passTokenInQueryString: true);
        await connection.StartAsync(cts.Token);

        var response = await connection.InvokeAsync<PingResponse>(
            nameof(IEnqueteHub.PingAsync),
            cts.Token);

        Assert.Equal("user-qs-1", response.UserId);
        Assert.Equal("bob.querystring", response.UserName);
        Assert.Equal([EnqueteRoles.AgentDouble], response.Roles);
        Assert.Equal(1, response.HabilitationLevel);
        Assert.Equal(["role:agent_double", "hab:0", "hab:1"], response.Groups);
    }

    [Fact]
    public async Task HubConnection_OutOfRangeHabilitation_ClampsToZeroAndOnlyHab0Group()
    {
        using var cts = new CancellationTokenSource(DefaultTimeout);
        var token = TestJwtTokenFactory.CreateValidToken(
            subject: "user-escalade-1",
            preferredUsername: "eve.escalade",
            roles: [],
            habilitation: "99");

        await using var connection = _factory.CreateHubConnection(token);
        await connection.StartAsync(cts.Token);

        var response = await connection.InvokeAsync<PingResponse>(
            nameof(IEnqueteHub.PingAsync),
            cts.Token);

        Assert.Equal("user-escalade-1", response.UserId);
        Assert.Equal("eve.escalade", response.UserName);
        Assert.Empty(response.Roles);
        Assert.Equal(0, response.HabilitationLevel);
        Assert.Equal(["hab:0"], response.Groups);
    }

    [Fact]
    public async Task MultiClientIsolation_GroupAndUserBroadcasts_DeliverStrictlyToAuthorizedClients()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var tokenClientA = TestJwtTokenFactory.CreateValidToken(
            subject: "user-enq-1",
            preferredUsername: "enqueteur.alpha",
            roles: [EnqueteRoles.Enqueteur],
            habilitation: "1");

        var tokenClientB = TestJwtTokenFactory.CreateValidToken(
            subject: "user-ad-1",
            preferredUsername: "agent.beta",
            roles: [EnqueteRoles.AgentDouble],
            habilitation: "2");

        await using var connectionA = _factory.CreateHubConnection(tokenClientA);
        await using var connectionB = _factory.CreateHubConnection(tokenClientB);

        var channelA = Channel.CreateUnbounded<ClueDto>();
        var channelB = Channel.CreateUnbounded<ClueDto>();

        using var subscriptionA = connectionA.On<ClueDto>(
            nameof(IEnqueteClient.ReceiveClue),
            clue => channelA.Writer.TryWrite(clue));
        using var subscriptionB = connectionB.On<ClueDto>(
            nameof(IEnqueteClient.ReceiveClue),
            clue => channelB.Writer.TryWrite(clue));

        await Task.WhenAll(
            connectionA.StartAsync(cts.Token),
            connectionB.StartAsync(cts.Token));

        await Task.WhenAll(
            connectionA.InvokeAsync<PingResponse>(nameof(IEnqueteHub.PingAsync), cts.Token),
            connectionB.InvokeAsync<PingResponse>(nameof(IEnqueteHub.PingAsync), cts.Token));

        var hubContext = _factory.Services.GetRequiredService<IHubContext<EnqueteHub, IEnqueteClient>>();
        var now = DateTimeOffset.UtcNow;

        var agentDoubleClue = new ClueDto(
            ClueId: "clue-role-agent-double",
            SessionId: "session-iso-1",
            Title: "Directive Agent Double",
            Content: "Confidentiel camp agent double.",
            Confidentiality: ConfidentialityLevel.SecretCamp,
            RequiredHabilitation: HabilitationLevel.Public,
            DiscoveredAtUtc: now);

        await hubContext.Clients
            .Group(EnqueteGroups.Role(GameRole.AgentDouble))
            .ReceiveClue(agentDoubleClue);

        var receivedByB1 = await channelB.Reader.ReadAsync(cts.Token).AsTask().WaitAsync(cts.Token);
        Assert.Equal(agentDoubleClue.ClueId, receivedByB1.ClueId);

        var secretHabClue = new ClueDto(
            ClueId: "clue-hab-secret",
            SessionId: "session-iso-1",
            Title: "Dossier Secret",
            Content: "Habilitation Secret (niveau 2) requise.",
            Confidentiality: ConfidentialityLevel.Confidentiel,
            RequiredHabilitation: HabilitationLevel.Secret,
            DiscoveredAtUtc: now);

        await hubContext.Clients
            .Group(HubGroupResolver.HabilitationGroup(HabilitationLevel.Secret))
            .ReceiveClue(secretHabClue);

        var receivedByB2 = await channelB.Reader.ReadAsync(cts.Token).AsTask().WaitAsync(cts.Token);
        Assert.Equal(secretHabClue.ClueId, receivedByB2.ClueId);

        var directUserClue = new ClueDto(
            ClueId: "clue-user-enq-1",
            SessionId: "session-iso-1",
            Title: "Transmission directe",
            Content: "Destiné uniquement à user-enq-1.",
            Confidentiality: ConfidentialityLevel.Restreint,
            RequiredHabilitation: HabilitationLevel.Confidentiel,
            DiscoveredAtUtc: now);

        await hubContext.Clients
            .User("user-enq-1")
            .ReceiveClue(directUserClue);

        var receivedByA = await channelA.Reader.ReadAsync(cts.Token).AsTask().WaitAsync(cts.Token);
        Assert.Equal(directUserClue.ClueId, receivedByA.ClueId);

        await Task.Delay(TimeSpan.FromMilliseconds(150), cts.Token);

        Assert.False(
            channelA.Reader.TryRead(out var unexpectedForA),
            $"Client A ne devait pas recevoir '{unexpectedForA?.ClueId}'.");
        Assert.False(
            channelB.Reader.TryRead(out var unexpectedForB),
            $"Client B ne devait pas recevoir '{unexpectedForB?.ClueId}'.");
    }
}
