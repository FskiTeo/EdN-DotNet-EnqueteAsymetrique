using Enquete.Shared.Enums;

namespace Enquete.Shared.Dtos;

/// <summary>
/// Battement d'horloge diffusé aux membres d'une session active.
/// </summary>
public sealed record TimerTickDto(
    string SessionId,
    GamePhase Phase,
    int RemainingSeconds,
    DateTimeOffset ServerTimestampUtc);

/// <summary>
/// Vue complète et asymétrique d'une session pour le joueur courant uniquement.
/// </summary>
public sealed record GameSnapshotDto(
    string SessionId,
    string ScenarioId,
    GamePhase Phase,
    int RemainingSeconds,
    PlayerProfileDto Self,
    IReadOnlyList<PlayerPublicDto> Players,
    IReadOnlyList<ClueDto> VisibleClues,
    IReadOnlyList<GameEventDto> RecentEvents,
    IReadOnlyList<TargetDto> AvailableTargets,
    IReadOnlyList<SuspectDto> Suspects,
    GameOutcome Outcome,
    string? ScenarioTitle = null,
    DebriefingDto? Debriefing = null);

/// <summary>
/// Bilan complet révélant les rôles en fin de partie (ou pour le Maître du Jeu).
/// </summary>
public sealed record DebriefingDto(
    string SessionId,
    string ScenarioId,
    GameOutcome Outcome,
    string Summary,
    IReadOnlyList<PlayerRevealDto> Players,
    IReadOnlyList<ClueDto> AllClues,
    IReadOnlyList<GameEventDto> Timeline,
    DateTimeOffset EndedAtUtc,
    string? ScenarioTitle = null);
