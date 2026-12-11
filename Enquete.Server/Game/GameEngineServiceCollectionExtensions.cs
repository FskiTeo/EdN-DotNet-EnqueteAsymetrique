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
}
