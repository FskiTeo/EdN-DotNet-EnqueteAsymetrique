using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;

namespace Enquete.Server.Scenarios;

/// <summary>
/// Chargeur et fournisseur en mémoire de scénarios JSON validés strictement.
/// </summary>
public sealed class JsonScenarioLoader : IScenarioProvider
{
    private static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    private readonly IReadOnlyList<ScenarioDefinition> _scenarios;
    private readonly IReadOnlyList<ScenarioSummaryDto> _summaries;
    private readonly IReadOnlyDictionary<string, ScenarioDefinition> _scenariosById;

    public JsonScenarioLoader(string scenariosDirectory)
        : this(LoadFromDirectory(scenariosDirectory))
    {
    }

    public JsonScenarioLoader(IEnumerable<ScenarioDefinition> scenarios)
    {
        ArgumentNullException.ThrowIfNull(scenarios);

        var validated = new List<ScenarioDefinition>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var scenario in scenarios)
        {
            if (scenario is null)
            {
                throw new ScenarioValidationException("Une définition de scénario ne peut pas être nulle.");
            }

            ValidateOrThrow(scenario);

            if (!seenIds.Add(scenario.ScenarioId))
            {
                throw new ScenarioValidationException(
                    $"Identifiant de scénario en doublon : '{scenario.ScenarioId}'.",
                    scenario.ScenarioId);
            }

            validated.Add(scenario);
        }

