using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Enquete.Server.Game;

/// <summary>
/// Extensions d'enregistrement DI du moteur de jeu autoritatif côté serveur.
/// </summary>
public static class GameEngineServiceCollectionExtensions
{
    public static IServiceCollection AddGameEngine(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IGameEngine, GameEngine>();

        return services;
    }

    public static IServiceCollection AddGameClock(
        this IServiceCollection services,
        Action<GameClockOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<GameClockOptions>();
        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.AddHostedService<GameClockService>();
        return services;
    }
}
