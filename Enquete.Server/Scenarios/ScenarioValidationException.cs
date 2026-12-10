namespace Enquete.Server.Scenarios;

/// <summary>
/// Exception levée lorsqu'un fichier ou payload de scénario échoue au parsing ou à la validation métier.
/// </summary>
public sealed class ScenarioValidationException : Exception
{
    public IReadOnlyList<string> Errors { get; }
    public string? ScenarioId { get; }

    public ScenarioValidationException(string message, string? scenarioId = null)
        : base(message)
    {
        ScenarioId = scenarioId;
        Errors = [message];
    }

    public ScenarioValidationException(string message, Exception innerException, string? scenarioId = null)
        : base(message, innerException)
    {
        ScenarioId = scenarioId;
        Errors = [message];
    }

    public ScenarioValidationException(IReadOnlyList<string> errors, string? scenarioId = null)
        : base(FormatMessage(errors, scenarioId))
    {
        ArgumentNullException.ThrowIfNull(errors);
        ScenarioId = scenarioId;
        Errors = errors;
    }

    private static string FormatMessage(IReadOnlyList<string> errors, string? scenarioId)
    {
        var prefix = string.IsNullOrWhiteSpace(scenarioId)
            ? "Le scénario est invalide"
            : $"Le scénario '{scenarioId}' est invalide";

        return errors.Count == 0
            ? $"{prefix}."
            : $"{prefix} : {string.Join(" | ", errors)}";
    }
}
