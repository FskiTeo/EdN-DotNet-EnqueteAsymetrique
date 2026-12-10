using System.Text.Json;
using System.Text.Json.Nodes;
using Enquete.Server.Scenarios;
using Enquete.Shared.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Enquete.Tests.Scenarios;

public sealed class JsonScenarioLoaderTests
{
    [Fact]
    public void LoadFromJson_OperationVerreBrise_LoadsAllFieldsAndComputesSummary()
    {
        var scenarioPath = FindOperationVerreBrisePath();
        var json = File.ReadAllText(scenarioPath);

        var scenario = JsonScenarioLoader.LoadFromJson(json);

        Assert.Equal("operation-verre-brise", scenario.ScenarioId);
        Assert.Equal("Opération Verre Brisé", scenario.Title);
        Assert.False(string.IsNullOrWhiteSpace(scenario.Description));
        Assert.Equal(3, scenario.MinPlayers);
        Assert.Equal(4, scenario.MaxPlayers);

        Assert.Equal(3, scenario.Phases.Count);
        Assert.Equal(90, scenario.Phases.Single(p => p.Phase == GamePhase.Briefing).DurationSeconds);
        Assert.Equal(600, scenario.Phases.Single(p => p.Phase == GamePhase.Enquete).DurationSeconds);
        Assert.Equal(120, scenario.Phases.Single(p => p.Phase == GamePhase.Deliberation).DurationSeconds);

        Assert.Equal(4, scenario.Targets.Count);
        Assert.Contains(scenario.Targets, t => t.TargetId == "coffre_direction" && t.IsInspectable && t.IsSabotable);
        Assert.Contains(scenario.Targets, t => t.TargetId == "bureau_archives" && t.IsInspectable && !t.IsSabotable);

        Assert.Equal(4, scenario.Suspects.Count);
        var culprit = Assert.Single(scenario.Suspects, s => s.IsCulprit);
        Assert.Equal("suspect_delacroix", culprit.SuspectId);
        Assert.Equal(culprit.SuspectId, scenario.VictoryConditions.CulpritSuspectId);
        Assert.Equal(2, scenario.VictoryConditions.MaxFalseAccusations);
        Assert.Equal(2, scenario.VictoryConditions.SabotagesRequiredForAgentDouble);

        Assert.Equal(8, scenario.Clues.Count);
        var agentDoubleClue = scenario.Clues.Single(c => c.ClueId == "clue_canal_exfiltration");
        Assert.Equal(new[] { GameRole.AgentDouble }, agentDoubleClue.TargetRoles);
        Assert.Equal(HabilitationLevel.Confidentiel, agentDoubleClue.RequiredHabilitation);
        Assert.Equal(ConfidentialityLevel.SecretCamp, agentDoubleClue.Confidentiality);
        Assert.Equal("serveur_logs", agentDoubleClue.SourceTargetId);

        var gmClue = scenario.Clues.Single(c => c.ClueId == "clue_dossier_mj");
        Assert.Equal(new[] { GameRole.MaitreDuJeu }, gmClue.TargetRoles);
        Assert.Equal(HabilitationLevel.TopSecret, gmClue.RequiredHabilitation);
        Assert.Equal(ConfidentialityLevel.MaitreDuJeu, gmClue.Confidentiality);

        Assert.Equal(3, scenario.ScriptedEvents.Count);
        var unlockEvent = scenario.ScriptedEvents.Single(e => e.EventId == "evt_coupure_courant");
        Assert.Equal(GamePhase.Enquete, unlockEvent.TriggerPhase);
        Assert.Equal(120, unlockEvent.TriggerAfterSeconds);
        Assert.Equal("clue_alerte_intrusion", unlockEvent.UnlockClueId);
        Assert.Equal(new[] { GameRole.Enqueteur, GameRole.Analyste }, unlockEvent.TargetRoles);

        var summary = scenario.ToSummaryDto();
        Assert.Equal("operation-verre-brise", summary.ScenarioId);
        Assert.Equal("Opération Verre Brisé", summary.Title);
        Assert.Equal(3, summary.MinPlayers);
        Assert.Equal(4, summary.MaxPlayers);
        // 90 + 600 + 120 = 810s -> ceil(810 / 60) = 14 min
        Assert.Equal(14, summary.DurationMinutes);
    }

