namespace Enquete.Server.Game;

/// <summary>
/// Options de configuration de l'horloge autoritative de jeu côté serveur.
/// </summary>
public sealed class GameClockOptions
{
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromSeconds(1);
}
