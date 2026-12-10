using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;

namespace Enquete.Server.Scenarios;

/// <summary>
/// Définition complète et immuable d'un scénario d'enquête chargé depuis JSON.
/// </summary>
public sealed record ScenarioDefinition
{
    public string ScenarioId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public int MinPlayers { get; init; }
    public int MaxPlayers { get; init; }
    public IReadOnlyList<ScenarioPhaseDefinition> Phases { get; init; } = [];
    public IReadOnlyList<ScenarioTargetDefinition> Targets { get; init; } = [];
    public IReadOnlyList<ScenarioSuspectDefinition> Suspects { get; init; } = [];
    public IReadOnlyList<ScenarioClueDefinition> Clues { get; init; } = [];
    public IReadOnlyList<ScenarioScriptedEventDefinition> ScriptedEvents { get; init; } = [];
    public ScenarioVictoryConditions VictoryConditions { get; init; } = new();

    /// <summary>
    /// Projette les métadonnées publiques du scénario pour le catalogue du lobby.
    /// </summary>
    public ScenarioSummaryDto ToSummaryDto()
    {
        var totalActiveSeconds = (Phases ?? [])
            .Where(static phase =>
                phase.Phase is GamePhase.Briefing or GamePhase.Enquete or GamePhase.Deliberation
                && phase.DurationSeconds > 0)
            .Sum(static phase => (long)phase.DurationSeconds);

        var durationMinutes = totalActiveSeconds <= 0
            ? 1
            : (int)Math.Max(1L, (totalActiveSeconds + 59L) / 60L);

        return new ScenarioSummaryDto(
            ScenarioId,
            Title,
            Description,
            MinPlayers,
            MaxPlayers,
            durationMinutes);
    }
}

/// <summary>
/// Configuration d'une phase active du scénario et de sa durée.
/// </summary>
public sealed record ScenarioPhaseDefinition
{
    public GamePhase Phase { get; init; }
    public int DurationSeconds { get; init; }
    public string? Description { get; init; }
}

/// <summary>
/// Cible inspectable et/ou sabotable présente dans le scénario.
/// </summary>
public sealed record ScenarioTargetDefinition
{
    public string TargetId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string? Category { get; init; }
    public string? Description { get; init; }
    public bool IsInspectable { get; init; } = true;
    public bool IsSabotable { get; init; }
    public IReadOnlyList<GameRole> AllowedRoles { get; init; } = [];
}

/// <summary>
/// Suspect pouvant être accusé durant la partie.
/// </summary>
public sealed record ScenarioSuspectDefinition
{
    public string SuspectId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string? RoleOrTitle { get; init; }
    public string? Summary { get; init; }
    public bool IsCulprit { get; init; }
    public string? Motive { get; init; }
}

/// <summary>
/// Indice scénarisé soumis aux règles de confidentialité, d'habilitation et de rôles cibles.
/// </summary>
public sealed record ScenarioClueDefinition
{
    public string ClueId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Content { get; init; } = string.Empty;
    public ConfidentialityLevel Confidentiality { get; init; }
    public HabilitationLevel RequiredHabilitation { get; init; }
    public IReadOnlyList<GameRole> TargetRoles { get; init; } = [];
    public string? SourceTargetId { get; init; }
    public bool IsInitialBriefingClue { get; init; }
}

/// <summary>
/// Événement chronologique déclenché automatiquement pendant une phase donnée.
/// </summary>
public sealed record ScenarioScriptedEventDefinition
{
    public string EventId { get; init; } = string.Empty;
    public GamePhase TriggerPhase { get; init; }
    public int TriggerAfterSeconds { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? Category { get; init; }
    public string? UnlockClueId { get; init; }
    public IReadOnlyList<GameRole> TargetRoles { get; init; } = [];
}

/// <summary>
/// Règles de résolution et seuils de victoire d'un scénario.
/// </summary>
public sealed record ScenarioVictoryConditions
{
    public string CulpritSuspectId { get; init; } = string.Empty;
    public int MaxFalseAccusations { get; init; }
    public int SabotagesRequiredForAgentDouble { get; init; }
    public string? InvestigatorsVictorySummary { get; init; }
    public string? AgentDoubleVictorySummary { get; init; }
    public string? TimeExpiredSummary { get; init; }
}
