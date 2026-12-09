using System.Security.Claims;
using Enquete.Server.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Enquete.Tests.Auth;

public sealed class JwtOnMessageReceivedTests
{
    [Theory]
    [InlineData("/hubs/enquete", "abc", "abc")]
    [InlineData("/hubs/enquete/negotiate", "abc", "abc")]
    [InlineData("/HUBS/ENQUETE", "abc", "abc")]
    [InlineData("/api/test", "abc", null)]
    [InlineData("/hubs/enquete2", "abc", null)]
    [InlineData("/", "abc", null)]
    [InlineData("/hubs/enquete", "", null)]
    [InlineData("/hubs/enquete", "   ", null)]
    public void TryExtractHubToken_RespectsHubPathAndTokenPresence(
        string path,
        string accessTokenValue,
        string? expectedToken)
    {
        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            [JwtHubTokenExtractor.AccessTokenQueryKey] = accessTokenValue
        });

        var extracted = JwtHubTokenExtractor.TryExtractHubToken(new PathString(path), query);

        Assert.Equal(expectedToken, extracted);
    }

    [Fact]
    public void TryExtractHubToken_WithoutAccessTokenQueryParam_ReturnsNull()
    {
        var query = new QueryCollection();

        var extracted = JwtHubTokenExtractor.TryExtractHubToken(new PathString("/hubs/enquete"), query);

        Assert.Null(extracted);
    }

    [Fact]
    public void TryExtractHubToken_WithMultipleAccessTokenParams_ReturnsNull()
    {
        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            [JwtHubTokenExtractor.AccessTokenQueryKey] = new StringValues(new[] { "abc", "def" })
        });

        var extracted = JwtHubTokenExtractor.TryExtractHubToken(new PathString("/hubs/enquete"), query);

        Assert.Null(extracted);
    }

    [Theory]
    [InlineData("/hubs/enquete", "?access_token=abc", "abc")]
    [InlineData("/hubs/enquete/negotiate", "?access_token=abc", "abc")]
    [InlineData("/api/test", "?access_token=abc", null)]
    [InlineData("/hubs/enquete2", "?access_token=abc", null)]
    [InlineData("/", "?access_token=abc", null)]
    [InlineData("/hubs/enquete", "", null)]
    [InlineData("/hubs/enquete", "?access_token=", null)]
    public async Task OnMessageReceived_WithRealMessageReceivedContext_SetsTokenOnlyForHubPaths(
        string path,
        string queryString,
        string? expectedToken)
    {
        var jwtOptions = BuildConfiguredJwtBearerOptions();

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = path;
        if (!string.IsNullOrEmpty(queryString))
        {
            httpContext.Request.QueryString = new QueryString(queryString);
        }

        var scheme = new AuthenticationScheme(
            JwtBearerDefaults.AuthenticationScheme,
            displayName: null,
            typeof(JwtBearerHandler));

        var context = new MessageReceivedContext(httpContext, scheme, jwtOptions);

        await jwtOptions.Events.OnMessageReceived(context);

        Assert.Equal(expectedToken, context.Token);
    }

    [Theory]
    [InlineData("https://keycloak.example.test/realms/enquete", true)]
    [InlineData("http://localhost:8080/realms/enquete", false)]
    public void AddKeycloakJwtAuthentication_ConfiguresExpectedTokenValidationParameters(
        string authority,
        bool requireHttpsMetadata)
    {
        var jwtOptions = BuildConfiguredJwtBearerOptions(authority, requireHttpsMetadata);

        Assert.Equal(authority, jwtOptions.Authority);
        Assert.Equal("enquete-server", jwtOptions.Audience);
        Assert.Equal(requireHttpsMetadata, jwtOptions.RequireHttpsMetadata);
        Assert.False(jwtOptions.MapInboundClaims);
        Assert.True(jwtOptions.TokenValidationParameters.ValidateIssuer);
        Assert.True(jwtOptions.TokenValidationParameters.ValidateAudience);
        Assert.Equal("enquete-server", jwtOptions.TokenValidationParameters.ValidAudience);
        Assert.True(jwtOptions.TokenValidationParameters.ValidateLifetime);
        Assert.Equal("preferred_username", jwtOptions.TokenValidationParameters.NameClaimType);
        Assert.Equal(ClaimTypes.Role, jwtOptions.TokenValidationParameters.RoleClaimType);
    }

    private static JwtBearerOptions BuildConfiguredJwtBearerOptions(
        string authority = "http://localhost:8080/realms/enquete",
        bool requireHttpsMetadata = false)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Keycloak:Authority"] = authority,
                ["Keycloak:Audience"] = "enquete-server",
                ["Keycloak:RequireHttpsMetadata"] = requireHttpsMetadata.ToString()
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKeycloakJwtAuthentication(configuration);

        using var serviceProvider = services.BuildServiceProvider();
        return serviceProvider
            .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);
    }
}
