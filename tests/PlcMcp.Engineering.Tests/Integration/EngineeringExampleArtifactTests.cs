using System.Text.Json;
using System.Xml.Linq;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Generators.Text;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Scenarios;
using PlcMcp.Engineering.Ladder.Simulation;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using PlcMcp.Engineering.Projects.Validation;
using Xunit;

namespace PlcMcp.Engineering.Tests.Integration;

public sealed class EngineeringExampleArtifactTests
{
    private static string SampleRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PlcMcp.slnx"))) directory = directory.Parent;
            return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("Repository root not found."), "samples", "engineering", "motor-start-stop");
        }
    }

    [Fact]
    public void CommittedExample_ValidatesAndReplaysWithoutPhysicalAddresses()
    {
        var project = JsonSerializer.Deserialize<EngineeringProject>(File.ReadAllText(Path.Combine(SampleRoot, "project.json")), EngineeringProjectSchema.JsonOptions)!;
        var program = JsonSerializer.Deserialize<LadderProgram>(File.ReadAllText(Path.Combine(SampleRoot, "ladder.json")), LadderIrSchema.JsonOptions)!;
        Assert.All(project.Variables, v => Assert.True(string.IsNullOrWhiteSpace(v.Address)));
        Assert.DoesNotContain(new LadderProjectValidator().Validate(project, program), d => d.Severity == DiagnosticSeverity.Error);
        Assert.True(new RequirementGate().Evaluate(project).IsSatisfied);
        var results = new LadderScenarioRunner(new LadderSimulatorFactory().Create(program, project.Variables, 20), project).RunAll(project);
        var scenario = Assert.Single(results);
        Assert.True(scenario.Passed);
        Assert.Equal(4, scenario.TotalScans);
        Assert.All(scenario.Steps, step => Assert.All(step.Assertions, assertion => Assert.True(assertion.Passed)));
    }

    [Fact]
    public void VendorArtifactManifests_MatchActualBytesAndPreserveFailureEvidence()
    {
        var backends = LadderBackendRegistry.CreateDefault().Backends;
        foreach (var backend in backends)
        {
            var vendorRoot = Path.Combine(SampleRoot, "vendors", backend.Identity.VendorId);
            var result = JsonSerializer.Deserialize<GenerationResult>(File.ReadAllText(Path.Combine(vendorRoot, "generation.json")), EngineeringProjectSchema.JsonOptions)!;
            Assert.False(Path.IsPathRooted(result.OutputDirectory));
            Assert.Equal(vendorRoot, Path.GetFullPath(Path.Combine(SampleRoot, result.OutputDirectory)));
            Assert.True(result.Evidence <= VerificationEvidence.FormatChecked);
            foreach (var artifact in result.Artifacts)
            {
                var bytes = File.ReadAllBytes(Path.Combine(vendorRoot, artifact.RelativePath));
                Assert.Equal(artifact.ByteLength, bytes.LongLength);
                Assert.Equal(artifact.Sha256, LadderArtifactWriter.Sha256Hex(bytes));
            }
            if (backend.Identity.VendorId == VendorIdentity.MitsubishiGxWorks2.VendorId)
            {
                Assert.Equal(GenerationStatus.Failed, result.Status);
                Assert.Contains(result.Diagnostics, d => d.Code == "BD-GXW2-007" && d.Severity == DiagnosticSeverity.Error);
            }
            else Assert.NotEqual(GenerationStatus.Failed, result.Status);
        }
    }

    [Fact]
    public void PreviewAndIr_AreReadableOfflineArtifacts()
    {
        var preview = XDocument.Load(Path.Combine(SampleRoot, "preview.svg"));
        Assert.Equal("svg", preview.Root!.Name.LocalName);
        var xml = XDocument.Load(Path.Combine(SampleRoot, "vendors", "codesys", "PLCmcpExport.xml"));
        Assert.Equal("project", xml.Root!.Name.LocalName);
        var project = JsonSerializer.Deserialize<EngineeringProject>(File.ReadAllText(Path.Combine(SampleRoot, "project.json")), EngineeringProjectSchema.JsonOptions)!;
        var program = JsonSerializer.Deserialize<LadderProgram>(File.ReadAllText(Path.Combine(SampleRoot, "ladder.json")), LadderIrSchema.JsonOptions)!;
        var text = new LadderToStGenerator().Generate(program, project.Variables).Text;
        Assert.Equal(text, File.ReadAllText(Path.Combine(SampleRoot, "Main.st")));
        Assert.Contains("Run := (Start OR Run) AND NOT Stop;", text);
    }
}
