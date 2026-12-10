using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Enquete.Server.Dispatching;

/// <summary>
/// Extensions d'enregistrement DI du répartiteur d'indices et notifications SignalR.
/// </summary>
public static class DispatchingServiceCollectionExtensions
{
    public static IServiceCollection AddClueDispatcher(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IClueDispatcher, ClueDispatcher>();

        return services;
    }
}
