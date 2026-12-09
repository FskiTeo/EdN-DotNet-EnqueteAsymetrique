namespace Enquete.Server.Configuration;

/// <summary>
/// Options de configuration de l'authentification JWT Keycloak.
/// </summary>
public sealed class KeycloakOptions
{
    public const string SectionName = "Keycloak";

    public string Authority { get; set; } = string.Empty;

    public string Audience { get; set; } = string.Empty;

    public bool RequireHttpsMetadata { get; set; } = true;
}
