using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Enquete.Server.Auth;

/// <summary>
/// Service d'arrière-plan balayant périodiquement les connexions SignalR actives et purgeant les révocations expirées.
/// </summary>
public sealed class TokenSessionMonitorService : BackgroundService
{
    private readonly IActiveConnectionTokenMonitor _connectionMonitor;
    private readonly ITokenRevocationStore _revocationStore;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _sweepInterval;
    private readonly ILogger<TokenSessionMonitorService> _logger;

    public TokenSessionMonitorService(
        IActiveConnectionTokenMonitor connectionMonitor,
        ITokenRevocationStore revocationStore,
        TimeProvider timeProvider,
        IOptions<TokenSessionMonitorOptions> options,
        ILogger<TokenSessionMonitorService> logger)
    {
        _connectionMonitor = connectionMonitor ?? throw new ArgumentNullException(nameof(connectionMonitor));
        _revocationStore = revocationStore ?? throw new ArgumentNullException(nameof(revocationStore));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        ArgumentNullException.ThrowIfNull(options);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var sweepInterval = options.Value.SweepInterval;
        if (sweepInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                sweepInterval,
                "L'intervalle de balayage des jetons de session doit être strictement positif.");
        }

        _sweepInterval = sweepInterval;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_sweepInterval, _timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    _connectionMonitor.SweepExpiredOrRevokedConnections();
                    _revocationStore.PurgeExpiredEntries();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Erreur lors du balayage périodique des jetons de session.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Arrêt normal du service sur annulation.
        }
    }
}