    [Theory]
    [InlineData(30, 1)]
    [InlineData(60, 1)]
    [InlineData(61, 2)]
    [InlineData(120, 2)]
    [InlineData(121, 3)]
    public void ToSummaryDto_RoundsActiveDurationMinutesProperlyWithMinimumOne(
        int durationSeconds,
        int expectedMinutes)
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["phases"] = new JsonArray
            {
                new JsonObject
                {
                    ["phase"] = "Enquete",
                    ["durationSeconds"] = durationSeconds
                }
            };
            node["scriptedEvents"] = new JsonArray();
        }).ToJsonString();

        var scenario = JsonScenarioLoader.LoadFromJson(json);

        Assert.Equal(expectedMinutes, scenario.ToSummaryDto().DurationMinutes);
    }

    [Theory]
    [InlineData("\"enqueteur\"", GameRole.Enqueteur)]
    [InlineData("\"analyste\"", GameRole.Analyste)]
    [InlineData("\"agent_double\"", GameRole.AgentDouble)]
    [InlineData("\"maitre_du_jeu\"", GameRole.MaitreDuJeu)]
    [InlineData("\"AgentDouble\"", GameRole.AgentDouble)]
    [InlineData("\"agentdouble\"", GameRole.AgentDouble)]
    [InlineData("\"MAITREDUJEU\"", GameRole.MaitreDuJeu)]
    [InlineData("\"Enqueteur\"", GameRole.Enqueteur)]
    public void KeycloakGameRoleJsonConverter_ValidRoleFormats_DeserializesAndRoundTripsSnakeCase(
        string jsonToken,
        GameRole expectedRole)
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new KeycloakGameRoleJsonConverter());

        var parsed = JsonSerializer.Deserialize<GameRole>(jsonToken, options);
        Assert.Equal(expectedRole, parsed);

        var serialized = JsonSerializer.Serialize(parsed, options);
        Assert.Equal($"\"{expectedRole.ToKeycloakRole()}\"", serialized);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("\"2\"")]
    [InlineData("\"0\"")]
    [InlineData("\"-1\"")]
    [InlineData("\"inconnu\"")]
    [InlineData("\"\"")]
    [InlineData("null")]
    [InlineData("true")]
    public void KeycloakGameRoleJsonConverter_InvalidOrAmbiguousValues_ThrowsJsonException(string invalidToken)
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new KeycloakGameRoleJsonConverter());

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GameRole>(invalidToken, options));
    }

    [Theory]
    [InlineData("{ invalid json")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    public void LoadFromJson_MalformedOrEmptyJson_ThrowsScenarioValidationException(string json)
    {
        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_UnknownRoleInClue_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["clues"]![0]!["targetRoles"] = new JsonArray("super_admin");
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_NumericRoleInClue_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["clues"]![0]!["targetRoles"] = new JsonArray(2);
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_CSharpEnumRoleNameCaseInsensitive_Succeeds()
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["clues"]![0]!["targetRoles"] = new JsonArray("AgentDouble", "maitreDuJeu");
        }).ToJsonString();

        var scenario = JsonScenarioLoader.LoadFromJson(json);

        Assert.Equal(new[] { GameRole.AgentDouble, GameRole.MaitreDuJeu }, scenario.Clues[0].TargetRoles);
    }

    [Fact]
    public void LoadFromJson_InvalidCulpritSuspectId_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["victoryConditions"]!["culpritSuspectId"] = "suspect_inexistant";
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_CulpritSuspectIdMatchesInnocentSuspect_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["victoryConditions"]!["culpritSuspectId"] = "suspect_innocent";
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_MultipleCulprits_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["suspects"]![1]!["isCulprit"] = true;
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_NoCulprit_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["suspects"]![0]!["isCulprit"] = false;
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_DuplicateClueId_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            var clues = (JsonArray)node["clues"]!;
            clues.Add(clues[0]!.DeepClone());
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_DuplicateTargetId_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            var targets = (JsonArray)node["targets"]!;
            targets.Add(targets[0]!.DeepClone());
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_UnknownSourceTargetId_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["clues"]![0]!["sourceTargetId"] = "cible_inconnue";
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_UnknownUnlockClueId_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["scriptedEvents"]![0]!["unlockClueId"] = "indice_inconnu";
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_MinPlayersGreaterThanMaxPlayers_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["minPlayers"] = 5;
            node["maxPlayers"] = 3;
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_MinPlayersBelowTwo_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["minPlayers"] = 1;
            node["maxPlayers"] = 3;
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    public void LoadFromJson_PhaseDurationZeroOrNegative_ThrowsScenarioValidationException(int duration)
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["phases"]![0]!["durationSeconds"] = duration;
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_DuplicatePhase_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            var phases = (JsonArray)node["phases"]!;
            phases.Add(phases[0]!.DeepClone());
        }).ToJsonString();

        Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
    }

    [Fact]
    public void LoadFromJson_InvalidVictoryThresholds_ThrowsScenarioValidationException()
    {
        var json = BuildValidScenarioNode(node =>
        {
            node["victoryConditions"]!["maxFalseAccusations"] = 0;
            node["victoryConditions"]!["sabotagesRequiredForAgentDouble"] = 0;
        }).ToJsonString();

        var ex = Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromJson(json));
        Assert.True(ex.Errors.Count >= 2);
    }

    [Fact]
    public void LoadFromDirectory_DuplicateScenarioIdAcrossFiles_ThrowsScenarioValidationException()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "one.json"),
                BuildValidScenarioNode(n => n["scenarioId"] = "dup-id").ToJsonString());
            File.WriteAllText(
                Path.Combine(tempDir, "two.json"),
                BuildValidScenarioNode(n => n["scenarioId"] = "DUP-ID").ToJsonString());

            Assert.Throws<ScenarioValidationException>(() => JsonScenarioLoader.LoadFromDirectory(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Provider_ListScenariosIsDeterministicAndTryGetScenarioHandlesPresentAndAbsent()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "01_zeta.json"),
                BuildValidScenarioNode(n =>
                {
                    n["scenarioId"] = "zeta-scenario";
                    n["title"] = "Zeta";
                }).ToJsonString());

            File.WriteAllText(
                Path.Combine(tempDir, "99_alpha.json"),
                BuildValidScenarioNode(n =>
                {
                    n["scenarioId"] = "alpha-scenario";
                    n["title"] = "Alpha";
                }).ToJsonString());

            IScenarioProvider provider = new JsonScenarioLoader(tempDir);

            var summaries = provider.ListScenarios();
            Assert.Equal(new[] { "alpha-scenario", "zeta-scenario" }, summaries.Select(s => s.ScenarioId).ToArray());
            Assert.Equal(new[] { "alpha-scenario", "zeta-scenario" }, provider.GetAllScenarios().Select(s => s.ScenarioId).ToArray());

            Assert.True(provider.TryGetScenario("zeta-scenario", out var found));
            Assert.NotNull(found);
            Assert.Equal("Zeta", found.Title);

            Assert.False(provider.TryGetScenario("absent-scenario", out var missing));
            Assert.Null(missing);

            Assert.False(provider.TryGetScenario("  ", out var blank));
            Assert.Null(blank);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void AddScenarioLoader_UsesContentRootScenariosDirectoryByDefaultAndExplicitDirectoryWhenProvided()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var defaultScenariosDir = Path.Combine(tempRoot, "Scenarios");
            Directory.CreateDirectory(defaultScenariosDir);
            File.WriteAllText(
                Path.Combine(defaultScenariosDir, "default.json"),
                BuildValidScenarioNode(n => n["scenarioId"] = "default-scenario").ToJsonString());

            var customDir = Path.Combine(tempRoot, "Custom");
            Directory.CreateDirectory(customDir);
            File.WriteAllText(
                Path.Combine(customDir, "custom.json"),
                BuildValidScenarioNode(n => n["scenarioId"] = "custom-scenario").ToJsonString());

            var defaultServices = new ServiceCollection();
            defaultServices.AddSingleton<IHostEnvironment>(new FakeHostEnvironment(tempRoot));
            defaultServices.AddScenarioLoader();
            using var defaultProviderScope = defaultServices.BuildServiceProvider();
            var defaultScenarioProvider = defaultProviderScope.GetRequiredService<IScenarioProvider>();
            Assert.True(defaultScenarioProvider.TryGetScenario("default-scenario", out _));
            Assert.Same(defaultScenarioProvider, defaultProviderScope.GetRequiredService<IScenarioProvider>());

            var customServices = new ServiceCollection();
            customServices.AddScenarioLoader(customDir);
            using var customProviderScope = customServices.BuildServiceProvider();
            var customScenarioProvider = customProviderScope.GetRequiredService<IScenarioProvider>();
            Assert.True(customScenarioProvider.TryGetScenario("custom-scenario", out _));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static JsonObject BuildValidScenarioNode(Action<JsonObject>? mutate = null)
    {
        var root = new JsonObject
        {
            ["scenarioId"] = "scenario-test",
            ["title"] = "Scénario de test",
            ["description"] = "Description valide de test.",
            ["minPlayers"] = 2,
            ["maxPlayers"] = 4,
            ["phases"] = new JsonArray
            {
                new JsonObject
                {
                    ["phase"] = "Briefing",
                    ["durationSeconds"] = 60,
                    ["description"] = "Briefing"
                },
                new JsonObject
                {
                    ["phase"] = "Enquete",
                    ["durationSeconds"] = 300,
                    ["description"] = "Enquête"
                }
            },
            ["targets"] = new JsonArray
            {
                new JsonObject
                {
                    ["targetId"] = "target_1",
                    ["label"] = "Cible 1",
                    ["isInspectable"] = true,
                    ["isSabotable"] = true,
                    ["allowedRoles"] = new JsonArray()
                }
            },
            ["suspects"] = new JsonArray
            {
                new JsonObject
                {
                    ["suspectId"] = "suspect_culprit",
                    ["displayName"] = "Suspect Coupable",
                    ["isCulprit"] = true
                },
                new JsonObject
                {
                    ["suspectId"] = "suspect_innocent",
                    ["displayName"] = "Suspect Innocent",
                    ["isCulprit"] = false
                }
            },
            ["clues"] = new JsonArray
            {
                new JsonObject
                {
                    ["clueId"] = "clue_1",
                    ["title"] = "Indice 1",
                    ["content"] = "Contenu confidentiel",
                    ["confidentiality"] = "Restreint",
                    ["requiredHabilitation"] = "Confidentiel",
                    ["targetRoles"] = new JsonArray("enqueteur"),
                    ["sourceTargetId"] = "target_1",
                    ["isInitialBriefingClue"] = false
                }
            },
            ["scriptedEvents"] = new JsonArray
            {
                new JsonObject
                {
                    ["eventId"] = "evt_1",
                    ["triggerPhase"] = "Enquete",
                    ["triggerAfterSeconds"] = 30,
                    ["message"] = "Un événement survient.",
                    ["unlockClueId"] = "clue_1",
                    ["targetRoles"] = new JsonArray("enqueteur", "analyste")
                }
            },
            ["victoryConditions"] = new JsonObject
            {
                ["culpritSuspectId"] = "suspect_culprit",
                ["maxFalseAccusations"] = 2,
                ["sabotagesRequiredForAgentDouble"] = 2
            }
        };

        mutate?.Invoke(root);
        return root;
    }

    private static string FindOperationVerreBrisePath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(
                current.FullName,
                "Enquete.Server",
                "Scenarios",
                "operation-verre-brise.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException(
            $"Impossible de localiser 'Enquete.Server/Scenarios/operation-verre-brise.json' depuis '{AppContext.BaseDirectory}'.");
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "enquete-scenarios-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class FakeHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Enquete.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
