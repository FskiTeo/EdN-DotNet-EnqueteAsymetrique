using Enquete.Server.Auth;
using Enquete.Server.Dispatching;
using Enquete.Server.Game;
using Enquete.Server.Hubs;
using Enquete.Server.Scenarios;
using Enquete.Server.Sessions;
using Enquete.Shared.Constants;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddSignalR(options =>
{
    options.AddFilter<TokenValidationHubFilter>();
});
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddGameSessionStore();
builder.Services.AddScenarioLoader();
builder.Services.AddClueDispatcher();
builder.Services.AddGameEngine();
builder.Services.AddGameClock();

var allowedOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? [];

builder.Services.AddCors(options =>
{
    options.AddPolicy("EnqueteClient", policy =>
    {
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

builder.Services.AddKeycloakJwtAuthentication(builder.Configuration);
builder.Services.AddAuthorization();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseCors("EnqueteClient");
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapHub<EnqueteHub>(EnqueteConstants.HubPath);

app.Run();

public partial class Program { }
