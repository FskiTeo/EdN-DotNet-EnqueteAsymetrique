namespace Enquete.Server.Auth;

/// <summary>
/// Options de configuration de la surveillance périodique des jetons de session SignalR.
/// </summary>
public sealed class TokenSessionMonitorOptions
{
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromSeconds(15);
}
