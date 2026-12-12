using System.Net;
using System.Text.RegularExpressions;
using Enquete.Shared.Constants;
using Enquete.Shared.Contracts;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace Enquete.Client.Services;

/// <summary>
/// Client SignalR encapsulant <see cref="HubConnection"/> avec authentification par jeton OIDC et reconnexion automatique.
/// </summary>
public sealed partial class EnqueteHubClient : IAsyncDisposable
{
    private static readonly TimeSpan TokenRefreshLeadTime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MinTokenRefreshDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxTokenRefreshDelay = TimeSpan.FromHours(1);

    private readonly IAccessTokenProvider _accessTokenProvider;
    private readonly ILogger<EnqueteHubClient> _logger;
    private readonly Uri _hubUri;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly List<IDisposable> _hubSubscriptions = [];

    private HubConnection? _hubConnection;
    private CancellationTokenSource? _tokenRefreshCts;
    private HubConnectionStatus _status = HubConnectionStatus.Disconnected;
    private string? _lastError;
    private bool _requiresReauthentication;
    private int _reconnectAttempt;
    private TimeSpan? _nextRetryDelay;
    private DateTimeOffset? _tokenExpiresAtUtc;
    private int _disposed;

    public EnqueteHubClient(
        IAccessTokenProvider accessTokenProvider,
        IConfiguration configuration,
        ILogger<EnqueteHubClient> logger)
    {
        _accessTokenProvider = accessTokenProvider ?? throw new ArgumentNullException(nameof(accessTokenProvider));
        ArgumentNullException.ThrowIfNull(configuration);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hubUri = BuildHubUri(configuration);
    }

    public HubConnectionStatus Status
    {
        get
        {
            lock (_stateLock)
            {
                return _status;
            }
        }
    }

    public string? LastError
    {
        get
        {
            lock (_stateLock)
            {
                return _lastError;
            }
        }
    }

    public bool RequiresReauthentication
    {
        get
        {
            lock (_stateLock)
            {
                return _requiresReauthentication;
            }
        }
    }

    public int ReconnectAttempt
    {
        get
        {
            lock (_stateLock)
            {
                return _reconnectAttempt;
            }
        }
    }

    public TimeSpan? NextRetryDelay
    {
        get
        {
            lock (_stateLock)
            {
                return _nextRetryDelay;
            }
        }
    }

    public DateTimeOffset? TokenExpiresAtUtc
    {
        get
        {
            lock (_stateLock)
            {
                return _tokenExpiresAtUtc;
            }
        }
    }

    public event Action<HubConnectionStatus>? StatusChanged;

    public event Action? StateChanged;

    public event Action<string?>? Reconnected;

    public event Action<SessionLobbyStateDto>? LobbyStateReceived;

    public event Action<string, GamePhase>? PhaseChangedReceived;

    public event Action<GameSnapshotDto>? SnapshotReceived;

    public event Action<ClueDto>? ClueReceived;

    public event Action<GameEventDto>? EventReceived;

    public event Action<TimerTickDto>? TimerTickReceived;

    public event Action<DebriefingDto>? DebriefingReceived;

