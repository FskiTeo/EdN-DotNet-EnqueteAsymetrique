using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using Enquete.Server.Auth;
using Enquete.Server.Hubs;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Enquete.Tests.Auth;

public sealed class TokenExpirationRevocationTests
{
    private static readonly DateTimeOffset BaseUtcNow = new(2026, 12, 13, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void InMemoryTokenRevocationStore_RevokeToken_RevokesOnlyTargetedJtiAndPurgesExpired()
    {
        var timeProvider = new MutableTimeProvider(BaseUtcNow);
        var store = new InMemoryTokenRevocationStore(timeProvider);

        store.RevokeToken("jti-short", BaseUtcNow.AddMinutes(5));
        store.RevokeToken("jti-default-retention");

        Assert.True(store.IsTokenRevoked("jti-short", "user-1", BaseUtcNow));
        Assert.True(store.IsTokenRevoked("jti-default-retention", "user-1", BaseUtcNow));
        Assert.False(store.IsTokenRevoked("jti-other", "user-1", BaseUtcNow));

        // Avant expiration : aucune purge.
        timeProvider.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(0, store.PurgeExpiredEntries());
        Assert.True(store.IsTokenRevoked("jti-short", "user-1", BaseUtcNow));

        // À l'expiration de jti-short (5 min), il est purgé mais jti-default-retention (24h) reste actif.
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, store.PurgeExpiredEntries());
        Assert.False(store.IsTokenRevoked("jti-short", "user-1", BaseUtcNow));
        Assert.True(store.IsTokenRevoked("jti-default-retention", "user-1", BaseUtcNow));

        // Après 24h : jti-default-retention est purgé à son tour.
        timeProvider.SetUtcNow(BaseUtcNow.Add(InMemoryTokenRevocationStore.DefaultTokenRetention));
        Assert.Equal(1, store.PurgeExpiredEntries());
        Assert.False(store.IsTokenRevoked("jti-default-retention", "user-1", BaseUtcNow));
    }

    [Fact]
    public void InMemoryTokenRevocationStore_RevokeUser_RespectsIssuedAtCutoffAndMissingIat()
    {
        var timeProvider = new MutableTimeProvider(BaseUtcNow);
        var store = new InMemoryTokenRevocationStore(timeProvider);

        store.RevokeUser("user-1");

        // iat <= revokedBeforeUtc -> révoqué
        Assert.True(store.IsTokenRevoked("jti-1", "user-1", BaseUtcNow.AddSeconds(-10)));
        Assert.True(store.IsTokenRevoked("jti-2", "user-1", BaseUtcNow));

        // sans iat -> révoqué (fail-closed)
        Assert.True(store.IsTokenRevoked("jti-3", "user-1", issuedAtUtc: null));

        // iat > revokedBeforeUtc -> valide
        Assert.False(store.IsTokenRevoked("jti-4", "user-1", BaseUtcNow.AddSeconds(1)));

        // autre utilisateur -> non affecté
        Assert.False(store.IsTokenRevoked("jti-5", "user-2", BaseUtcNow.AddSeconds(-10)));
    }

