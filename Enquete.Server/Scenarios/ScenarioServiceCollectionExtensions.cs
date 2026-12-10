using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Enquete.Server.Scenarios;

/// <summary>
/// Extensions d'enregistrement DI du chargeur et catalogue de scénarios.
/// </summary>
public static class ScenarioServiceCollectionExtensions
{
    public const string DefaultScenariosDirectoryName = "Scenarios";

    public static IServiceCollection AddScenarioLoader(
        this IServiceCollection services,
        string? scenariosDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IScenarioProvider>(sp =>
        {
            var resolvedDirectory = scenariosDirectory;
            if (string.IsNullOrWhiteSpace(resolvedDirectory))
            {
                var env = sp.GetRequiredService<IHostEnvironment>();
                resolvedDirectory = Path.Combine(env.ContentRootPath, DefaultScenariosDirectoryName);
            }

            return new JsonScenarioLoader(resolvedDirectory);
        });

        return services;
    }
}
