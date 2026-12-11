using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Enquete.Server.Auth;

/// <summary>
/// Suit les connexions SignalR actives afin d'interrompre celles dont le jeton a expiré ou été révoqué.
/// </summary>
public interface IActiveConnectionTokenMonitor
{
    void Register(string connectionId, ClaimsPrincipal user, Action abortConnection);

    void Unregister(string connectionId);

    int SweepExpiredOrRevokedConnections();
}

/// <summary>
/// Implémentation singleton thread-safe de <see cref="IActiveConnectionTokenMonitor"/>.
/// </summary>
public sealed class ActiveConnectionTokenMonitor(
    TimeProvider timeProvider,
    ITokenRevocationStore revocationStore,
    ILogger<ActiveConnectionTokenMonitor>? logger = null) : IActiveConnectionTokenMonitor
{
    private sealed record TrackedHubConnection(ClaimsPrincipal User, Action AbortConnection);

    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    private readonly ITokenRevocationStore _revocationStore = revocationStore ?? throw new ArgumentNullException(nameof(revocationStore));
    private readonly ILogger<ActiveConnectionTokenMonitor> _logger = logger ?? NullLogger<ActiveConnectionTokenMonitor>.Instance;
    private readonly ConcurrentDictionary<string, TrackedHubConnection> _connections = new(StringComparer.Ordinal);

    public void Register(string connectionId, ClaimsPrincipal user, Action abortConnection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(abortConnection);

        _connections[connectionId] = new TrackedHubConnection(user, abortConnection);
    }

    public void Unregister(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        _connections.TryRemove(connectionId, out _);
    }

    public int SweepExpiredOrRevokedConnections()
    {
        var interruptedCount = 0;

        foreach (var entry in _connections)
        {
            var status = TokenSessionValidator.Validate(
                entry.Value.User,
                _timeProvider,
                _revocationStore);

            if (status == TokenSessionStatus.Valid)
            {
                continue;
            }

            if (!_connections.TryRemove(entry))
            {
                continue;
            }

            var userId = entry.Value.User.GetUserId() ?? "inconnu";
            _logger.LogWarning(
                "Interruption d'une connexion SignalR active suite à l'invalidation du jeton : ConnectionId={ConnectionId}, UserId={UserId}, Reason={Reason}.",
                entry.Key,
                userId,
                status);

            try
            {
                entry.Value.AbortConnection();
                interruptedCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Échec lors de l'interruption de la connexion SignalR : ConnectionId={ConnectionId}, UserId={UserId}.",
                    entry.Key,
                    userId);
            }
        }

        return interruptedCount;
    }
}
