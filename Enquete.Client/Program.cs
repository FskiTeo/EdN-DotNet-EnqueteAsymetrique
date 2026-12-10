using System.Security.Claims;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Enquete.Client;
using Enquete.Client.Auth;
using Enquete.Client.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(sp => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });

builder.Services.AddOidcAuthentication(options =>
{
    if (builder.Configuration.GetSection("Oidc:DefaultScopes").Exists())
    {
        options.ProviderOptions.DefaultScopes.Clear();
    }

    builder.Configuration.Bind("Oidc", options.ProviderOptions);
    options.UserOptions.NameClaim = "preferred_username";
    options.UserOptions.RoleClaim = ClaimTypes.Role;
})
.AddAccountClaimsPrincipalFactory<KeycloakAccountClaimsPrincipalFactory>();

builder.Services.AddScoped<EnqueteHubClient>();

await builder.Build().RunAsync();
