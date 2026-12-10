namespace Enquete.Client.Services;

/// <summary>
/// État réseau de la connexion SignalR vers le serveur d'enquête.
/// </summary>
public enum HubConnectionStatus
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting
}
