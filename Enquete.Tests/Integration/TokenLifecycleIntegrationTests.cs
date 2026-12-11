using System.IdentityModel.Tokens.Jwt;
using System.Net;
using Enquete.Server.Auth;
using Enquete.Shared.Constants;
using Enquete.Shared.Contracts;
using Enquete.Shared.Dtos;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Enquete.Tests.Integration;

public sealed class TokenLifecycleIntegrationTests
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ActiveSession_WhenTokenExpiresMidSession_NextInvokeFailsAndClosesConnection()
    {
        using var cts = new CancellationTokenSource(DefaultTimeout);
        using var factory = new TokenLifecycleWebApplicationFactory();

        var token = TestJwtTokenFactory.CreateValidToken(
            subject: "user-exp-1",
            preferredUsername: "alice.exp",
            roles: [EnqueteRoles.Enqueteur],
            habilitation: "1",
            lifetime: TimeSpan.FromMinutes(5),
            issuedAt: factory.TimeProvider.GetUtcNow());

        await using var connection = factory.CreateHubConnection(token);
        var closedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closedTcs.TrySetResult();
            return Task.CompletedTask;
        };

        await connection.StartAsync(cts.Token);

        var initialPing = await connection.InvokeAsync<PingResponse>(
            nameof(IEnqueteHub.PingAsync),
            cts.Token);
        Assert.Equal("user-exp-1", initialPing.UserId);

        factory.TimeProvider.Advance(TimeSpan.FromMinutes(10));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            connection.InvokeAsync<PingResponse>(nameof(IEnqueteHub.PingAsync), cts.Token));

        await closedTcs.Task.WaitAsync(cts.Token);
        Assert.Equal(HubConnectionState.Disconnected, connection.State);
    }

    [Fact]
    public async Task ActiveSession_WhenJtiRevoked_NextInvokeFailsAndHandshakeReturnsUnauthorized()
    {
        using var cts = new CancellationTokenSource(DefaultTimeout);
        using var factory = new TokenLifecycleWebApplicationFactory();

        var token = TestJwtTokenFactory.CreateValidToken(
            subject: "user-rev-jti",
            preferredUsername: "bob.revoked",
            roles: [EnqueteRoles.Analyste],
            habilitation: "2",
            lifetime: TimeSpan.FromMinutes(10),
            issuedAt: factory.TimeProvider.GetUtcNow());

        var jti = new JwtSecurityTokenHandler().ReadJwtToken(token).Id;
        Assert.False(string.IsNullOrWhiteSpace(jti));

        await using var connection = factory.CreateHubConnection(token);
        var closedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closedTcs.TrySetResult();
            return Task.CompletedTask;
        };

        await connection.StartAsync(cts.Token);

        var initialPing = await connection.InvokeAsync<PingResponse>(
            nameof(IEnqueteHub.PingAsync),
            cts.Token);
        Assert.Equal("user-rev-jti", initialPing.UserId);

        var revocationStore = factory.Services.GetRequiredService<ITokenRevocationStore>();
        revocationStore.RevokeToken(jti, factory.TimeProvider.GetUtcNow().AddMinutes(10));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            connection.InvokeAsync<PingResponse>(nameof(IEnqueteHub.PingAsync), cts.Token));

        await closedTcs.Task.WaitAsync(cts.Token);
        Assert.Equal(HubConnectionState.Disconnected, connection.State);

        await using var rejectedConnection = factory.CreateHubConnection(token);
        var handshakeException = await Assert.ThrowsAsync<HttpRequestException>(() =>
            rejectedConnection.StartAsync(cts.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, handshakeException.StatusCode);
    }

    [Fact]
    public async Task PassiveSession_WhenUserRevokedAndSwept_IsDisconnectedAndOnlyNewerTokenCanConnect()
    {
        using var cts = new CancellationTokenSource(DefaultTimeout);
        using var factory = new TokenLifecycleWebApplicationFactory();

        var t0 = factory.TimeProvider.GetUtcNow();
        var oldToken = TestJwtTokenFactory.CreateValidToken(
            subject: "user-rev-all",
            preferredUsername: "claire.passive",
            roles: [EnqueteRoles.Enqueteur],
            habilitation: "1",
            lifetime: TimeSpan.FromMinutes(10),
            issuedAt: t0.AddSeconds(-5));

        await using var passiveConnection = factory.CreateHubConnection(oldToken);
        var closedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        passiveConnection.Closed += _ =>
        {
            closedTcs.TrySetResult();
            return Task.CompletedTask;
        };

        await passiveConnection.StartAsync(cts.Token);

        var revocationStore = factory.Services.GetRequiredService<ITokenRevocationStore>();
        var connectionMonitor = factory.Services.GetRequiredService<IActiveConnectionTokenMonitor>();

        revocationStore.RevokeUser("user-rev-all");
        var sweptCount = connectionMonitor.SweepExpiredOrRevokedConnections();
        Assert.Equal(1, sweptCount);

        await closedTcs.Task.WaitAsync(cts.Token);
        Assert.Equal(HubConnectionState.Disconnected, passiveConnection.State);

        await using var oldReconnect = factory.CreateHubConnection(oldToken);
        var oldReconnectException = await Assert.ThrowsAsync<HttpRequestException>(() =>
            oldReconnect.StartAsync(cts.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, oldReconnectException.StatusCode);

        factory.TimeProvider.Advance(TimeSpan.FromSeconds(5));
        var newToken = TestJwtTokenFactory.CreateValidToken(
            subject: "user-rev-all",
            preferredUsername: "claire.passive",
            roles: [EnqueteRoles.Enqueteur],
            habilitation: "1",
            lifetime: TimeSpan.FromMinutes(10),
            issuedAt: factory.TimeProvider.GetUtcNow());

        var handler = new JwtSecurityTokenHandler();
        Assert.NotEqual(handler.ReadJwtToken(oldToken).Id, handler.ReadJwtToken(newToken).Id);

        await using var newConnection = factory.CreateHubConnection(newToken);
        await newConnection.StartAsync(cts.Token);

        var ping = await newConnection.InvokeAsync<PingResponse>(
            nameof(IEnqueteHub.PingAsync),
            cts.Token);
        Assert.Equal("user-rev-all", ping.UserId);
    }

    public sealed class TokenLifecycleWebApplicationFactory : EnqueteWebApplicationFactory
    {
        public MutableTimeProvider TimeProvider { get; } = new(DateTimeOffset.UtcNow);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(TimeProvider);
                services.Configure<TokenSessionMonitorOptions>(options =>
                    options.SweepInterval = TimeSpan.FromHours(1));
            });
        }
    }

    public sealed class MutableTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
