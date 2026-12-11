using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Enquete.Server.Game;

/// <summary>
/// Service d'arrière-plan cadencant les ticks périodiques de l'horloge autoritative sur toutes les sessions actives.
/// </summary>
public sealed class GameClockService : BackgroundService
{
    private readonly IGameEngine _gameEngine;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _tickInterval;
    private readonly ILogger<GameClockService> _logger;

    public GameClockService(
        IGameEngine gameEngine,
        TimeProvider timeProvider,
        IOptions<GameClockOptions> options,
        ILogger<GameClockService> logger)
    {
        _gameEngine = gameEngine ?? throw new ArgumentNullException(nameof(gameEngine));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        ArgumentNullException.ThrowIfNull(options);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var tickInterval = options.Value.TickInterval;
        if (tickInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                tickInterval,
                "L'intervalle de tick de l'horloge de jeu doit être strictement positif.");
        }

        _tickInterval = tickInterval;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_tickInterval, _timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await _gameEngine.TickActiveSessionsAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Erreur lors de l'exécution d'un tick de l'horloge de jeu.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Arrêt normal du service sur annulation.
        }
    }
}
