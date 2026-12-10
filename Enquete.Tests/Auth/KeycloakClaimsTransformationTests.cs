using System.Security.Claims;
using Enquete.Server.Auth;
using Enquete.Shared.Constants;
using Enquete.Shared.Enums;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Enquete.Tests.Auth;

public sealed class KeycloakClaimsTransformationTests
{
    private readonly KeycloakClaimsTransformation _sut = new();

    [Fact]
    public async Task TransformAsync_ValidRealmAccessJson_ProjectsOnlyBusinessGameRoles()
    {
        var principal = CreateAuthenticatedPrincipal(
            new Claim(
                EnqueteClaimTypes.RealmAccess,
                """{"roles":["enqueteur","offline_access","analyste","uma_authorization","default-roles-enquete"]}"""));

        var transformed = await _sut.TransformAsync(principal);

        var roleClaims = transformed.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();
        Assert.Equal(2, roleClaims.Count);
        Assert.Contains(EnqueteRoles.Enqueteur, roleClaims);
        Assert.Contains(EnqueteRoles.Analyste, roleClaims);
        Assert.DoesNotContain("offline_access", roleClaims);
        Assert.DoesNotContain("uma_authorization", roleClaims);

        var gameRoles = transformed.GetGameRoles();
        Assert.Equal([GameRole.Enqueteur, GameRole.Analyste], gameRoles.OrderBy(r => r));
    }

    [Fact]
    public async Task TransformAsync_FlatRealmAccessRolesClaims_ProjectsOnlyBusinessGameRoles()
    {
        var principal = CreateAuthenticatedPrincipal(
            new Claim(KeycloakClaimsTransformation.RealmAccessRolesClaimType, EnqueteRoles.AgentDouble),
            new Claim(KeycloakClaimsTransformation.RealmAccessRolesClaimType, "offline_access"),
            new Claim(KeycloakClaimsTransformation.RealmAccessRolesClaimType, EnqueteRoles.MaitreDuJeu));

        var transformed = await _sut.TransformAsync(principal);

        var roleClaims = transformed.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();
        Assert.Equal(2, roleClaims.Count);
        Assert.Contains(EnqueteRoles.AgentDouble, roleClaims);
        Assert.Contains(EnqueteRoles.MaitreDuJeu, roleClaims);

        var gameRoles = transformed.GetGameRoles();
        Assert.Equal([GameRole.AgentDouble, GameRole.MaitreDuJeu], gameRoles.OrderBy(r => r));
    }

    [Fact]
    public async Task TransformAsync_JsonArrayRealmAccessRolesClaim_ProjectsOnlyBusinessGameRoles()
    {
        var principal = CreateAuthenticatedPrincipal(
            new Claim(
                KeycloakClaimsTransformation.RealmAccessRolesClaimType,
                """["enqueteur","uma_authorization","maitre_du_jeu"]"""));

        var transformed = await _sut.TransformAsync(principal);

        var gameRoles = transformed.GetGameRoles();
        Assert.Equal([GameRole.Enqueteur, GameRole.MaitreDuJeu], gameRoles.OrderBy(r => r));
    }

