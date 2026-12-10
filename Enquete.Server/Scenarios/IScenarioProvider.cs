using System.Diagnostics.CodeAnalysis;
using Enquete.Shared.Dtos;

namespace Enquete.Server.Scenarios;

/// <summary>
/// Contrat de consultation des scénarios validés disponibles côté serveur.
/// </summary>
public interface IScenarioProvider
{
    /// <summary>
    /// Retourne la liste triée et déterministe des résumés de scénarios disponibles.
    /// </summary>
    IReadOnlyList<ScenarioSummaryDto> ListScenarios();

    /// <summary>
    /// Recherche un scénario complet par son identifiant exact.
    /// </summary>
    bool TryGetScenario(string scenarioId, [MaybeNullWhen(false)] out ScenarioDefinition scenario);

    /// <summary>
    /// Retourne l'ensemble des définitions complètes chargées, triées de façon déterministe.
    /// </summary>
    IReadOnlyList<ScenarioDefinition> GetAllScenarios();
}
