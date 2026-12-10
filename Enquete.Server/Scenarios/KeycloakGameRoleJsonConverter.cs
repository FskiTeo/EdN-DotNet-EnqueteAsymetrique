using System.Text.Json;
using System.Text.Json.Serialization;
using Enquete.Shared.Constants;
using Enquete.Shared.Enums;

namespace Enquete.Server.Scenarios;

/// <summary>
/// Convertisseur JSON strict pour <see cref="GameRole"/> acceptant les rôles snake_case Keycloak
/// ainsi que les noms d'enum C# (insensibles à la casse), et rejetant toute valeur numérique ou inconnue.
/// </summary>
public sealed class KeycloakGameRoleJsonConverter : JsonConverter<GameRole>
{
    public override GameRole Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException(
                $"Le rôle de jeu doit être une chaîne de caractères (jeton reçu : {reader.TokenType}).");
        }

        var rawValue = reader.GetString();
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            throw new JsonException("Le rôle de jeu ne peut pas être vide.");
        }

        var normalized = rawValue.Trim();
        if (TryParseRole(normalized, out var role))
        {
            return role;
        }

        throw new JsonException($"Rôle de jeu inconnu ou invalide : '{rawValue}'.");
    }

    public override void Write(Utf8JsonWriter writer, GameRole value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.ToKeycloakRole());
    }

    private static bool TryParseRole(string value, out GameRole role)
    {
        if (GameRoleExtensions.TryParseKeycloakRole(value, out role))
        {
            return true;
        }

        if (value.Equals(EnqueteRoles.Enqueteur, StringComparison.OrdinalIgnoreCase)
            || value.Equals(nameof(GameRole.Enqueteur), StringComparison.OrdinalIgnoreCase))
        {
            role = GameRole.Enqueteur;
            return true;
        }

        if (value.Equals(EnqueteRoles.Analyste, StringComparison.OrdinalIgnoreCase)
            || value.Equals(nameof(GameRole.Analyste), StringComparison.OrdinalIgnoreCase))
        {
            role = GameRole.Analyste;
            return true;
        }

        if (value.Equals(EnqueteRoles.AgentDouble, StringComparison.OrdinalIgnoreCase)
            || value.Equals(nameof(GameRole.AgentDouble), StringComparison.OrdinalIgnoreCase))
        {
            role = GameRole.AgentDouble;
            return true;
        }

        if (value.Equals(EnqueteRoles.MaitreDuJeu, StringComparison.OrdinalIgnoreCase)
            || value.Equals(nameof(GameRole.MaitreDuJeu), StringComparison.OrdinalIgnoreCase))
        {
            role = GameRole.MaitreDuJeu;
            return true;
        }

        role = default;
        return false;
    }
}
