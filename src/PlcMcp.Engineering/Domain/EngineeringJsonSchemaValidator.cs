using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Json.Schema;

namespace PlcMcp.Engineering.Domain;

public enum EngineeringSchemaKind
{
    Project,
    Ladder,
    RequirementAnalysisProposal
}

public sealed record EngineeringSchemaDiagnostic(string Code, string Message, string Path);

public sealed record EngineeringSchemaValidationResult(
    bool Passed,
    IReadOnlyList<EngineeringSchemaDiagnostic> Diagnostics);

/// <summary>
/// Performs Draft 2020-12 JSON Schema validation for the public engineering payloads.
/// Domain reference and graph-semantic checks remain the responsibility of the domain validators.
/// </summary>
public static class EngineeringJsonSchemaValidator
{
    private const int MaximumDiagnostics = 100;
    private static readonly ConcurrentDictionary<EngineeringSchemaKind, Lazy<JsonSchema>> Schemas = new();

    public static EngineeringSchemaValidationResult Validate(EngineeringSchemaKind kind, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Failed("E_SCHEMA_JSON_INVALID", "JSON input must not be empty.", "");
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            return Validate(kind, document.RootElement);
        }
        catch (JsonException)
        {
            return Failed("E_SCHEMA_JSON_INVALID", "Input is not valid JSON.", "");
        }
    }

    public static EngineeringSchemaValidationResult Validate(EngineeringSchemaKind kind, JsonElement instance)
    {
        if (!Enum.IsDefined(kind))
            return Failed("E_SCHEMA_KIND_UNSUPPORTED", "The requested engineering schema kind is unsupported.", "");

        try
        {
            JsonSchema schema = Schemas.GetOrAdd(kind, static value => new Lazy<JsonSchema>(
                () => LoadSchema(value), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            EvaluationOptions options = EvaluationOptions.From(EvaluationOptions.Default);
            options.OutputFormat = OutputFormat.List;
            EvaluationResults evaluation = schema.Evaluate(instance, options);
            if (evaluation.IsValid)
                return new EngineeringSchemaValidationResult(true, Array.Empty<EngineeringSchemaDiagnostic>());

            var diagnostics = new List<EngineeringSchemaDiagnostic>();
            bool truncated = false;
            AddDiagnostics(evaluation, diagnostics, ref truncated);
            if (diagnostics.Count == 0)
                diagnostics.Add(new("E_SCHEMA_INVALID", "Input does not satisfy the engineering schema.", ToPath(evaluation.InstanceLocation)));

            if (truncated)
                diagnostics.Add(new("E_SCHEMA_DIAGNOSTICS_TRUNCATED", "Additional schema diagnostics were omitted.", ""));

            return new EngineeringSchemaValidationResult(false, diagnostics);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or ArgumentException or JsonSchemaException)
        {
            // Schema loading failures are deliberately normalized; raw exceptions can contain local paths
            // or implementation details and should not cross the MCP boundary.
            return Failed("E_SCHEMA_VALIDATOR_UNAVAILABLE", "The engineering JSON Schema validator is unavailable.", "");
        }
    }

    private static void AddDiagnostics(EvaluationResults current, ICollection<EngineeringSchemaDiagnostic> diagnostics, ref bool truncated)
    {
        if (diagnostics.Count >= MaximumDiagnostics - 1)
        {
            truncated = true;
            return;
        }

        if (current.Errors is { Count: > 0 })
        {
            foreach (string keyword in current.Errors.Keys.OrderBy(value => value, StringComparer.Ordinal))
            {
                if (diagnostics.Count >= MaximumDiagnostics - 1)
                {
                    truncated = true;
                    return;
                }

                string safeKeyword = SanitizeKeyword(keyword);
                bool additionalProperty = string.Equals(safeKeyword, "invalid", StringComparison.OrdinalIgnoreCase);
                string code = additionalProperty ? "E_SCHEMA_ADDITIONAL_PROPERTY" : "E_SCHEMA_" + safeKeyword.ToUpperInvariant();
                string message = additionalProperty
                    ? "Input contains a property not defined by the engineering schema."
                    : $"Input violates the JSON Schema '{safeKeyword}' constraint.";
                diagnostics.Add(new(code, message, ToPath(current.InstanceLocation)));
            }
        }

        if (current.Details is null)
            return;

        foreach (EvaluationResults child in current.Details)
        {
            if (truncated)
                return;
            AddDiagnostics(child, diagnostics, ref truncated);
        }
    }

    private static string SanitizeKeyword(string keyword)
    {
        string safe = new(keyword.Where(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_').Take(40).ToArray());
        return safe.Length == 0 ? "invalid" : safe;
    }

    private static string ToPath(Json.Pointer.JsonPointer pointer)
    {
        string value = pointer.ToString();
        return string.IsNullOrEmpty(value) ? "" : value;
    }

    private static JsonSchema LoadSchema(EngineeringSchemaKind kind)
    {
        string fileName = kind switch
        {
            EngineeringSchemaKind.Project => "plc-engineering-project.schema.json",
            EngineeringSchemaKind.Ladder => "ladder-ir.schema.json",
            EngineeringSchemaKind.RequirementAnalysisProposal => "requirement-analysis-proposal.schema.json",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        var buildOptions = new BuildOptions { SchemaRegistry = new SchemaRegistry() };
        if (kind == EngineeringSchemaKind.RequirementAnalysisProposal)
        {
            _ = JsonSchema.FromText(ReadEmbeddedSchema("plc-engineering-project.schema.json"), buildOptions,
                new Uri("https://plc-mcp.invalid/schemas/plc-engineering-project.schema.json"));
        }

        string text = ReadEmbeddedSchema(fileName);
        return JsonSchema.FromText(text, buildOptions, new Uri($"https://plc-mcp.invalid/schemas/{fileName}"));
    }

    private static string ReadEmbeddedSchema(string fileName)
    {
        string resourceName = $"PlcMcp.Engineering.Schemas.{fileName}";
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException("Engineering JSON Schema resource is unavailable.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static EngineeringSchemaValidationResult Failed(string code, string message, string path)
        => new(false, [new EngineeringSchemaDiagnostic(code, message, path)]);
}
