using Enquete.Shared.Enums;

namespace Enquete.Client.Services;

/// <summary>
/// Helpers statiques de formatage et de classes Bootstrap pour l'affichage de l'état de jeu.
/// </summary>
public static class GameDisplayFormatter
{
    public static string FormatPhase(GamePhase phase) => phase switch
    {
        GamePhase.Lobby => "Lobby",
        GamePhase.Briefing => "Briefing",
        GamePhase.Enquete => "Enquête",
        GamePhase.Deliberation => "Délibération",
        GamePhase.Terminee => "Terminée",
        _ => phase.ToString()
    };

    public static string GetPhaseBadgeClass(GamePhase phase) => phase switch
    {
        GamePhase.Lobby => "bg-primary",
        GamePhase.Briefing => "bg-info text-dark",
        GamePhase.Enquete => "bg-warning text-dark",
        GamePhase.Deliberation => "bg-danger",
        GamePhase.Terminee => "bg-secondary",
        _ => "bg-secondary"
    };

    public static string FormatOutcome(GameOutcome outcome) => outcome switch
    {
        GameOutcome.EnCours => "En cours",
        GameOutcome.VictoireEnqueteurs => "Victoire des Enquêteurs",
        GameOutcome.VictoireAgentDouble => "Victoire de l'Agent Double",
        GameOutcome.TempsEcoule => "Temps écoulé",
        _ => outcome.ToString()
    };

    public static string GetOutcomeBadgeClass(GameOutcome outcome) => outcome switch
    {
        GameOutcome.VictoireEnqueteurs => "bg-success",
        GameOutcome.VictoireAgentDouble => "bg-danger",
        GameOutcome.TempsEcoule => "bg-warning text-dark",
        _ => "bg-secondary"
    };

    public static string FormatRole(GameRole role) => role switch
    {
        GameRole.Enqueteur => "Enquêteur",
        GameRole.Analyste => "Analyste",
        GameRole.AgentDouble => "Agent Double",
        GameRole.MaitreDuJeu => "Maître du Jeu",
        _ => role.ToString()
    };

    public static string GetRoleBadgeClass(GameRole role) => role switch
    {
        GameRole.Enqueteur => "bg-primary",
        GameRole.Analyste => "bg-info text-dark",
        GameRole.AgentDouble => "bg-danger",
        GameRole.MaitreDuJeu => "bg-dark text-warning border border-warning",
        _ => "bg-secondary"
    };

    public static string FormatHabilitation(HabilitationLevel habilitation) => habilitation switch
    {
        HabilitationLevel.Public => "Public",
        HabilitationLevel.Confidentiel => "Confidentiel",
        HabilitationLevel.Secret => "Secret",
        HabilitationLevel.TopSecret => "Top Secret",
        _ => habilitation.ToString()
    };

    public static string GetHabilitationBadgeClass(HabilitationLevel habilitation) => habilitation switch
    {
        HabilitationLevel.Public => "bg-secondary",
        HabilitationLevel.Confidentiel => "bg-primary",
        HabilitationLevel.Secret => "bg-warning text-dark",
        HabilitationLevel.TopSecret => "bg-danger",
        _ => "bg-secondary"
    };

    public static string FormatConfidentiality(ConfidentialityLevel level) => level switch
    {
        ConfidentialityLevel.Public => "Public",
        ConfidentialityLevel.Restreint => "Restreint",
        ConfidentialityLevel.Confidentiel => "Confidentiel",
        ConfidentialityLevel.SecretCamp => "Secret de camp",
        ConfidentialityLevel.MaitreDuJeu => "Maître du Jeu",
        _ => level.ToString()
    };

    public static string GetConfidentialityBadgeClass(ConfidentialityLevel level) => level switch
    {
        ConfidentialityLevel.Public => "bg-success",
        ConfidentialityLevel.Restreint => "bg-info text-dark",
        ConfidentialityLevel.Confidentiel => "bg-warning text-dark",
        ConfidentialityLevel.SecretCamp => "bg-danger",
        ConfidentialityLevel.MaitreDuJeu => "bg-dark text-warning border border-warning",
        _ => "bg-secondary"
    };

    public static string FormatAction(ActionType action) => action switch
    {
        ActionType.Inspecter => "Inspecter",
        ActionType.TransmettreIndice => "Transmettre un indice",
        ActionType.Accuser => "Accuser",
        ActionType.Saboter => "Saboter",
        _ => action.ToString()
    };

    public static string FormatConnectionStatus(HubConnectionStatus status) => status switch
    {
        HubConnectionStatus.Connected => "Connecté",
        HubConnectionStatus.Connecting => "Connexion...",
        HubConnectionStatus.Reconnecting => "Reconnexion...",
        HubConnectionStatus.Disconnected => "Déconnecté",
        _ => status.ToString()
    };

    public static string GetConnectionStatusBadgeClass(HubConnectionStatus status) => status switch
    {
        HubConnectionStatus.Connected => "bg-success",
        HubConnectionStatus.Connecting => "bg-warning text-dark",
        HubConnectionStatus.Reconnecting => "bg-warning text-dark",
        HubConnectionStatus.Disconnected => "bg-secondary",
        _ => "bg-secondary"
    };
}
