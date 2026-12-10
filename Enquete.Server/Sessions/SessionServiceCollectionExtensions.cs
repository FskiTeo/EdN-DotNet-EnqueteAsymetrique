using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Enquete.Server.Sessions;

/// <summary>
/// Extensions d'enregistrement DI du store des sessions de jeu.
/// </summary>
public static class SessionServiceCollectionExtensions
{
    public static IServiceCollection AddGameSessionStore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IGameSessionStore, InMemoryGameSessionStore>();

        return services;
    }
}
