using System.Security.Claims;
using Enquete.Server.Game;
using Enquete.Shared.Constants;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Enquete.Tests.Integration;

/// <summary>
/// Fabrique d'application de test exécutant le pipeline réel (authentification JWT, transformation des claims, EnqueteHub)
/// sans aucun appel réseau vers Keycloak.
/// </summary>
public sealed class EnqueteWebApplicationFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environments.Development);

        builder.ConfigureServices(services =>
        {
            // Évite des ticks d'horloge spontanés pendant les tests d'isolation multi-clients qui vérifient l'absence de messages non sollicités.
            services.Configure<GameClockOptions>(options =>
                options.TickInterval = TimeSpan.FromHours(1));

            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                var configuration = new OpenIdConnectConfiguration
                {
                    Issuer = TestJwtTokenFactory.Issuer
                };

                options.Authority = null;
                options.MetadataAddress = null!;
                options.Configuration = configuration;
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                options.RequireHttpsMetadata = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    IssuerSigningKey = TestJwtTokenFactory.SigningKey,
                    ValidIssuer = TestJwtTokenFactory.Issuer,
                    ValidAudience = TestJwtTokenFactory.Audience,
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ClockSkew = TimeSpan.Zero,
                    NameClaimType = "preferred_username",
                    RoleClaimType = ClaimTypes.Role
                };
            });
        });
    }

    public HubConnection CreateHubConnection(
        string? accessToken = null,
        bool passTokenInQueryString = false)
    {
        var baseHubUri = new Uri(Server.BaseAddress, EnqueteConstants.HubPath);
        var hubUri = passTokenInQueryString && accessToken is not null
            ? new Uri($"{baseHubUri}?access_token={Uri.EscapeDataString(accessToken)}")
            : baseHubUri;

        return new HubConnectionBuilder()
            .WithUrl(hubUri, HttpTransportType.LongPolling, options =>
            {
                options.HttpMessageHandlerFactory = _ => Server.CreateHandler();
                if (!passTokenInQueryString && accessToken is not null)
                {
                    options.AccessTokenProvider = () => Task.FromResult<string?>(accessToken);
                }
            })
            .Build();
    }
}
