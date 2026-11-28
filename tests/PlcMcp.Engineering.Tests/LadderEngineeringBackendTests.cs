using System.Security.Cryptography;
using System.Text;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Vendors.Abstractions;

namespace PlcMcp.Engineering.Tests;

public sealed class LadderEngineeringBackendTests
{
    private static readonly EngineeringTarget Target = new(PlcVendor.Generic, "offline-mock", "mock-cpu", "Mock IDE", "1.0", "1.0");

    [Fact]
    public async Task MockLifecycleUsesIndependentCopyAndExportsHashVerifiedNonNativeContent()
    {
        ILadderEngineeringBackend backend = new MockLadderEngineeringBackend(Target);
        var nodes = new List<LadderNode> { new() { Id = "comment", Kind = LadderElementKind.RungComment, Comment = "original" } };
        var request = Request(new LadderProgram { ProgramId = "MAIN", Networks = [new() { Id = "N1", Nodes = nodes }] });

        BackendArtifactResult generated = await backend.GenerateProjectAsync(request);
        Assert.True(generated.Success);
        nodes.Clear(); // Caller mutations must not change the generated working copy.
        BackendBuildResult built = await backend.BuildAsync("work");
        Assert.True(built.Compilation.Succeeded);
        Assert.False(built.VendorCompileExecuted);
        Assert.True(built.IsSimulation);
        Assert.True((await backend.SaveProjectAsync("work")).Success);
        Assert.True((await backend.ReopenProjectAsync("work")).Success);
        BackendArtifactResult exported = await backend.ExportProjectAsync("work");

        Assert.True(exported.Success);
        Assert.Equal(CapabilityStatus.Experimental, exported.Status);
        Assert.True(exported.IsSimulation);
        Assert.False(exported.IsVendorNativePackage);
        Assert.False(exported.Persisted);
        BackendArtifact artifact = Assert.Single(exported.Artifacts);
        Assert.Contains("original", artifact.Content, StringComparison.Ordinal);
        byte[] bytes = Encoding.UTF8.GetBytes(artifact.Content);
        Assert.Equal(bytes.Length, artifact.Descriptor.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), artifact.Descriptor.Sha256);
        Assert.Equal("mock-ladder-project-json", artifact.Descriptor.ArtifactType);
    }

    [Fact]
    public async Task CapabilitiesAreBoundToExactTargetAndNeverClaimVendorCompilation()
    {
        var backend = new MockLadderEngineeringBackend(Target);
        BackendCapabilityReport matched = await backend.GetCapabilitiesAsync(Target);
        Assert.True(matched.ExactTargetMatched);
        Assert.True(matched.IsSimulation);
        Assert.False(matched.LocalInstallationChecked);
        Assert.False(matched.NativeLadderVerified);
        Assert.Equal(CapabilityStatus.Experimental, matched.Status);
        Assert.Contains(matched.Operations, c => c.Name == "vendor_compile" && c.Status == CapabilityStatus.Unsupported);
        Assert.Contains(matched.Operations, c => c.Name == "native_ladder_project" && c.Status == CapabilityStatus.Unsupported);
        Assert.DoesNotContain(matched.Operations, c => c.Status == CapabilityStatus.Supported);

        foreach (EngineeringTarget mismatch in new[]
        {
            Target with { Vendor = PlcVendor.Codesys }, Target with { ProductLine = "other" },
            Target with { CpuModel = "other" }, Target with { IdeName = "other" },
            Target with { IdeVersion = "2.0" }, Target with { RuntimeVersion = "2.0" }
        })
        {
            BackendCapabilityReport report = await backend.GetCapabilitiesAsync(mismatch);
            Assert.Equal(CapabilityStatus.Unsupported, report.Status);
            Assert.False(report.ExactTargetMatched);
            Assert.Empty(report.SupportedNodeKinds);
            Assert.All(report.Operations, c => Assert.Equal(CapabilityStatus.Unsupported, c.Status));
        }
    }

    [Fact]
    public async Task UnsupportedNodeRefusesGenerationWithoutCreatingWorkspace()
    {
        var backend = new MockLadderEngineeringBackend(Target);
        var program = new LadderProgram
        {
            ProgramId = "MAIN",
            Networks = [new() { Id = "N1", Nodes = [new() { Id = "vendor", Kind = LadderElementKind.VendorInstruction }] }]
        };
        BackendArtifactResult result = await backend.GenerateProjectAsync(Request(program));
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "E_BACKEND_UNSUPPORTED_NODE" && d.Path == "networks[N1].nodes[vendor]");
        Assert.Empty(result.Artifacts);
        BackendBuildResult build = await backend.BuildAsync("work");
        Assert.False(build.Compilation.Succeeded);
        Assert.Contains(build.Compilation.Diagnostics, d => d.Code == "E_BACKEND_WORKSPACE_NOT_FOUND");
    }

    [Fact]
    public async Task LifecycleRejectsOutOfOrderCallsAndDuplicateWorkspace()
    {
        var backend = new MockLadderEngineeringBackend(Target);
        Assert.True((await backend.GenerateProjectAsync(Request())).Success);
        Assert.False((await backend.GenerateProjectAsync(Request())).Success);
        Assert.False((await backend.SaveProjectAsync("work")).Success);
        Assert.False((await backend.ReopenProjectAsync("work")).Success);
        Assert.False((await backend.ExportProjectAsync("work")).Success);
        Assert.True((await backend.BuildAsync("work")).Compilation.Succeeded);
        Assert.True((await backend.SaveProjectAsync("work")).Success);
        Assert.False((await backend.ExportProjectAsync("work")).Success);
        Assert.True((await backend.ReopenProjectAsync("work")).Success);
        Assert.True((await backend.ExportProjectAsync("work")).Success);
    }

    [Fact]
    public async Task EveryStageHonorsCancellationWithoutAdvancingLifecycle()
    {
        var backend = new MockLadderEngineeringBackend(Target);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.GetCapabilitiesAsync(Target, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.GenerateProjectAsync(Request(), cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.BuildAsync("work", cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.SaveProjectAsync("work", cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.ReopenProjectAsync("work", cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.ExportProjectAsync("work", cancellation.Token));
        Assert.True((await backend.GenerateProjectAsync(Request())).Success);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.BuildAsync("work", cancellation.Token));
        Assert.False((await backend.SaveProjectAsync("work")).Success);
    }

    [Fact]
    public async Task DiagnosticsAndInputAreBoundedAndUnsupportedTargetFailsClosed()
    {
        var backend = new MockLadderEngineeringBackend(Target);
        var program = new LadderProgram
        {
            ProgramId = "MAIN",
            Networks = [new() { Id = "N1", Nodes = Enumerable.Range(0, 150).Select(i => new LadderNode { Id = $"n{i}", Kind = LadderElementKind.VendorInstruction }).ToArray() }]
        };
        BackendArtifactResult result = await backend.GenerateProjectAsync(Request(program));
        Assert.False(result.Success);
        Assert.Equal(MockLadderEngineeringBackend.MaximumDiagnostics, result.Diagnostics.Count);
        Assert.Equal("E_BACKEND_DIAGNOSTICS_TRUNCATED", result.Diagnostics[^1].Code);
        Assert.True((await backend.GenerateProjectAsync(Request() with { Target = Target with { Vendor = PlcVendor.Codesys } })).Status == CapabilityStatus.Unsupported);

        var largeProgram = new LadderProgram { ProgramId = new string('a', MockLadderEngineeringBackend.MaximumPayloadChars + 1) };
        BackendArtifactResult budget = await backend.GenerateProjectAsync(Request(largeProgram));
        Assert.False(budget.Success);
        Assert.Contains(budget.Diagnostics, d => d.Code == "E_BACKEND_PAYLOAD_BUDGET");
        Assert.True((await backend.GenerateProjectAsync(Request())).Success);
    }

    [Fact]
    public async Task TemplateSnapshotCannotPointAtOriginalOrClaimWritableSource()
    {
        var backend = new MockLadderEngineeringBackend(Target);
        var source = new ProjectSnapshot("original.project", "original.project", new string('0', 64), 1, DateTimeOffset.UtcNow);
        BackendArtifactResult result = await backend.GenerateProjectAsync(Request() with { TemplateSnapshot = source });
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "E_BACKEND_WORKCOPY_REQUIRED");
        result = await backend.GenerateProjectAsync(Request() with { TemplateSnapshot = source with { WorkingPath = "copy.project", ReadOnly = false } });
        Assert.False(result.Success);
        Assert.True((await backend.GenerateProjectAsync(Request())).Success);
    }

    [Fact]
    public async Task InvalidCollectionsVersionsAndConflictingProjectTargetFailClosed()
    {
        var backend = new MockLadderEngineeringBackend(Target);
        BackendArtifactResult invalidProject = await backend.GenerateProjectAsync(Request() with
        {
            Project = new EngineeringProject { ProjectId = "demo", Name = "Demo", Variables = null! }
        });
        Assert.Contains(invalidProject.Diagnostics, d => d.Code == "E_NULL_ENTRY");
        BackendArtifactResult invalidConnection = await backend.GenerateProjectAsync(Request(new LadderProgram
        {
            ProgramId = "MAIN", Networks = [new() { Id = "N1", Connections = [null!] }]
        }));
        Assert.Contains(invalidConnection.Diagnostics, d => d.Code == "E_NULL_ENTRY");
        BackendArtifactResult unknownVersion = await backend.GenerateProjectAsync(Request(new LadderProgram { ProgramId = "MAIN", SchemaVersion = "99.0" }));
        Assert.Contains(unknownVersion.Diagnostics, d => d.Code == "E_SCHEMA_VERSION");
        BackendArtifactResult conflictingTarget = await backend.GenerateProjectAsync(Request() with
        {
            Project = new EngineeringProject { ProjectId = "demo", Name = "Demo", CpuModel = "different-cpu" }
        });
        Assert.Contains(conflictingTarget.Diagnostics, d => d.Code == "E_BACKEND_TARGET_MISMATCH");
        Assert.True((await backend.GenerateProjectAsync(Request())).Success);
    }

    [Fact]
    public async Task TimerOnCapabilityIsAnExperimentalSimulationGateBoundToTheExactTarget()
    {
        var backend = new MockLadderEngineeringBackend(Target);
        BackendCapabilityReport matched = await backend.GetCapabilitiesAsync(Target);
        Assert.Contains(LadderElementKind.TimerOn, matched.SupportedNodeKinds);
        Assert.DoesNotContain("TimerOn", matched.UnsupportedInstructions);
        Assert.Contains(matched.Operations, c => c.Name == "timer_on" && c.Status == CapabilityStatus.Experimental);
        Assert.All(matched.Operations, c => Assert.NotEqual(CapabilityStatus.Supported, c.Status));
        Assert.Contains(matched.Evidence, e => e.Contains("no timer runs", StringComparison.Ordinal));

        foreach (EngineeringTarget mismatch in new[] { Target with { Vendor = PlcVendor.Codesys }, Target with { IdeVersion = "2.0" } })
        {
            BackendCapabilityReport report = await backend.GetCapabilitiesAsync(mismatch);
            Assert.DoesNotContain(LadderElementKind.TimerOn, report.SupportedNodeKinds);
            Assert.All(report.Operations, c => Assert.Equal(CapabilityStatus.Unsupported, c.Status));
        }
    }

    [Fact]
    public async Task ValidTimerOnPassesTheGateAndSurvivesTheFullSimulatedLifecycle()
    {
        var backend = new MockLadderEngineeringBackend(Target);
        BackendArtifactResult generated = await backend.GenerateProjectAsync(TonRequest());
        Assert.True(generated.Success);
        Assert.Empty(generated.Diagnostics);

        BackendBuildResult built = await backend.BuildAsync("work");
        Assert.True(built.Compilation.Succeeded);
        Assert.True(built.IsSimulation);
        Assert.False(built.VendorCompileExecuted);
        Assert.True((await backend.SaveProjectAsync("work")).Success);
        Assert.True((await backend.ReopenProjectAsync("work")).Success);
        BackendArtifactResult exported = await backend.ExportProjectAsync("work");
        Assert.True(exported.Success);
        Assert.True(exported.IsSimulation);
        Assert.False(exported.IsVendorNativePackage);
        Assert.False(exported.Persisted);
        string content = Assert.Single(exported.Artifacts).Content;
        Assert.Contains("\"TimerOn\"", content, StringComparison.Ordinal);
        Assert.Contains("1500", content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]          // presetMs absent
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-100")]
    [InlineData("+1500")]
    [InlineData("1500.5")]
    [InlineData(" 1500")]
    [InlineData("abc")]
    [InlineData("2147483648")]  // outside int range
    [InlineData("86400001")]    // above MaximumTimerPresetMs
    public async Task InvalidTimerPresetBlocksGenerateAndLeavesNoWorkspaceForBuild(string? preset)
    {
        var backend = new MockLadderEngineeringBackend(Target);
        var parameters = new Dictionary<string, string>();
        if (preset is not null)
            parameters["presetMs"] = preset;
        BackendArtifactResult result = await backend.GenerateProjectAsync(TonRequest(TonProgram(TimerNode(LadderElementKind.TimerOn, parameters))));
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "E_BACKEND_TIMER_PRESET"
            && d.Path == "networks[N1].nodes[ton1].parameters.presetMs");
        Assert.Empty(result.Artifacts);
        BackendBuildResult build = await backend.BuildAsync("work");
        Assert.False(build.Compilation.Succeeded);
        Assert.Contains(build.Compilation.Diagnostics, d => d.Code == "E_BACKEND_WORKSPACE_NOT_FOUND");
        Assert.DoesNotContain(build.Compilation.Diagnostics, d => d.Code == "I_BACKEND_MOCK_BUILD");
        Assert.True((await backend.GenerateProjectAsync(TonRequest())).Success);
    }

    [Fact]
    public async Task TimerOnRejectsForeignParametersDuplicatePresetsAndNullParameters()
    {
        var backend = new MockLadderEngineeringBackend(Target);
        BackendArtifactResult foreign = await backend.GenerateProjectAsync(
            TonRequest(TonProgram(TimerNode(LadderElementKind.TimerOn,
                new Dictionary<string, string> { ["presetMs"] = "1500", ["PT"] = "T#2s" }))));
        Assert.False(foreign.Success);
        Assert.Contains(foreign.Diagnostics, d => d.Code == "E_BACKEND_TIMER_PARAMETER"
            && d.Path == "networks[N1].nodes[ton1].parameters[PT]");
        Assert.False((await backend.BuildAsync("work")).Compilation.Succeeded);

        // The public TimerInstance belongs to the ST declaration only; stuffing it into
        // parameters must not pass the gate.
        BackendArtifactResult instance = await backend.GenerateProjectAsync(
            TonRequest(TonProgram(TimerNode(LadderElementKind.TimerOn,
                new Dictionary<string, string> { ["presetMs"] = "1500", ["instance"] = "ton1_inst" }))));
        Assert.False(instance.Success);
        Assert.Contains(instance.Diagnostics, d => d.Code == "E_BACKEND_TIMER_PARAMETER"
            && d.Path == "networks[N1].nodes[ton1].parameters[instance]");
        Assert.False((await backend.BuildAsync("work")).Compilation.Succeeded);

        BackendArtifactResult duplicate = await backend.GenerateProjectAsync(
            TonRequest(TonProgram(TimerNode(LadderElementKind.TimerOn,
                new Dictionary<string, string> { ["presetMs"] = "1500", ["PresetMS"] = "2500" }))));
        Assert.False(duplicate.Success);
        Assert.Contains(duplicate.Diagnostics, d => d.Code == "E_BACKEND_TIMER_PRESET");
        Assert.False((await backend.BuildAsync("work")).Compilation.Succeeded);

        BackendArtifactResult nullParameters = await backend.GenerateProjectAsync(
            TonRequest(TonProgram(TimerNode(LadderElementKind.TimerOn, null))));
        Assert.False(nullParameters.Success);
        Assert.Contains(nullParameters.Diagnostics, d => d.Code == "E_BACKEND_TIMER_PRESET"
            && d.Path == "networks[N1].nodes[ton1].parameters");
        Assert.True((await backend.GenerateProjectAsync(TonRequest())).Success);
    }

    [Fact]
    public async Task TimerOnMustReferenceADeclaredBooleanQVariableLikeTheSimulatorContract()
    {
        var backend = new MockLadderEngineeringBackend(Target);
        BackendArtifactResult missing = await backend.GenerateProjectAsync(
            TonRequest(TonProgram(TimerNode(LadderElementKind.TimerOn,
                new Dictionary<string, string> { ["presetMs"] = "1500" }, variable: null))));
        Assert.False(missing.Success);
        Assert.Contains(missing.Diagnostics, d => d.Code == "E_BACKEND_TIMER_VARIABLE"
            && d.Path == "networks[N1].nodes[ton1].variable");
        Assert.Empty(missing.Artifacts);
        Assert.False((await backend.BuildAsync("work")).Compilation.Succeeded);

        BackendArtifactResult wrongType = await backend.GenerateProjectAsync(
            TonRequest(project: TonProject(doneType: PlcDataType.Int32)));
        Assert.False(wrongType.Success);
        Assert.Contains(wrongType.Diagnostics, d => d.Code == "E_BACKEND_TIMER_VARIABLE");
        Assert.False((await backend.BuildAsync("work")).Compilation.Succeeded);

        Assert.True((await backend.GenerateProjectAsync(TonRequest())).Success);
    }

    [Theory]
    [InlineData(LadderElementKind.TimerOff)]
    [InlineData(LadderElementKind.TimerPulse)]
    [InlineData(LadderElementKind.CounterUp)]
    public async Task OnlyTimerOnIsAdmittedWhileOtherFunctionBlocksStayUnsupported(LadderElementKind kind)
    {
        var backend = new MockLadderEngineeringBackend(Target);
        BackendArtifactResult result = await backend.GenerateProjectAsync(
            TonRequest(TonProgram(TimerNode(kind, new Dictionary<string, string> { ["presetMs"] = "1500" }))));
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "E_BACKEND_UNSUPPORTED_NODE"
            && d.Path == "networks[N1].nodes[ton1]");
        Assert.Empty(result.Artifacts);
        BackendBuildResult build = await backend.BuildAsync("work");
        Assert.False(build.Compilation.Succeeded);
        Assert.Contains(build.Compilation.Diagnostics, d => d.Code == "E_BACKEND_WORKSPACE_NOT_FOUND");
    }

    [Fact]
    public async Task TimerOnProgramStillFailsClosedOnExactTargetMismatchAndProjectConflict()
    {
        var backend = new MockLadderEngineeringBackend(Target);
        BackendArtifactResult wrongTarget = await backend.GenerateProjectAsync(
            TonRequest(target: Target with { CpuModel = "other-cpu" }));
        Assert.False(wrongTarget.Success);
        Assert.Equal(CapabilityStatus.Unsupported, wrongTarget.Status);
        Assert.Contains(wrongTarget.Diagnostics, d => d.Code == "E_BACKEND_TARGET_UNSUPPORTED");
        BackendBuildResult build = await backend.BuildAsync("work");
        Assert.False(build.Compilation.Succeeded);
        Assert.Contains(build.Compilation.Diagnostics, d => d.Code == "E_BACKEND_WORKSPACE_NOT_FOUND");

        BackendArtifactResult conflicting = await backend.GenerateProjectAsync(
            TonRequest(project: TonProject(cpuModel: "different-cpu")));
        Assert.False(conflicting.Success);
        Assert.Contains(conflicting.Diagnostics, d => d.Code == "E_BACKEND_TARGET_MISMATCH");
        Assert.False((await backend.BuildAsync("work")).Compilation.Succeeded);
        Assert.True((await backend.GenerateProjectAsync(TonRequest())).Success);
    }

    private static LadderBackendProjectRequest Request(LadderProgram? program = null) => new(
        Target,
        new EngineeringProject { ProjectId = "demo", Name = "Demo", Vendor = PlcVendor.Generic },
        program ?? new LadderProgram { ProgramId = "MAIN" },
        "work");

    /// <summary>
    /// Mirrors the TON generator shape exactly: NO contact → TimerOn(variable = Bool Q image,
    /// only a presetMs parameter, ports IN/Q) → right rail. The TON node is the terminal writer;
    /// no extra coil, and the ST instance name never appears in parameters.
    /// </summary>
    private static LadderNode TimerNode(LadderElementKind kind, IReadOnlyDictionary<string, string>? parameters,
        string? variable = "done") => new()
    {
        Id = "ton1",
        Kind = kind,
        Variable = variable,
        Parameters = parameters!,
        Ports = [new("IN", "in"), new("Q", "out")]
    };

    private static LadderProgram TonProgram(LadderNode? timer = null) => new()
    {
        ProgramId = "MAIN",
        Networks =
        [
            new()
            {
                Id = "N1",
                Nodes =
                [
                    new() { Id = "in1", Kind = LadderElementKind.NormallyOpenContact, Variable = "start" },
                    timer ?? TimerNode(LadderElementKind.TimerOn, new Dictionary<string, string> { ["presetMs"] = "1500" }),
                    new() { Id = "rail1", Kind = LadderElementKind.PowerRailRight, Ports = [new("in", "in")] }
                ],
                Connections =
                [
                    new("c1", "in1", "out", "ton1", "IN"),
                    new("c2", "ton1", "Q", "rail1", "in")
                ]
            }
        ]
    };

    private static EngineeringProject TonProject(string? cpuModel = null, PlcDataType doneType = PlcDataType.Bool) => new()
    {
        ProjectId = "demo",
        Name = "Demo",
        Vendor = PlcVendor.Generic,
        CpuModel = cpuModel,
        Variables =
        [
            new() { Symbol = "start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new() { Symbol = "done", DataType = doneType, Direction = EngineeringVariableDirection.Output }
        ]
    };

    private static LadderBackendProjectRequest TonRequest(
        LadderProgram? program = null, EngineeringTarget? target = null, EngineeringProject? project = null) => new(
        target ?? Target, project ?? TonProject(), program ?? TonProgram(), "work");
}
