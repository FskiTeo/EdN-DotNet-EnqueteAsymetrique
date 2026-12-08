using Enquete.Shared.Enums;

namespace Enquete.Shared.Dtos;

/// <summary>
/// Vue publique d'un joueur (ne doit jamais exposer son rôle ni son habilitation).
/// </summary>
public sealed record PlayerPublicDto(
    string UserId,
    string DisplayName,
    bool IsConnected,
    bool IsGameMaster);

/// <summary>
/// Profil complet d'un joueur, transmis uniquement à lui-même dans son snapshot.
/// </summary>
public sealed record PlayerProfileDto(
    string UserId,
    string DisplayName,
    GameRole Role,
    HabilitationLevel Habilitation,
    IReadOnlyList<ActionType> AllowedActions);

/// <summary>
/// Révélation complète d'un joueur, réservée au débriefing de fin de partie et au Maître du Jeu.
/// </summary>
public sealed record PlayerRevealDto(
    string UserId,
    string DisplayName,
    GameRole Role,
    HabilitationLevel Habilitation);