    [Theory]
    [InlineData("{malformed-json")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"other":["enqueteur"]}""")]
    [InlineData("""{"roles":"enqueteur"}""")]
    [InlineData("""{"roles":[123,null,true,"offline_access"]}""")]
    public async Task TransformAsync_MalformedOrInvalidRealmAccessJson_DoesNotThrowAndAddsNoRoles(string json)
    {
        var principal = CreateAuthenticatedPrincipal(
            new Claim(EnqueteClaimTypes.RealmAccess, json));

        var transformed = await _sut.TransformAsync(principal);

        Assert.Empty(transformed.FindAll(ClaimTypes.Role));
        Assert.Empty(transformed.GetGameRoles());
    }

    [Fact]
    public async Task TransformAsync_MalformedRealmAccessRolesJsonArray_DoesNotThrowAndAddsNoRoles()
    {
        var principal = CreateAuthenticatedPrincipal(
            new Claim(KeycloakClaimsTransformation.RealmAccessRolesClaimType, "[malformed"));

        var transformed = await _sut.TransformAsync(principal);

        Assert.Empty(transformed.FindAll(ClaimTypes.Role));
        Assert.Empty(transformed.GetGameRoles());
    }

    [Theory]
    [InlineData("0", "0", HabilitationLevel.Public)]
    [InlineData("1", "1", HabilitationLevel.Confidentiel)]
    [InlineData("2", "2", HabilitationLevel.Secret)]
    [InlineData("3", "3", HabilitationLevel.TopSecret)]
    [InlineData("Public", "0", HabilitationLevel.Public)]
    [InlineData("Confidentiel", "1", HabilitationLevel.Confidentiel)]
    [InlineData("Secret", "2", HabilitationLevel.Secret)]
    [InlineData("secret", "2", HabilitationLevel.Secret)]
    [InlineData("TopSecret", "3", HabilitationLevel.TopSecret)]
    public async Task TransformAsync_ValidHabilitation_NormalizesToCanonicalInteger(
        string rawHabilitation,
        string expectedClaimValue,
        HabilitationLevel expectedLevel)
    {
        var principal = CreateAuthenticatedPrincipal(
            new Claim(EnqueteClaimTypes.Habilitation, rawHabilitation));

        var transformed = await _sut.TransformAsync(principal);

        var habilitationClaim = Assert.Single(transformed.FindAll(EnqueteClaimTypes.Habilitation));
        Assert.Equal(expectedClaimValue, habilitationClaim.Value);
        Assert.Equal(expectedLevel, transformed.GetHabilitationLevel());
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("4")]
    [InlineData("99")]
    [InlineData("admin")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Public, TopSecret")]
    [InlineData("1, 2")]
    public async Task TransformAsync_InvalidOrOutOfRangeHabilitation_FallsBackToPublic(string rawHabilitation)
    {
        var principal = CreateAuthenticatedPrincipal(
            new Claim(EnqueteClaimTypes.Habilitation, rawHabilitation));

        var transformed = await _sut.TransformAsync(principal);

        var habilitationClaim = Assert.Single(transformed.FindAll(EnqueteClaimTypes.Habilitation));
        Assert.Equal("0", habilitationClaim.Value);
        Assert.Equal(HabilitationLevel.Public, transformed.GetHabilitationLevel());
    }

    [Fact]
    public async Task TransformAsync_MissingHabilitation_AddsCanonicalPublicClaim()
    {
        var principal = CreateAuthenticatedPrincipal();

        var transformed = await _sut.TransformAsync(principal);

        var habilitationClaim = Assert.Single(transformed.FindAll(EnqueteClaimTypes.Habilitation));
        Assert.Equal("0", habilitationClaim.Value);
        Assert.Equal(HabilitationLevel.Public, transformed.GetHabilitationLevel());
    }

    [Fact]
    public async Task TransformAsync_ConflictingMultipleHabilitationClaims_PreventsEscalation()
    {
        var principal = CreateAuthenticatedPrincipal(
            new Claim(EnqueteClaimTypes.Habilitation, "1"),
            new Claim(EnqueteClaimTypes.Habilitation, "3"));

        var transformed = await _sut.TransformAsync(principal);

        var habilitationClaim = Assert.Single(transformed.FindAll(EnqueteClaimTypes.Habilitation));
        Assert.Equal("1", habilitationClaim.Value);
        Assert.Equal(HabilitationLevel.Confidentiel, transformed.GetHabilitationLevel());
    }

    [Fact]
    public async Task TransformAsync_SubClaimWithoutNameIdentifier_ProjectsNameIdentifierAndGetUserId()
    {
        const string subjectId = "f47ac10b-58cc-4372-a567-0e02b2c3d479";
        var principal = CreateAuthenticatedPrincipal(
            new Claim(KeycloakClaimsTransformation.SubjectClaimType, subjectId));

        var transformed = await _sut.TransformAsync(principal);

        var nameIdClaim = Assert.Single(transformed.FindAll(ClaimTypes.NameIdentifier));
        Assert.Equal(subjectId, nameIdClaim.Value);
        Assert.Equal(subjectId, transformed.GetUserId());
    }

    [Fact]
    public async Task TransformAsync_ExistingNameIdentifier_DoesNotDuplicateOrOverwrite()
    {
        var principal = CreateAuthenticatedPrincipal(
            new Claim(ClaimTypes.NameIdentifier, "existing-id"),
            new Claim(KeycloakClaimsTransformation.SubjectClaimType, "sub-id"));

        var transformed = await _sut.TransformAsync(principal);

        var nameIdClaim = Assert.Single(transformed.FindAll(ClaimTypes.NameIdentifier));
        Assert.Equal("existing-id", nameIdClaim.Value);
        Assert.Equal("existing-id", transformed.GetUserId());
    }

    [Fact]
    public async Task TransformAsync_CalledTwice_IsStrictlyIdempotentAndDoesNotMutateOriginal()
    {
        var original = CreateAuthenticatedPrincipal(
            new Claim(KeycloakClaimsTransformation.SubjectClaimType, "user-123"),
            new Claim(KeycloakClaimsTransformation.PreferredUsernameClaimType, "alice"),
            new Claim(EnqueteClaimTypes.Habilitation, "Secret"),
            new Claim(EnqueteClaimTypes.RealmAccess, """{"roles":["enqueteur","offline_access"]}"""),
            new Claim(KeycloakClaimsTransformation.RealmAccessRolesClaimType, EnqueteRoles.Enqueteur));

        var first = await _sut.TransformAsync(original);
        var second = await _sut.TransformAsync(first);

        Assert.NotSame(original, first);
        Assert.NotSame(first, second);

        // Le principal source ne doit pas avoir été muté.
        Assert.Empty(original.FindAll(ClaimTypes.Role));
        Assert.Empty(original.FindAll(ClaimTypes.NameIdentifier));
        Assert.Equal("Secret", Assert.Single(original.FindAll(EnqueteClaimTypes.Habilitation)).Value);

        // Zéro doublon après deux passages.
        Assert.Single(second.FindAll(ClaimTypes.Role));
        Assert.Single(second.FindAll(EnqueteClaimTypes.Habilitation));
        Assert.Single(second.FindAll(ClaimTypes.NameIdentifier));
        Assert.Equal(EnqueteRoles.Enqueteur, second.FindFirstValue(ClaimTypes.Role));
        Assert.Equal("2", second.FindFirstValue(EnqueteClaimTypes.Habilitation));
        Assert.Equal("user-123", second.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal("alice", second.GetUserName());
    }

    [Fact]
    public async Task TransformAsync_UnauthenticatedPrincipal_ReturnsUnchangedWithoutRolesOrHabilitation()
    {
        var unauthenticatedIdentity = new ClaimsIdentity(
        [
            new Claim(KeycloakClaimsTransformation.SubjectClaimType, "anon-sub"),
            new Claim(EnqueteClaimTypes.RealmAccess, """{"roles":["maitre_du_jeu"]}""")
        ]);
        var principal = new ClaimsPrincipal(unauthenticatedIdentity);

        var result = await _sut.TransformAsync(principal);

        Assert.Same(principal, result);
        Assert.Empty(result.FindAll(ClaimTypes.Role));
        Assert.Empty(result.FindAll(EnqueteClaimTypes.Habilitation));
        Assert.Empty(result.FindAll(ClaimTypes.NameIdentifier));
        Assert.Empty(result.GetGameRoles());
        Assert.Equal(HabilitationLevel.Public, result.GetHabilitationLevel());
    }

    [Fact]
    public void AddKeycloakJwtAuthentication_RegistersKeycloakClaimsTransformation()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Keycloak:Authority"] = "http://localhost:8080/realms/enquete",
                ["Keycloak:Audience"] = "enquete-server",
                ["Keycloak:RequireHttpsMetadata"] = "false"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKeycloakJwtAuthentication(configuration);

        using var provider = services.BuildServiceProvider();
        var transformations = provider.GetServices<IClaimsTransformation>().ToList();

        Assert.Contains(transformations, t => t is KeycloakClaimsTransformation);
    }

    [Fact]
    public void ClaimsPrincipalExtensions_GetUserName_ReadsPreferredUsernameOrName()
    {
        var withNameClaimType = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(KeycloakClaimsTransformation.PreferredUsernameClaimType, "inspecteur.martin")],
            authenticationType: "Bearer",
            nameType: KeycloakClaimsTransformation.PreferredUsernameClaimType,
            roleType: ClaimTypes.Role));

        var withPreferredClaimOnly = CreateAuthenticatedPrincipal(
            new Claim(KeycloakClaimsTransformation.PreferredUsernameClaimType, "analyste.claire"));

        var emptyPrincipal = CreateAuthenticatedPrincipal();

        Assert.Equal("inspecteur.martin", withNameClaimType.GetUserName());
        Assert.Equal("analyste.claire", withPreferredClaimOnly.GetUserName());
        Assert.Null(emptyPrincipal.GetUserName());
    }

    private static ClaimsPrincipal CreateAuthenticatedPrincipal(params Claim[] claims)
    {
        var identity = new ClaimsIdentity(claims, authenticationType: "Bearer");
        return new ClaimsPrincipal(identity);
    }
}