        _scenarios = SortScenarios(validated);
        _summaries = _scenarios.Select(static s => s.ToSummaryDto()).ToArray();
        _scenariosById = _scenarios.ToDictionary(static s => s.ScenarioId, StringComparer.Ordinal);
    }

    public IReadOnlyList<ScenarioSummaryDto> ListScenarios() => _summaries;

    public bool TryGetScenario(string scenarioId, [MaybeNullWhen(false)] out ScenarioDefinition scenario)
    {
        if (string.IsNullOrWhiteSpace(scenarioId))
        {
            scenario = null;
            return false;
        }

        return _scenariosById.TryGetValue(scenarioId, out scenario);
    }

    public IReadOnlyList<ScenarioDefinition> GetAllScenarios() => _scenarios;

    /// <summary>
    /// Désérialise et valide strictement un scénario depuis une chaîne JSON.
    /// </summary>
    public static ScenarioDefinition LoadFromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ScenarioValidationException("Le contenu JSON du scénario est vide.");
        }

        ScenarioDefinition? scenario;
        try
        {
            scenario = JsonSerializer.Deserialize<ScenarioDefinition>(json, SerializerOptions);
        }
        catch (JsonException ex)
        {
            throw new ScenarioValidationException($"JSON de scénario invalide : {ex.Message}", ex);
        }

        if (scenario is null)
        {
            throw new ScenarioValidationException("Le JSON du scénario a produit un objet nul.");
        }

        ValidateOrThrow(scenario);
        return scenario;
    }

    /// <summary>
    /// Charge et valide l'ensemble des fichiers <c>*.json</c> d'un répertoire sans doublon d'identifiant.
    /// </summary>
    public static IReadOnlyList<ScenarioDefinition> LoadFromDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            throw new ScenarioValidationException("Le chemin du répertoire des scénarios est vide.");
        }

        if (!Directory.Exists(directoryPath))
        {
            throw new ScenarioValidationException($"Le répertoire des scénarios est introuvable : '{directoryPath}'.");
        }

        var files = Directory
            .EnumerateFiles(directoryPath, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static p => p, StringComparer.Ordinal);

        var loaded = new List<ScenarioDefinition>();
        var seenScenarioIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var filePath in files)
        {
            var fileName = Path.GetFileName(filePath);
            string json;
            try
            {
                json = File.ReadAllText(filePath);
            }
            catch (IOException ex)
            {
                throw new ScenarioValidationException(
                    $"Impossible de lire le fichier de scénario '{fileName}' : {ex.Message}",
                    ex);
            }

            ScenarioDefinition scenario;
            try
            {
                scenario = LoadFromJson(json);
            }
            catch (ScenarioValidationException ex)
            {
                throw new ScenarioValidationException(
                    $"Fichier '{fileName}' invalide : {ex.Message}",
                    ex,
                    ex.ScenarioId);
            }

            if (!seenScenarioIds.Add(scenario.ScenarioId))
            {
                throw new ScenarioValidationException(
                    $"Doublon de ScenarioId '{scenario.ScenarioId}' détecté dans le fichier '{fileName}'.",
                    scenario.ScenarioId);
            }

            loaded.Add(scenario);
        }

        return SortScenarios(loaded);
    }

    private static IReadOnlyList<ScenarioDefinition> SortScenarios(IEnumerable<ScenarioDefinition> scenarios) =>
        scenarios
            .OrderBy(static s => s.ScenarioId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static s => s.ScenarioId, StringComparer.Ordinal)
            .ToArray();

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = false,
            ReadCommentHandling = JsonCommentHandling.Disallow
        };
        options.Converters.Add(new KeycloakGameRoleJsonConverter());
        options.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
        return options;
    }

    private static void ValidateOrThrow(ScenarioDefinition scenario)
    {
        var errors = new List<string>();

        ValidateRootMetadata(scenario, errors);
        var phaseDurations = ValidatePhases(scenario.Phases, errors);
        var targetIds = ValidateTargets(scenario.Targets, errors);
        var culpritSuspectId = ValidateSuspects(scenario.Suspects, errors);
        ValidateVictoryConditions(scenario.VictoryConditions, culpritSuspectId, errors);
        var clueIds = ValidateClues(scenario.Clues, targetIds, errors);
        ValidateScriptedEvents(scenario.ScriptedEvents, phaseDurations, clueIds, errors);

        if (errors.Count > 0)
        {
            throw new ScenarioValidationException(errors, scenario.ScenarioId);
        }
    }

    private static void ValidateRootMetadata(ScenarioDefinition scenario, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(scenario.ScenarioId))
        {
            errors.Add("ScenarioId est obligatoire.");
        }

        if (string.IsNullOrWhiteSpace(scenario.Title))
        {
            errors.Add("Title est obligatoire.");
        }

        if (string.IsNullOrWhiteSpace(scenario.Description))
        {
            errors.Add("Description est obligatoire.");
        }

        if (scenario.MinPlayers < 2)
        {
            errors.Add($"MinPlayers doit être >= 2 (reçu : {scenario.MinPlayers}).");
        }

        if (scenario.MaxPlayers < scenario.MinPlayers)
        {
            errors.Add($"MaxPlayers ({scenario.MaxPlayers}) doit être >= MinPlayers ({scenario.MinPlayers}).");
        }
    }

    private static Dictionary<GamePhase, int> ValidatePhases(
        IReadOnlyList<ScenarioPhaseDefinition>? phases,
        List<string> errors)
    {
        var phaseDurations = new Dictionary<GamePhase, int>();

        if (phases is null)
        {
            errors.Add("Phases ne peut pas être nul.");
            return phaseDurations;
        }

        var activePhaseCount = 0;

        foreach (var phase in phases)
        {
            if (phase is null)
            {
                errors.Add("Une phase ne peut pas être nulle.");
                continue;
            }

            if (!Enum.IsDefined(phase.Phase))
            {
                errors.Add($"Phase inconnue : '{phase.Phase}'.");
                continue;
            }

            if (phase.Phase is not (GamePhase.Briefing or GamePhase.Enquete or GamePhase.Deliberation))
            {
                errors.Add($"La phase '{phase.Phase}' n'est pas une phase active configurable (Briefing, Enquete, Deliberation).");
                continue;
            }

            if (!phaseDurations.TryAdd(phase.Phase, phase.DurationSeconds))
            {
                errors.Add($"Phase dupliquée : '{phase.Phase}'.");
            }

            if (phase.DurationSeconds <= 0)
            {
                errors.Add($"La durée de la phase '{phase.Phase}' doit être > 0 secondes (reçu : {phase.DurationSeconds}).");
            }
            else
            {
                activePhaseCount++;
            }
        }

        if (activePhaseCount == 0)
        {
            errors.Add("Au moins une phase active (Briefing, Enquete ou Deliberation) avec DurationSeconds > 0 est requise.");
        }

        return phaseDurations;
    }

    private static HashSet<string> ValidateTargets(
        IReadOnlyList<ScenarioTargetDefinition>? targets,
        List<string> errors)
    {
        var targetIds = new HashSet<string>(StringComparer.Ordinal);
        var uniqueCheck = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (targets is null)
        {
            errors.Add("Targets ne peut pas être nul.");
            return targetIds;
        }

        foreach (var target in targets)
        {
            if (target is null)
            {
                errors.Add("Une cible ne peut pas être nulle.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(target.TargetId))
            {
                errors.Add("Chaque cible doit posséder un TargetId non vide.");
            }
            else if (!uniqueCheck.Add(target.TargetId))
            {
                errors.Add($"TargetId en doublon : '{target.TargetId}'.");
            }
            else
            {
                targetIds.Add(target.TargetId);
            }

            if (string.IsNullOrWhiteSpace(target.Label))
            {
                errors.Add($"La cible '{target.TargetId}' doit posséder un Label non vide.");
            }

            ValidateRoleList(target.AllowedRoles, $"Target '{target.TargetId}'.AllowedRoles", errors);
        }

        return targetIds;
    }

    private static string? ValidateSuspects(
        IReadOnlyList<ScenarioSuspectDefinition>? suspects,
        List<string> errors)
    {
        var uniqueCheck = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (suspects is null || suspects.Count == 0)
        {
            errors.Add("Au moins un suspect est requis.");
            return null;
        }

        var culprits = new List<ScenarioSuspectDefinition>();

        foreach (var suspect in suspects)
        {
            if (suspect is null)
            {
                errors.Add("Un suspect ne peut pas être nul.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(suspect.SuspectId))
            {
                errors.Add("Chaque suspect doit posséder un SuspectId non vide.");
            }
            else if (!uniqueCheck.Add(suspect.SuspectId))
            {
                errors.Add($"SuspectId en doublon : '{suspect.SuspectId}'.");
            }

            if (string.IsNullOrWhiteSpace(suspect.DisplayName))
            {
                errors.Add($"Le suspect '{suspect.SuspectId}' doit posséder un DisplayName non vide.");
            }

            if (suspect.IsCulprit)
            {
                culprits.Add(suspect);
            }
        }

        if (culprits.Count != 1)
        {
            errors.Add($"Exactement 1 suspect doit avoir IsCulprit = true (trouvé : {culprits.Count}).");
            return null;
        }

        return culprits[0].SuspectId;
    }

    private static void ValidateVictoryConditions(
        ScenarioVictoryConditions? victory,
        string? expectedCulpritSuspectId,
        List<string> errors)
    {
        if (victory is null)
        {
            errors.Add("VictoryConditions est obligatoire.");
            return;
        }

        if (string.IsNullOrWhiteSpace(victory.CulpritSuspectId))
        {
            errors.Add("VictoryConditions.CulpritSuspectId est obligatoire.");
        }
        else if (expectedCulpritSuspectId is not null
                 && !string.Equals(victory.CulpritSuspectId, expectedCulpritSuspectId, StringComparison.Ordinal))
        {
            errors.Add(
                $"VictoryConditions.CulpritSuspectId ('{victory.CulpritSuspectId}') doit correspondre au suspect coupable ('{expectedCulpritSuspectId}').");
        }

        if (victory.MaxFalseAccusations < 1)
        {
            errors.Add($"MaxFalseAccusations doit être >= 1 (reçu : {victory.MaxFalseAccusations}).");
        }

        if (victory.SabotagesRequiredForAgentDouble < 1)
        {
            errors.Add(
                $"SabotagesRequiredForAgentDouble doit être >= 1 (reçu : {victory.SabotagesRequiredForAgentDouble}).");
        }
    }

    private static HashSet<string> ValidateClues(
        IReadOnlyList<ScenarioClueDefinition>? clues,
        HashSet<string> targetIds,
        List<string> errors)
    {
        var clueIds = new HashSet<string>(StringComparer.Ordinal);
        var uniqueCheck = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (clues is null)
        {
            errors.Add("Clues ne peut pas être nul.");
            return clueIds;
        }

        foreach (var clue in clues)
        {
            if (clue is null)
            {
                errors.Add("Un indice ne peut pas être nul.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(clue.ClueId))
            {
                errors.Add("Chaque indice doit posséder un ClueId non vide.");
            }
            else if (!uniqueCheck.Add(clue.ClueId))
            {
                errors.Add($"ClueId en doublon : '{clue.ClueId}'.");
            }
            else
            {
                clueIds.Add(clue.ClueId);
            }

            if (string.IsNullOrWhiteSpace(clue.Title))
            {
                errors.Add($"L'indice '{clue.ClueId}' doit posséder un Title non vide.");
            }

            if (string.IsNullOrWhiteSpace(clue.Content))
            {
                errors.Add($"L'indice '{clue.ClueId}' doit posséder un Content non vide.");
            }

            if (!Enum.IsDefined(clue.Confidentiality))
            {
                errors.Add($"L'indice '{clue.ClueId}' référence un ConfidentialityLevel invalide.");
            }

            if (!Enum.IsDefined(clue.RequiredHabilitation))
            {
                errors.Add($"L'indice '{clue.ClueId}' référence un HabilitationLevel invalide.");
            }

            ValidateRoleList(clue.TargetRoles, $"Clue '{clue.ClueId}'.TargetRoles", errors);

            if (clue.SourceTargetId is not null && clue.SourceTargetId.Length > 0)
            {
                if (string.IsNullOrWhiteSpace(clue.SourceTargetId) || !targetIds.Contains(clue.SourceTargetId))
                {
                    errors.Add(
                        $"L'indice '{clue.ClueId}' référence un SourceTargetId inexistant : '{clue.SourceTargetId}'.");
                }
            }
        }

        return clueIds;
    }

    private static void ValidateScriptedEvents(
        IReadOnlyList<ScenarioScriptedEventDefinition>? events,
        Dictionary<GamePhase, int> phaseDurations,
        HashSet<string> clueIds,
        List<string> errors)
    {
        var uniqueCheck = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (events is null)
        {
            errors.Add("ScriptedEvents ne peut pas être nul.");
            return;
        }

        foreach (var evt in events)
        {
            if (evt is null)
            {
                errors.Add("Un événement scripté ne peut pas être nul.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(evt.EventId))
            {
                errors.Add("Chaque événement scripté doit posséder un EventId non vide.");
            }
            else if (!uniqueCheck.Add(evt.EventId))
            {
                errors.Add($"EventId en doublon : '{evt.EventId}'.");
            }

            if (string.IsNullOrWhiteSpace(evt.Message))
            {
                errors.Add($"L'événement '{evt.EventId}' doit posséder un Message non vide.");
            }

            if (!Enum.IsDefined(evt.TriggerPhase)
                || evt.TriggerPhase is not (GamePhase.Briefing or GamePhase.Enquete or GamePhase.Deliberation))
            {
                errors.Add($"L'événement '{evt.EventId}' utilise un TriggerPhase invalide : '{evt.TriggerPhase}'.");
            }
            else if (!phaseDurations.TryGetValue(evt.TriggerPhase, out var phaseDuration))
            {
                errors.Add(
                    $"L'événement '{evt.EventId}' cible la phase '{evt.TriggerPhase}' qui n'est pas définie dans Phases.");
            }
            else if (evt.TriggerAfterSeconds < 0 || (phaseDuration > 0 && evt.TriggerAfterSeconds >= phaseDuration))
            {
                errors.Add(
                    $"L'événement '{evt.EventId}' a un TriggerAfterSeconds ({evt.TriggerAfterSeconds}) hors des bornes de la phase '{evt.TriggerPhase}' ({phaseDuration}s).");
            }

            ValidateRoleList(evt.TargetRoles, $"ScriptedEvent '{evt.EventId}'.TargetRoles", errors);

            if (evt.UnlockClueId is not null && evt.UnlockClueId.Length > 0)
            {
                if (string.IsNullOrWhiteSpace(evt.UnlockClueId) || !clueIds.Contains(evt.UnlockClueId))
                {
                    errors.Add(
                        $"L'événement '{evt.EventId}' référence un UnlockClueId inexistant : '{evt.UnlockClueId}'.");
                }
            }
        }
    }

    private static void ValidateRoleList(
        IReadOnlyList<GameRole>? roles,
        string context,
        List<string> errors)
    {
        if (roles is null)
        {
            errors.Add($"{context} ne peut pas être nul.");
            return;
        }

        foreach (var role in roles)
        {
            if (!Enum.IsDefined(role))
            {
                errors.Add($"{context} contient un rôle invalide : '{role}'.");
            }
        }
    }
}
