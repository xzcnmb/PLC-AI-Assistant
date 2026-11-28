using System.Text.Json;

namespace PlcMcp.Engineering.Tests;

public sealed class EngineeringJsonSchemaTests
{
    private const string Draft202012 = "https://json-schema.org/draft/2020-12/schema";

    [Theory]
    [InlineData("plc-engineering-project.schema.json", "projectId", "PLC Engineering Project")]
    [InlineData("ladder-ir.schema.json", "programId", "Ladder Program IR")]
    public void Schema_documents_are_valid_json_and_declare_strict_versioned_roots(
        string fileName,
        string requiredIdentifier,
        string expectedTitle)
    {
        using var schema = JsonDocument.Parse(File.ReadAllText(SchemaPath(fileName)));
        JsonElement root = schema.RootElement;

        Assert.Equal(Draft202012, root.GetProperty("$schema").GetString());
        Assert.Equal(expectedTitle, root.GetProperty("title").GetString());
        Assert.Equal("object", root.GetProperty("type").GetString());
        Assert.False(root.GetProperty("additionalProperties").GetBoolean());

        JsonElement required = root.GetProperty("required");
        Assert.Contains(required.EnumerateArray(), value => value.GetString() == "schemaVersion");
        Assert.Contains(required.EnumerateArray(), value => value.GetString() == requiredIdentifier);
        Assert.Equal("1.0", root.GetProperty("properties").GetProperty("schemaVersion").GetProperty("const").GetString());
    }

    [Fact]
    public void Project_schema_mirrors_domain_enums_and_rejects_unknown_nested_fields()
    {
        using var schema = JsonDocument.Parse(File.ReadAllText(SchemaPath("plc-engineering-project.schema.json")));
        JsonElement defs = schema.RootElement.GetProperty("$defs");

        Assert.Equal(new[] { "Siemens", "Omron", "Mitsubishi", "Inovance", "Keyence", "Generic", "Codesys", "Rockwell", "Beckhoff", "Schneider", "Delta", "Panasonic", "Wago" },
            Strings(defs.GetProperty("plcVendor").GetProperty("enum")));
        Assert.Equal(new[] { "Bool", "Int16", "UInt16", "Int32", "UInt32", "Real", "Double", "String" },
            Strings(defs.GetProperty("dataType").GetProperty("enum")));
        Assert.False(defs.GetProperty("variable").GetProperty("additionalProperties").GetBoolean());
        Assert.False(defs.GetProperty("stateMachine").GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("string", defs.GetProperty("variable").GetProperty("properties").GetProperty("vendorMapping").GetProperty("additionalProperties").GetProperty("type").GetString());
    }

    [Fact]
    public void Ladder_schema_covers_every_current_ir_kind_and_strict_nested_shapes()
    {
        using var schema = JsonDocument.Parse(File.ReadAllText(SchemaPath("ladder-ir.schema.json")));
        JsonElement defs = schema.RootElement.GetProperty("$defs");
        string[] kinds = Strings(defs.GetProperty("elementKind").GetProperty("enum"));

        Assert.Equal(Enum.GetNames<PlcMcp.Engineering.Ladder.LadderElementKind>(), kinds);
        Assert.False(defs.GetProperty("network").GetProperty("additionalProperties").GetBoolean());
        Assert.False(defs.GetProperty("node").GetProperty("additionalProperties").GetBoolean());
        Assert.False(defs.GetProperty("connection").GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("string", defs.GetProperty("node").GetProperty("properties").GetProperty("parameters").GetProperty("additionalProperties").GetProperty("type").GetString());
    }

    private static string[] Strings(JsonElement array)
        => array.EnumerateArray().Select(value => value.GetString()!).ToArray();

    private static string SchemaPath(string fileName)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "schemas", fileName);
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not locate repository schema '{fileName}'.");
    }
}
