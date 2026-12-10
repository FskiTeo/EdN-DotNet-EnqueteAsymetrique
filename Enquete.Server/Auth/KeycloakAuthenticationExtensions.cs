using System.Security.Claims;
using Enquete.Server.Configuration;
using Enquete.Shared.Constants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace Enquete.Server.Auth;

/// <summary>
/// Extensions d'enregistrement de l'authentification JWT Keycloak pour l'API et le hub SignalR.
/// </summary>
public static class KeycloakAuthenticationExtensions
{
    public static IServiceCollection AddKeycloakJwtAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var keycloakSection = configuration.GetSection(KeycloakOptions.SectionName);
        services.Configure<KeycloakOptions>(keycloakSection);

        var keycloakOptions = keycloakSection.Get<KeycloakOptions>() ?? new KeycloakOptions();

        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.Authority = keycloakOptions.Authority;
                options.Audience = keycloakOptions.Audience;
                options.RequireHttpsMetadata = keycloakOptions.RequireHttpsMetadata;
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidAudience = keycloakOptions.Audience,
                    ValidateLifetime = true,
                    NameClaimType = "preferred_username",
                    RoleClaimType = ClaimTypes.Role
                };
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = HandleOnMessageReceived
                };
            });

        services.AddTransient<IClaimsTransformation, KeycloakClaimsTransformation>();

        return services;
    }

    /// <summary>
    /// Transfère le jeton JWT de la query string (?access_token=) vers le contexte JWT
    /// uniquement pour les requêtes ciblant le hub SignalR.
    /// </summary>
    public static Task HandleOnMessageReceived(MessageReceivedContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var token = JwtHubTokenExtractor.TryExtractHubToken(
            context.HttpContext.Request.Path,
            context.HttpContext.Request.Query);

        if (!string.IsNullOrEmpty(token))
        {
            context.Token = token;
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Extracteur dédié du jeton SignalR depuis la query string des requêtes ciblant le hub.
/// </summary>
public static class JwtHubTokenExtractor
{
    public const string AccessTokenQueryKey = "access_token";

    public static string? TryExtractHubToken(PathString path, IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (!path.StartsWithSegments(EnqueteConstants.HubPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!query.TryGetValue(AccessTokenQueryKey, out var tokenValues) || tokenValues.Count != 1)
        {
            return null;
        }

        var accessToken = tokenValues[0];
        return string.IsNullOrWhiteSpace(accessToken) ? null : accessToken;
    }
}