    [Fact]
    public void TokenSessionValidator_ReadsClaimsAndEnforcesStatus()
    {
        var timeProvider = new MutableTimeProvider(BaseUtcNow);
        var store = new InMemoryTokenRevocationStore(timeProvider);

        var exp = BaseUtcNow.AddMinutes(10);
        var iat = BaseUtcNow.AddMinutes(-1);
        var nbf = BaseUtcNow.AddMinutes(-2);

        var validPrincipal = CreatePrincipal(
            userId: "user-1",
            jti: "jti-valid",
            expUnix: exp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            iatUnix: iat.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

        Assert.True(TokenSessionValidator.TryGetExpirationUtc(validPrincipal, out var parsedExp));
        Assert.Equal(exp, parsedExp);
        Assert.True(TokenSessionValidator.TryGetIssuedAtUtc(validPrincipal, out var parsedIat));
        Assert.Equal(iat, parsedIat);
        Assert.Equal("jti-valid", TokenSessionValidator.GetTokenId(validPrincipal));
        Assert.Equal(TokenSessionStatus.Valid, TokenSessionValidator.Validate(validPrincipal, timeProvider, store));

        // Repli sur nbf si iat absent
        var nbfFallbackPrincipal = CreatePrincipal(
            userId: "user-1",
            jti: "jti-nbf",
            expUnix: exp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            nbfUnix: nbf.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        Assert.True(TokenSessionValidator.TryGetIssuedAtUtc(nbfFallbackPrincipal, out var parsedNbf));
        Assert.Equal(nbf, parsedNbf);

        // MissingIdentity (null, non authentifié, sans sub)
        Assert.Equal(TokenSessionStatus.MissingIdentity, TokenSessionValidator.Validate(null, timeProvider, store));
        Assert.Equal(
            TokenSessionStatus.MissingIdentity,
            TokenSessionValidator.Validate(new ClaimsPrincipal(new ClaimsIdentity()), timeProvider, store));
        Assert.Equal(
            TokenSessionStatus.MissingIdentity,
            TokenSessionValidator.Validate(
                CreatePrincipal(userId: null, jti: "jti-no-sub", expUnix: exp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
                timeProvider,
                store));

        // Expired (exp absent, malformé, égal à now, ou passé)
        Assert.Equal(
            TokenSessionStatus.Expired,
            TokenSessionValidator.Validate(CreatePrincipal(userId: "user-1", jti: "jti-no-exp"), timeProvider, store));
        Assert.Equal(
            TokenSessionStatus.Expired,
            TokenSessionValidator.Validate(CreatePrincipal(userId: "user-1", jti: "jti-bad-exp", expUnix: "abc"), timeProvider, store));
        Assert.Equal(
            TokenSessionStatus.Expired,
            TokenSessionValidator.Validate(
                CreatePrincipal(userId: "user-1", jti: "jti-eq", expUnix: BaseUtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
                timeProvider,
                store));

        timeProvider.SetUtcNow(exp);
        Assert.Equal(TokenSessionStatus.Expired, TokenSessionValidator.Validate(validPrincipal, timeProvider, store));

        // Revoked (par jti ou par userId)
        timeProvider.SetUtcNow(BaseUtcNow);
        store.RevokeToken("jti-valid", exp);
        Assert.Equal(TokenSessionStatus.Revoked, TokenSessionValidator.Validate(validPrincipal, timeProvider, store));

        var otherPrincipal = CreatePrincipal(
            userId: "user-2",
            jti: "jti-user2",
            expUnix: exp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            iatUnix: BaseUtcNow.AddSeconds(-5).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        store.RevokeUser("user-2", BaseUtcNow);
        Assert.Equal(TokenSessionStatus.Revoked, TokenSessionValidator.Validate(otherPrincipal, timeProvider, store));
    }

    [Fact]
    public void ActiveConnectionTokenMonitor_SweepDisconnectsOnlyInvalidConnectionsAndSurvivesAbortExceptions()
    {
        var timeProvider = new MutableTimeProvider(BaseUtcNow);
        var store = new InMemoryTokenRevocationStore(timeProvider);
        var monitor = new ActiveConnectionTokenMonitor(
            timeProvider,
            store,
            NullLogger<ActiveConnectionTokenMonitor>.Instance);

        var throwingAborted = false;
        var expiredAborted = false;
        var revokedAborted = false;
        var validAborted = false;
        var unregisteredAborted = false;

        var expiredUser = CreatePrincipal(
            "u-exp",
            "jti-exp",
            BaseUtcNow.AddMinutes(1).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        var revokedUser = CreatePrincipal(
            "u-rev",
            "jti-rev",
            BaseUtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        var validUser = CreatePrincipal(
            "u-ok",
            "jti-ok",
            BaseUtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

        monitor.Register("conn-throws", expiredUser, () =>
        {
            throwingAborted = true;
            throw new InvalidOperationException("Transport déjà fermé.");
        });
        monitor.Register("conn-exp", expiredUser, () => expiredAborted = true);
        monitor.Register("conn-rev", revokedUser, () => revokedAborted = true);
        monitor.Register("conn-ok", validUser, () => validAborted = true);
        monitor.Register("conn-unreg", expiredUser, () => unregisteredAborted = true);
        monitor.Unregister("conn-unreg");

        timeProvider.Advance(TimeSpan.FromMinutes(2));
        store.RevokeToken("jti-rev", BaseUtcNow.AddMinutes(10));

        var interrupted = monitor.SweepExpiredOrRevokedConnections();

        Assert.Equal(2, interrupted);
        Assert.True(throwingAborted);
        Assert.True(expiredAborted);
        Assert.True(revokedAborted);
        Assert.False(validAborted);
        Assert.False(unregisteredAborted);

        // Les connexions déjà balayées ne sont pas retraitées ; la connexion valide reste suivie.
        Assert.Equal(0, monitor.SweepExpiredOrRevokedConnections());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-50)]
    public void TokenSessionMonitorService_InvalidSweepInterval_ThrowsArgumentOutOfRangeException(int milliseconds)
    {
        var timeProvider = TimeProvider.System;
        var store = new InMemoryTokenRevocationStore(timeProvider);
        var monitor = new ActiveConnectionTokenMonitor(timeProvider, store);
        var options = Options.Create(new TokenSessionMonitorOptions
        {
            SweepInterval = TimeSpan.FromMilliseconds(milliseconds)
        });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new TokenSessionMonitorService(
                monitor,
                store,
                timeProvider,
                options,
                NullLogger<TokenSessionMonitorService>.Instance));
    }

    [Fact]
    public async Task TokenSessionMonitorService_PeriodicallySweepsAndPurgesSurvivesExceptionsAndStopsCleanly()
    {
        var targetReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stubMonitor = new StubConnectionMonitor(throwOnCallNumber: 1, targetCalls: 3, targetReached);
        var stubStore = new StubRevocationStore();

        using var service = new TokenSessionMonitorService(
            stubMonitor,
            stubStore,
            TimeProvider.System,
            Options.Create(new TokenSessionMonitorOptions { SweepInterval = TimeSpan.FromMilliseconds(15) }),
            NullLogger<TokenSessionMonitorService>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await service.StartAsync(cts.Token);

        await targetReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(stubMonitor.CallCount >= 3);
        Assert.True(stubStore.PurgeCount >= 2);

        await service.StopAsync(CancellationToken.None);
        var countAtStop = stubMonitor.CallCount;
        await Task.Delay(TimeSpan.FromMilliseconds(60));
        Assert.Equal(countAtStop, stubMonitor.CallCount);
    }

    [Fact]
    public async Task TokenValidationHubFilter_OnConnectedAndInvoke_EnforcesTokenStatus()
    {
        var timeProvider = new MutableTimeProvider(BaseUtcNow);
        var store = new InMemoryTokenRevocationStore(timeProvider);
        var monitor = new ActiveConnectionTokenMonitor(timeProvider, store);
        var filter = new TokenValidationHubFilter(
            timeProvider,
            store,
            monitor,
            NullLogger<TokenValidationHubFilter>.Instance);

        using var services = new ServiceCollection().BuildServiceProvider();
        var hub = new DummyHub();
        var methodInfo = typeof(DummyHub).GetMethod(nameof(DummyHub.EchoAsync))!;

        // 1. Connexion valide -> next appelé et connexion enregistrée
        var validPrincipal = CreatePrincipal(
            "user-1",
            "jti-1",
            BaseUtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            BaseUtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        var validCtx = new TestHubCallerContext("conn-valid", validPrincipal);
        var connectNextCalled = false;

        await filter.OnConnectedAsync(
            new HubLifetimeContext(validCtx, services, hub),
            _ =>
            {
                connectNextCalled = true;
                return Task.CompletedTask;
            });

        Assert.True(connectNextCalled);
        Assert.False(validCtx.Aborted);

        // Invoke valide -> passe
        var invokeResult = await filter.InvokeMethodAsync(
            new HubInvocationContext(validCtx, services, hub, methodInfo, []),
            _ => new ValueTask<object?>("ok"));
        Assert.Equal("ok", invokeResult);

        // 2. Expiration en cours de session -> Invoke refusé avec HubException et Abort()
        timeProvider.Advance(TimeSpan.FromMinutes(6));
        var expiredEx = await Assert.ThrowsAsync<HubException>(async () =>
            await filter.InvokeMethodAsync(
                new HubInvocationContext(validCtx, services, hub, methodInfo, []),
                _ => new ValueTask<object?>("never")));
        Assert.Contains("expiré", expiredEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(validCtx.Aborted);

        // 3. OnConnectedAsync avec jeton expiré -> Abort() sans appeler next
        var expiredConnectCtx = new TestHubCallerContext("conn-exp", validPrincipal);
        var expiredNextCalled = false;
        await filter.OnConnectedAsync(
            new HubLifetimeContext(expiredConnectCtx, services, hub),
            _ =>
            {
                expiredNextCalled = true;
                return Task.CompletedTask;
            });
        Assert.False(expiredNextCalled);
        Assert.True(expiredConnectCtx.Aborted);

        // 4. OnConnectedAsync et Invoke avec jeton révoqué
        timeProvider.SetUtcNow(BaseUtcNow);
        var revokedPrincipal = CreatePrincipal(
            "user-2",
            "jti-rev",
            BaseUtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            BaseUtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        store.RevokeToken("jti-rev", BaseUtcNow.AddMinutes(5));

        var revokedConnectCtx = new TestHubCallerContext("conn-rev-connect", revokedPrincipal);
        var revokedConnectNextCalled = false;
        await filter.OnConnectedAsync(
            new HubLifetimeContext(revokedConnectCtx, services, hub),
            _ =>
            {
                revokedConnectNextCalled = true;
                return Task.CompletedTask;
            });
        Assert.False(revokedConnectNextCalled);
        Assert.True(revokedConnectCtx.Aborted);

        var revokedInvokeCtx = new TestHubCallerContext("conn-rev-invoke", revokedPrincipal);
        var revokedEx = await Assert.ThrowsAsync<HubException>(async () =>
            await filter.InvokeMethodAsync(
                new HubInvocationContext(revokedInvokeCtx, services, hub, methodInfo, []),
                _ => new ValueTask<object?>("never")));
        Assert.Contains("révoquée", revokedEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(revokedInvokeCtx.Aborted);
    }

    private static ClaimsPrincipal CreatePrincipal(
        string? userId,
        string? jti,
        string? expUnix = null,
        string? iatUnix = null,
        string? nbfUnix = null)
    {
        var claims = new List<Claim>();
        if (userId is not null)
        {
            claims.Add(new Claim(KeycloakClaimsTransformation.SubjectClaimType, userId));
        }

        if (jti is not null)
        {
            claims.Add(new Claim(TokenSessionValidator.TokenIdClaimType, jti));
        }

        if (expUnix is not null)
        {
            claims.Add(new Claim(TokenSessionValidator.ExpirationClaimType, expUnix));
        }

        if (iatUnix is not null)
        {
            claims.Add(new Claim(TokenSessionValidator.IssuedAtClaimType, iatUnix));
        }

        if (nbfUnix is not null)
        {
            claims.Add(new Claim(TokenSessionValidator.NotBeforeClaimType, nbfUnix));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Bearer"));
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class StubConnectionMonitor(
        int throwOnCallNumber,
        int targetCalls,
        TaskCompletionSource targetReached) : IActiveConnectionTokenMonitor
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public void Register(string connectionId, ClaimsPrincipal user, Action abortConnection) { }
        public void Unregister(string connectionId) { }

        public int SweepExpiredOrRevokedConnections()
        {
            var current = Interlocked.Increment(ref _callCount);
            if (current >= targetCalls)
            {
                targetReached.TrySetResult();
            }

            if (current == throwOnCallNumber)
            {
                throw new InvalidOperationException("Erreur simulée pendant le sweep.");
            }

            return 0;
        }
    }

    private sealed class StubRevocationStore : ITokenRevocationStore
    {
        private int _purgeCount;
        public int PurgeCount => Volatile.Read(ref _purgeCount);

        public void RevokeToken(string jti, DateTimeOffset? expiresAtUtc = null) { }
        public void RevokeUser(string userId, DateTimeOffset? revokedBeforeUtc = null) { }
        public bool IsTokenRevoked(string? jti, string? userId, DateTimeOffset? issuedAtUtc = null) => false;

        public int PurgeExpiredEntries()
        {
            Interlocked.Increment(ref _purgeCount);
            return 0;
        }
    }

    private sealed class DummyHub : Hub
    {
        public Task<string> EchoAsync() => Task.FromResult("ok");
    }

    private sealed class TestHubCallerContext(string connectionId, ClaimsPrincipal? user) : HubCallerContext
    {
        private readonly CancellationTokenSource _cts = new();

        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => user?.GetUserId();
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => _cts.Token;
        public bool Aborted { get; private set; }

        public override void Abort()
        {
            Aborted = true;
            _cts.Cancel();
        }
    }
}
