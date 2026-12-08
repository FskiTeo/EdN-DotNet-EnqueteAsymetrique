using Enquete.Shared.Enums;

namespace Enquete.Shared.Dtos;

/// <summary>
/// Indice filtré côté serveur selon la confidentialité et l'habilitation du destinataire.
/// </summary>
public sealed record ClueDto(
    string ClueId,
    string SessionId,
    string Title,
    string Content,
    ConfidentialityLevel Confidentiality,
    HabilitationLevel RequiredHabilitation,
    DateTimeOffset DiscoveredAtUtc,
    string? SourceTargetId = null,
    string? SharedByUserId = null);

/// <summary>
/// Cible inspectable ou sabotable dans le scénario (sans exposer d'état de sabotage).
/// </summary>
public sealed record TargetDto(
    string TargetId,
    string Label,
    string? Category = null,
    string? Description = null,
    bool IsInspected = false);

/// <summary>
/// Suspect pouvant faire l'objet d'une accusation formelle.
/// </summary>
public sealed record SuspectDto(
    string SuspectId,
    string DisplayName,
    string? RoleOrTitle = null,
    string? Summary = null);

/// <summary>
/// Événement de jeu horodaté destiné au journal du destinataire autorisé.
/// </summary>
public sealed record GameEventDto(
    string EventId,
    string SessionId,
    string Message,
    GamePhase Phase,
    DateTimeOffset OccurredAtUtc,
    string? Category = null);

/// <summary>
/// Requête d'inspection d'une cible (lieu, dossier ou suspect) par un joueur autorisé.
/// </summary>
public sealed record InspectRequest(string SessionId, string TargetId);

/// <summary>
/// Requête de transmission d'un indice déjà détenu vers un autre joueur de la session.
/// </summary>
public sealed record TransmitClueRequest(string SessionId, string ClueId, string TargetUserId);

/// <summary>
/// Requête d'accusation formelle portée contre un suspect.
/// </summary>
public sealed record AccuseRequest(string SessionId, string SuspectId, string? Motive = null);

/// <summary>
/// Requête de sabotage d'une cible par un agent double.
/// </summary>
public sealed record SabotageRequest(string SessionId, string TargetId);

/// <summary>
/// Résultat standardisé d'une action de jeu exécutée sur le serveur.
/// </summary>
public sealed record ActionResultDto(
    bool Success,
    string Message,
    ClueDto? DiscoveredClue = null);