    public event Action<string, string>? SessionErrorReceived;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_hubConnection is { State: HubConnectionState.Connected })
            {
                UpdateState(
                    HubConnectionStatus.Connected,
                    clearError: true,
                    resetReconnectState: true,
                    requiresReauthentication: false);
                return;
            }

            if (_hubConnection is null)
            {
                _hubConnection = CreateHubConnection();
            }
            else if (_hubConnection.State != HubConnectionState.Disconnected)
            {
                await _hubConnection.StopAsync(cancellationToken);
            }

            UpdateState(
                HubConnectionStatus.Connecting,
                clearError: true,
                resetReconnectState: true,
                requiresReauthentication: false);
            await _hubConnection.StartAsync(cancellationToken);
            UpdateState(
                HubConnectionStatus.Connected,
                clearError: true,
                resetReconnectState: true,
                requiresReauthentication: false);
            _logger.LogInformation("Connexion SignalR établie vers {HubUri}.", _hubUri);
        }
        catch (Exception ex)
        {
            CancelTokenRefresh();
            var requiresReauth = RequiresReauthentication || IsAuthenticationFailure(ex);
            var error = FormatErrorMessage(ex);
            UpdateState(
                HubConnectionStatus.Disconnected,
                error: error,
                resetReconnectState: true,
                requiresReauthentication: requiresReauth ? true : null);
            _logger.LogWarning("Échec de connexion au Hub SignalR : {Error}", error);
            throw;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            CancelTokenRefresh();

            if (_hubConnection is not null && _hubConnection.State != HubConnectionState.Disconnected)
            {
                await _hubConnection.StopAsync(cancellationToken);
            }

            UpdateState(HubConnectionStatus.Disconnected, clearError: true, resetReconnectState: true);
            _logger.LogInformation("Connexion SignalR fermée.");
        }
        catch (Exception ex)
        {
            var error = FormatErrorMessage(ex);
            UpdateState(HubConnectionStatus.Disconnected, error: error, resetReconnectState: true);
            _logger.LogWarning("Erreur lors de la déconnexion du Hub SignalR : {Error}", error);
            throw;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<PingResponse> PingAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var connection = Volatile.Read(ref _hubConnection);
        if (connection is null || connection.State != HubConnectionState.Connected)
        {
            const string notConnectedError = "La connexion SignalR n'est pas établie.";
            UpdateState(Status, error: notConnectedError);
            throw new InvalidOperationException(notConnectedError);
        }

        try
        {
            var response = await connection.InvokeAsync<PingResponse>(nameof(IEnqueteHub.PingAsync), cancellationToken);
            ClearError();
            return response;
        }
        catch (Exception ex)
        {
            var error = FormatErrorMessage(ex);
            bool changed;
            lock (_stateLock)
            {
                changed = !string.Equals(_lastError, error, StringComparison.Ordinal);
                _lastError = error;
            }

            _logger.LogWarning("Échec du ping SignalR : {Error}", error);
            if (changed)
            {
                StateChanged?.Invoke();
            }

            throw;
        }
    }

    public Task<IReadOnlyList<ScenarioSummaryDto>> ListScenariosAsync(CancellationToken cancellationToken = default)
    {
        return InvokeHubAsync(
            connection => connection.InvokeAsync<IReadOnlyList<ScenarioSummaryDto>>(
                nameof(IEnqueteHub.ListScenariosAsync),
                cancellationToken),
            nameof(IEnqueteHub.ListScenariosAsync),
            cancellationToken);
    }

    public Task<IReadOnlyList<SessionSummaryDto>> ListSessionsAsync(CancellationToken cancellationToken = default)
    {
        return InvokeHubAsync(
            connection => connection.InvokeAsync<IReadOnlyList<SessionSummaryDto>>(
                nameof(IEnqueteHub.ListSessionsAsync),
                cancellationToken),
            nameof(IEnqueteHub.ListSessionsAsync),
            cancellationToken);
    }

    public Task<SessionLobbyStateDto> CreateSessionAsync(string scenarioId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scenarioId);
        var normalizedScenarioId = scenarioId.Trim();

        return InvokeHubAsync(
            connection => connection.InvokeAsync<SessionLobbyStateDto>(
                nameof(IEnqueteHub.CreateSessionAsync),
                new CreateSessionRequest(normalizedScenarioId),
                cancellationToken),
            nameof(IEnqueteHub.CreateSessionAsync),
            cancellationToken);
    }

    public Task<SessionLobbyStateDto> JoinSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var normalizedSessionId = sessionId.Trim();

        return InvokeHubAsync(
            connection => connection.InvokeAsync<SessionLobbyStateDto>(
                nameof(IEnqueteHub.JoinSessionAsync),
                normalizedSessionId,
                cancellationToken),
            nameof(IEnqueteHub.JoinSessionAsync),
            cancellationToken);
    }

    public Task LeaveSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var normalizedSessionId = sessionId.Trim();

        return InvokeHubAsync(
            connection => connection.InvokeAsync(
                nameof(IEnqueteHub.LeaveSessionAsync),
                normalizedSessionId,
                cancellationToken),
            nameof(IEnqueteHub.LeaveSessionAsync),
            cancellationToken);
    }

    public Task StartSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var normalizedSessionId = sessionId.Trim();

        return InvokeHubAsync(
            connection => connection.InvokeAsync(
                nameof(IEnqueteHub.StartSessionAsync),
                normalizedSessionId,
                cancellationToken),
            nameof(IEnqueteHub.StartSessionAsync),
            cancellationToken);
    }

    public Task<GameSnapshotDto> RequestSnapshotAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var normalizedSessionId = sessionId.Trim();

        return InvokeHubAsync(
            connection => connection.InvokeAsync<GameSnapshotDto>(
                nameof(IEnqueteHub.RequestSnapshotAsync),
                normalizedSessionId,
                cancellationToken),
            nameof(IEnqueteHub.RequestSnapshotAsync),
            cancellationToken);
    }

    public Task<DebriefingDto?> RequestDebriefingAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var normalizedSessionId = sessionId.Trim();

        return InvokeHubAsync(
            connection => connection.InvokeAsync<DebriefingDto?>(
                nameof(IEnqueteHub.RequestDebriefingAsync),
                normalizedSessionId,
                cancellationToken),
            nameof(IEnqueteHub.RequestDebriefingAsync),
            cancellationToken);
    }

    public Task<ActionResultDto> InspecterAsync(string sessionId, string targetId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);

        var request = new InspectRequest(sessionId.Trim(), targetId.Trim());

        return InvokeHubAsync(
            connection => connection.InvokeAsync<ActionResultDto>(
                nameof(IEnqueteHub.InspecterAsync),
                request,
                cancellationToken),
            nameof(IEnqueteHub.InspecterAsync),
            cancellationToken);
    }

    public Task<ActionResultDto> TransmettreIndiceAsync(
        string sessionId,
        string clueId,
        string targetUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clueId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetUserId);

        var request = new TransmitClueRequest(sessionId.Trim(), clueId.Trim(), targetUserId.Trim());

        return InvokeHubAsync(
            connection => connection.InvokeAsync<ActionResultDto>(
                nameof(IEnqueteHub.TransmettreIndiceAsync),
                request,
                cancellationToken),
            nameof(IEnqueteHub.TransmettreIndiceAsync),
            cancellationToken);
    }

    public Task<ActionResultDto> AccuserAsync(
        string sessionId,
        string suspectId,
        string? motive = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(suspectId);

        var normalizedMotive = string.IsNullOrWhiteSpace(motive) ? null : motive.Trim();
        var request = new AccuseRequest(sessionId.Trim(), suspectId.Trim(), normalizedMotive);

        return InvokeHubAsync(
            connection => connection.InvokeAsync<ActionResultDto>(
                nameof(IEnqueteHub.AccuserAsync),
                request,
                cancellationToken),
            nameof(IEnqueteHub.AccuserAsync),
            cancellationToken);
    }

    public Task<ActionResultDto> SaboterAsync(string sessionId, string targetId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);

        var request = new SabotageRequest(sessionId.Trim(), targetId.Trim());

        return InvokeHubAsync(
            connection => connection.InvokeAsync<ActionResultDto>(
                nameof(IEnqueteHub.SaboterAsync),
                request,
                cancellationToken),
            nameof(IEnqueteHub.SaboterAsync),
            cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelTokenRefresh();

        await _connectionLock.WaitAsync();
        try
        {
            DisposeHubSubscriptions();

            if (_hubConnection is not null)
            {
                _hubConnection.Reconnecting -= OnReconnectingAsync;
                _hubConnection.Reconnected -= OnReconnectedAsync;
                _hubConnection.Closed -= OnClosedAsync;

                await _hubConnection.DisposeAsync();
                _hubConnection = null;
            }

            UpdateState(HubConnectionStatus.Disconnected, clearError: true, resetReconnectState: true);
        }
        finally
        {
            _connectionLock.Release();
            _connectionLock.Dispose();
        }
    }

    private HubConnection CreateHubConnection()
    {
        DisposeHubSubscriptions();

        var connection = new HubConnectionBuilder()
            .WithUrl(_hubUri, options =>
            {
                options.AccessTokenProvider = RequestAccessTokenAsync;
            })
            .WithAutomaticReconnect(new EnqueteRetryPolicy(
                retryContext =>
                    RequiresReauthentication ||
                    Volatile.Read(ref _disposed) != 0 ||
                    HandleRetryFailureRequiresReauth(retryContext.RetryReason),
                HandleRetryScheduled))
            .Build();

        connection.Reconnecting += OnReconnectingAsync;
        connection.Reconnected += OnReconnectedAsync;
        connection.Closed += OnClosedAsync;

        _hubSubscriptions.Add(connection.On<SessionLobbyStateDto>(
            nameof(IEnqueteClient.ReceiveLobbyState),
            lobbyState =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    LobbyStateReceived?.Invoke(lobbyState);
                }
            }));

        _hubSubscriptions.Add(connection.On<string, GamePhase>(
            nameof(IEnqueteClient.ReceivePhaseChanged),
            (sessionId, newPhase) =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    PhaseChangedReceived?.Invoke(sessionId, newPhase);
                }
            }));

        _hubSubscriptions.Add(connection.On<GameSnapshotDto>(
            nameof(IEnqueteClient.ReceiveSnapshot),
            snapshot =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    SnapshotReceived?.Invoke(snapshot);
                }
            }));

        _hubSubscriptions.Add(connection.On<ClueDto>(
            nameof(IEnqueteClient.ReceiveClue),
            clue =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    ClueReceived?.Invoke(clue);
                }
            }));

        _hubSubscriptions.Add(connection.On<GameEventDto>(
            nameof(IEnqueteClient.ReceiveEvent),
            gameEvent =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    EventReceived?.Invoke(gameEvent);
                }
            }));

        _hubSubscriptions.Add(connection.On<TimerTickDto>(
            nameof(IEnqueteClient.ReceiveTimerTick),
            timerTick =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    TimerTickReceived?.Invoke(timerTick);
                }
            }));

        _hubSubscriptions.Add(connection.On<DebriefingDto>(
            nameof(IEnqueteClient.ReceiveDebriefing),
            debriefing =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    DebriefingReceived?.Invoke(debriefing);
                }
            }));

        _hubSubscriptions.Add(connection.On<string, string>(
            nameof(IEnqueteClient.ReceiveSessionError),
            (sessionId, message) =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    SessionErrorReceived?.Invoke(sessionId, SanitizeMessage(message));
                }
            }));

        return connection;
    }

    private void DisposeHubSubscriptions()
    {
        foreach (var subscription in _hubSubscriptions)
        {
            subscription.Dispose();
        }

        _hubSubscriptions.Clear();
    }

    private HubConnection EnsureConnected()
    {
        var connection = Volatile.Read(ref _hubConnection);
        if (connection is null || connection.State != HubConnectionState.Connected)
        {
            const string notConnectedError = "La connexion SignalR n'est pas établie.";
            UpdateState(Status, error: notConnectedError);
            throw new InvalidOperationException(notConnectedError);
        }

        return connection;
    }

    private async Task<TResult> InvokeHubAsync<TResult>(
        Func<HubConnection, Task<TResult>> invocation,
        string operationName,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        var connection = EnsureConnected();

        try
        {
            var result = await invocation(connection);
            ClearError();
            return result;
        }
        catch (Exception ex)
        {
            RecordOperationError(operationName, ex);
            throw;
        }
    }

    private async Task InvokeHubAsync(
        Func<HubConnection, Task> invocation,
        string operationName,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        var connection = EnsureConnected();

        try
        {
            await invocation(connection);
            ClearError();
        }
        catch (Exception ex)
        {
            RecordOperationError(operationName, ex);
            throw;
        }
    }

    private void ClearError()
    {
        bool changed;
        lock (_stateLock)
        {
            changed = _lastError is not null;
            _lastError = null;
        }

        if (changed)
        {
            StateChanged?.Invoke();
        }
    }

    private void RecordOperationError(string operationName, Exception ex)
    {
        var error = FormatErrorMessage(ex);
        bool changed;
        lock (_stateLock)
        {
            changed = !string.Equals(_lastError, error, StringComparison.Ordinal);
            _lastError = error;
        }

        _logger.LogWarning("Échec de l'opération SignalR {OperationName} : {Error}", operationName, error);
        if (changed)
        {
            StateChanged?.Invoke();
        }
    }

    private async Task<string?> RequestAccessTokenAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        var result = await _accessTokenProvider.RequestAccessToken();
        if (result.TryGetToken(out var token) && !string.IsNullOrWhiteSpace(token.Value))
        {
            var expiresAtUtc = token.Expires.ToUniversalTime();
            bool stateChanged;
            lock (_stateLock)
            {
                stateChanged = _tokenExpiresAtUtc != expiresAtUtc || _requiresReauthentication;
                _tokenExpiresAtUtc = expiresAtUtc;
                _requiresReauthentication = false;
            }

            if (stateChanged)
            {
                StateChanged?.Invoke();
            }

            ScheduleTokenRefresh(expiresAtUtc);
            return token.Value;
        }

        _logger.LogWarning("Jeton d'accès OIDC non disponible pour SignalR (statut : {TokenStatus}).", result.Status);

        if (result.Status == AccessTokenResultStatus.RequiresRedirect)
        {
            const string reauthMessage = "Votre session Keycloak a expiré. Veuillez vous reconnecter.";
            lock (_stateLock)
            {
                _requiresReauthentication = true;
                _lastError = reauthMessage;
            }

            StateChanged?.Invoke();
            throw new InvalidOperationException(reauthMessage);
        }

        throw new InvalidOperationException("Impossible d'obtenir un jeton d'accès OIDC valide pour SignalR.");
    }

    private void ScheduleTokenRefresh(DateTimeOffset expiresAtUtc)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var delay = CalculateTokenRefreshDelay(expiresAtUtc);
        var newCts = new CancellationTokenSource();
        var ct = newCts.Token;
        CancellationTokenSource? previousCts;

        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                newCts.Dispose();
                return;
            }

            previousCts = _tokenRefreshCts;
            _tokenRefreshCts = newCts;
        }

        if (previousCts is not null)
        {
            try
            {
                previousCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                previousCts.Dispose();
            }
        }

        _ = RunScheduledTokenRefreshAsync(delay, newCts, ct);
    }

    private async Task RunScheduledTokenRefreshAsync(
        TimeSpan delay,
        CancellationTokenSource cts,
        CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            await TryRefreshTokenSilentlyAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Annulation normale lors d'une replanification, déconnexion ou destruction du client.
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _disposed) == 0 && !ct.IsCancellationRequested)
            {
                var error = FormatErrorMessage(ex);
                _logger.LogWarning("Erreur lors du rafraîchissement silencieux du jeton OIDC : {Error}", error);
            }
        }
        finally
        {
            bool shouldDispose = false;
            lock (_stateLock)
            {
                if (ReferenceEquals(_tokenRefreshCts, cts))
                {
                    _tokenRefreshCts = null;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                cts.Dispose();
            }
        }
    }

    private async Task TryRefreshTokenSilentlyAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
        {
            return;
        }

        if (Status is not (HubConnectionStatus.Connected or HubConnectionStatus.Reconnecting))
        {
            return;
        }

        var result = await _accessTokenProvider.RequestAccessToken();
        if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
        {
            return;
        }

        if (result.TryGetToken(out var token) && !string.IsNullOrWhiteSpace(token.Value))
        {
            var expiresAtUtc = token.Expires.ToUniversalTime();
            bool stateChanged;
            lock (_stateLock)
            {
                stateChanged = _tokenExpiresAtUtc != expiresAtUtc || _requiresReauthentication;
                _tokenExpiresAtUtc = expiresAtUtc;
                _requiresReauthentication = false;
            }

            if (stateChanged)
            {
                StateChanged?.Invoke();
            }

            _logger.LogDebug("Jeton d'accès OIDC rafraîchi silencieusement (expiration UTC : {ExpiresAtUtc}).", expiresAtUtc);
            ScheduleTokenRefresh(expiresAtUtc);
            return;
        }

        _logger.LogWarning("Échec du rafraîchissement silencieux du jeton OIDC (statut : {TokenStatus}).", result.Status);

        if (result.Status == AccessTokenResultStatus.RequiresRedirect)
        {
            const string reauthMessage = "Votre session Keycloak a expiré. Veuillez vous reconnecter.";
            lock (_stateLock)
            {
                _requiresReauthentication = true;
                _lastError = reauthMessage;
            }

            StateChanged?.Invoke();
        }
    }

    private void CancelTokenRefresh()
    {
        CancellationTokenSource? ctsToCancel;
        lock (_stateLock)
        {
            ctsToCancel = _tokenRefreshCts;
            _tokenRefreshCts = null;
        }

        if (ctsToCancel is not null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                ctsToCancel.Dispose();
            }
        }
    }

    private static TimeSpan CalculateTokenRefreshDelay(DateTimeOffset expiresAtUtc)
    {
        var remaining = expiresAtUtc - DateTimeOffset.UtcNow;
        if (remaining <= TokenRefreshLeadTime + MinTokenRefreshDelay)
        {
            return MinTokenRefreshDelay;
        }

        var delay = remaining - TokenRefreshLeadTime;
        return delay > MaxTokenRefreshDelay ? MaxTokenRefreshDelay : delay;
    }

    private bool HandleRetryFailureRequiresReauth(Exception? retryReason)
    {
        if (!IsAuthenticationFailure(retryReason))
        {
            return false;
        }

        bool stateChanged;
        lock (_stateLock)
        {
            stateChanged = !_requiresReauthentication;
            _requiresReauthentication = true;
        }

        _logger.LogWarning("Reconnexion SignalR interrompue suite à un échec d'authentification.");
        if (stateChanged)
        {
            StateChanged?.Invoke();
        }

        return true;
    }

    private void HandleRetryScheduled(int attempt, TimeSpan? delay)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        bool changed;
        lock (_stateLock)
        {
            changed = _reconnectAttempt != attempt || _nextRetryDelay != delay;
            _reconnectAttempt = attempt;
            _nextRetryDelay = delay;
        }

        if (changed)
        {
            StateChanged?.Invoke();
        }
    }

    private Task OnReconnectingAsync(Exception? exception)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }

        var error = exception is not null
            ? FormatErrorMessage(exception)
            : "Connexion interrompue. Reconnexion automatique en cours...";

        _logger.LogWarning("Reconnexion SignalR en cours : {Error}", error);
        UpdateState(HubConnectionStatus.Reconnecting, error: error);
        return Task.CompletedTask;
    }

    private Task OnReconnectedAsync(string? connectionId)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }

        _logger.LogInformation("Connexion SignalR rétablie (ConnectionId={ConnectionId}).", connectionId);
        UpdateState(
            HubConnectionStatus.Connected,
            clearError: true,
            resetReconnectState: true,
            requiresReauthentication: false);

        Reconnected?.Invoke(connectionId);
        return Task.CompletedTask;
    }

    private Task OnClosedAsync(Exception? exception)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }

        CancelTokenRefresh();

        if (exception is not null)
        {
            var requiresReauth = RequiresReauthentication || IsAuthenticationFailure(exception);
            var error = FormatErrorMessage(exception);
            _logger.LogWarning("Connexion SignalR fermée avec erreur : {Error}", error);
            UpdateState(
                HubConnectionStatus.Disconnected,
                error: error,
                clearNextRetryDelay: true,
                requiresReauthentication: requiresReauth ? true : null);
        }
        else
        {
            _logger.LogInformation("Connexion SignalR fermée.");
            UpdateState(
                HubConnectionStatus.Disconnected,
                clearNextRetryDelay: true);
        }

        return Task.CompletedTask;
    }

    private void UpdateState(
        HubConnectionStatus newStatus,
        string? error = null,
        bool clearError = false,
        bool resetReconnectState = false,
        bool clearNextRetryDelay = false,
        bool? requiresReauthentication = null)
    {
        bool statusChanged;
        bool stateChanged;
        lock (_stateLock)
        {
            statusChanged = _status != newStatus;
            stateChanged = statusChanged;
            _status = newStatus;

            if (clearError)
            {
                if (_lastError is not null)
                {
                    _lastError = null;
                    stateChanged = true;
                }
            }
            else if (error is not null && !string.Equals(_lastError, error, StringComparison.Ordinal))
            {
                _lastError = error;
                stateChanged = true;
            }

            if (resetReconnectState)
            {
                if (_reconnectAttempt != 0 || _nextRetryDelay is not null)
                {
                    _reconnectAttempt = 0;
                    _nextRetryDelay = null;
                    stateChanged = true;
                }
            }
            else if (clearNextRetryDelay && _nextRetryDelay is not null)
            {
                _nextRetryDelay = null;
                stateChanged = true;
            }

            if (requiresReauthentication.HasValue && _requiresReauthentication != requiresReauthentication.Value)
            {
                _requiresReauthentication = requiresReauthentication.Value;
                stateChanged = true;
            }
        }

        if (statusChanged)
        {
            StatusChanged?.Invoke(newStatus);
        }

        if (stateChanged)
        {
            StateChanged?.Invoke();
        }
    }

    private static bool IsAuthenticationFailure(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException httpEx &&
                (httpEx.StatusCode == HttpStatusCode.Unauthorized ||
                 httpEx.Message.Contains("401", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (current is AccessTokenNotAvailableException)
            {
                return true;
            }

            if (current.Message.Contains("RequiresRedirect", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("session Keycloak a expiré", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("session OIDC a expiré", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static Uri BuildHubUri(IConfiguration configuration)
    {
        var baseUrl = configuration["Server:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("La configuration 'Server:BaseUrl' est manquante ou vide.");
        }

        var combined = $"{baseUrl.Trim().TrimEnd('/')}/{EnqueteConstants.HubPath.TrimStart('/')}";
        if (!Uri.TryCreate(combined, UriKind.Absolute, out var hubUri))
        {
            throw new InvalidOperationException("La configuration 'Server:BaseUrl' ne forme pas une URL absolue valide.");
        }

        return hubUri;
    }

    private static string FormatErrorMessage(Exception exception)
    {
        return exception switch
        {
            HttpRequestException httpEx when httpEx.StatusCode == HttpStatusCode.Unauthorized
                || httpEx.Message.Contains("401 (Unauthorized)", StringComparison.OrdinalIgnoreCase)
                => "Authentification refusée par le serveur (401 Unauthorized). Vérifiez votre session Keycloak.",
            HttpRequestException httpEx when httpEx.StatusCode == HttpStatusCode.Forbidden
                || httpEx.Message.Contains("403 (Forbidden)", StringComparison.OrdinalIgnoreCase)
                => "Accès refusé par le serveur (403 Forbidden). Droits insuffisants.",
            HttpRequestException httpEx when httpEx.StatusCode is not null
                => $"Erreur HTTP {(int)httpEx.StatusCode} ({httpEx.StatusCode}) lors de la communication avec le serveur SignalR.",
            HttpRequestException
                => "Serveur SignalR injoignable ou erreur réseau.",
            HubException hubEx
                => $"Erreur SignalR : {SanitizeMessage(hubEx.Message)}",
            OperationCanceledException
                => "Opération annulée ou délai d'attente dépassé.",
            _ => SanitizeMessage(exception.Message)
        };
    }

    private static string SanitizeMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "Une erreur inattendue est survenue.";
        }

        var sanitized = BearerTokenRegex().Replace(message, "Bearer [JETON MASQUÉ]");
        return JwtRegex().Replace(sanitized, "[JETON MASQUÉ]");
    }

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_]+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_]+\b")]
    private static partial Regex JwtRegex();
}
