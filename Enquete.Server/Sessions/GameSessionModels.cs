using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;

namespace Enquete.Server.Sessions;

/// <summary>
/// État interne d'un participant rattaché à une session de jeu.
/// </summary>
public sealed class SessionPlayerState
{
    public required string UserId { get; init; }

    public required string DisplayName { get; set; }

    public required GameRole Role { get; set; }

    public required HabilitationLevel Habilitation { get; set; }

    public bool IsConnected { get; set; }

    public HashSet<string> ConnectionIds { get; } = new(StringComparer.Ordinal);

    public HashSet<string> DiscoveredClueIds { get; } = new(StringComparer.Ordinal);

    public HashSet<string> InspectedTargetIds { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Indice stocké côté serveur avec ses règles de visibilité asymétrique.
/// </summary>
public sealed record StoredClue(
    ClueDto Clue,
    IReadOnlySet<GameRole> AllowedRoles,
    IReadOnlySet<string> AllowedUserIds);

/// <summary>
/// Événement de jeu stocké côté serveur avec ses règles de visibilité asymétrique.
/// </summary>
public sealed record StoredEvent(
    GameEventDto Event,
    ConfidentialityLevel Confidentiality,
    HabilitationLevel RequiredHabilitation,
    IReadOnlySet<GameRole> AllowedRoles,
    IReadOnlySet<string> AllowedUserIds);

/// <summary>
/// État complet et mutable d'une session de jeu, protégé par le verrou de session dans le store.
/// </summary>
public sealed class GameSessionState
{
    public required string SessionId { get; init; }

    public required string ScenarioId { get; init; }

    public required string ScenarioTitle { get; init; }

    public required string HostUserId { get; set; }

    public int MinPlayers { get; init; }

    public int MaxPlayers { get; init; }

    public DateTimeOffset CreatedAtUtc { get; init; }

    public DateTimeOffset? StartedAtUtc { get; set; }

    public DateTimeOffset? EndedAtUtc { get; set; }

    public GamePhase Phase { get; set; } = GamePhase.Lobby;

    public GameOutcome Outcome { get; set; } = GameOutcome.EnCours;

    public string? OutcomeSummary { get; set; }

    public int RemainingSeconds { get; set; }

    public Dictionary<string, SessionPlayerState> Players { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, StoredClue> Clues { get; } = new(StringComparer.Ordinal);

    public List<StoredEvent> Events { get; } = [];

    /// <summary>
    /// Identifiants des cibles sabotées — strictement interne au serveur (jamais exposé dans un DTO public).
    /// </summary>
    public HashSet<string> SabotagedTargetIds { get; } = new(StringComparer.Ordinal);

    public HashSet<string> TriggeredScriptedEventIds { get; } = new(StringComparer.Ordinal);

    public int FalseAccusationsCount { get; set; }
}
