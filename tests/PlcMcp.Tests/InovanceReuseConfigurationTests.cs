using System.Text.Json;
using PlcMcp.Engineering.Inovance;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

public sealed class InovanceReuseConfigurationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reuse-config-" + Guid.NewGuid().ToString("N"));

    public InovanceReuseConfigurationTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Load_IsReadOnlyAndKeepsBuildDisabledByDefault()
    {
        var path = Save(Valid());
        var before = File.ReadAllBytes(path);
        var configuration = InovanceReuseConfigurationFile.Load(path);
        Assert.False(configuration.EnableOfflineBuild);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(Directory.Exists(configuration.WorkspaceRoot));
        Assert.False(Directory.Exists(configuration.StateRoot));
    }

    [Theory]
    [InlineData("unknown", "true")]
    [InlineData("timeoutSeconds", "0")]
    [InlineData("maxOutputBytes", "4194305")]
    [InlineData("workspaceRoot", "\"relative\"")]
    [InlineData("autoShopWorkerPath", "\"\"")]
    [InlineData("enableOfflineBuild", "\"true\"")]
    public void Load_RejectsUnknownInvalidAndIncompleteFields(string field, string value)
    {
        var node = JsonSerializer.SerializeToNode(Valid(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
        node[field] = System.Text.Json.Nodes.JsonNode.Parse(value);
        var path = Path.Combine(_root, "invalid.json");
        File.WriteAllText(path, node.ToJsonString());
        Assert.ThrowsAny<Exception>(() => InovanceReuseConfigurationFile.Load(path));
    }

    [Fact]
    public void Load_RejectsCaseVariantDuplicateFields()
    {
        var path = Save(Valid());
        File.WriteAllText(path, File.ReadAllText(path).TrimEnd('}') + ",\"WorkspaceRoot\":\"C:\\\\other\"}");
        Assert.Throws<ArgumentException>(() => InovanceReuseConfigurationFile.Load(path));
    }

    [Fact]
    public void Validate_RejectsOverlappingStateAndWorkspace()
    {
        var configuration = Valid();
        configuration.StateRoot = Path.Combine(configuration.WorkspaceRoot, "state");
        Assert.Throws<ArgumentException>(() => InovanceReuseConfigurationFile.Validate(configuration));
    }

    [Fact]
    public void Validate_RequiresCompleteInoProShopIdentity()
    {
        var configuration = Valid();
        configuration.AutoShopWorkerPath = configuration.AutoShopProfilePath = configuration.AutoShopInstallDirectory = "";
        configuration.InoProShopExecutablePath = Path.Combine(_root, "IDE.exe");
        configuration.InoProShopDriverPath = Path.Combine(_root, "offline_driver.py");
        configuration.InoProShopVersion = "1.9.1.6";
        configuration.InoProShopProfile = "Exact OEM Profile";
        Assert.Throws<ArgumentException>(() => InovanceReuseConfigurationFile.Validate(configuration));
        configuration.InoProShopDriverSha256 = new string('a', 64);
        InovanceReuseConfigurationFile.Validate(configuration);
    }

    private ReuseConfiguration Valid() => new()
    {
        WorkspaceRoot = Path.Combine(_root, "workspace"),
        StateRoot = Path.Combine(_root, "state"),
        PythonExecutablePath = Path.Combine(_root, "python.exe"),
        AutoShopWorkerPath = Path.Combine(_root, "autoshop_worker.py"),
        AutoShopProfilePath = Path.Combine(_root, "profile.json"),
        AutoShopInstallDirectory = Path.Combine(_root, "vendor")
    };

    private string Save(ReuseConfiguration configuration)
    {
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, JsonSerializer.Serialize(configuration, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
