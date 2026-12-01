using System.Xml.Linq;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder.Builder;
using PlcMcp.Engineering.Plcopen;
using PlcMcp.Engineering.Projects;
using Xunit;

namespace PlcMcp.Engineering.Tests.Integration;

public sealed class PlcopenImportIntegrityTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("PI_SCRATCH_DIR") ?? Path.GetTempPath(), "import-integrity-" + Guid.NewGuid().ToString("N"));
    public PlcopenImportIntegrityTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("codesys")]
    [InlineData("omron-sysmac")]
    [InlineData("siemens-tia-portal")]
    public async Task CompleteDocument_ReadsWithoutClaimingVendorImport(string vendorId)
    {
        var backend = LadderBackendRegistry.CreateDefault().GetRequired(vendorId);
        var result = await backend.ImportAsync(await Save(Document()));
        Assert.True(result.Success, result.Summary);
        Assert.Equal(VerificationEvidence.FormatChecked, result.Evidence);
        Assert.Single(result.Programs);
        Assert.Contains(result.Variables, v => v.Name == "Run");
    }

    [Theory]
    [InlineData("codesys", "unknown")]
    [InlineData("codesys", "connection")]
    [InlineData("codesys", "multiple-pou")]
    [InlineData("omron-sysmac", "unknown")]
    [InlineData("omron-sysmac", "connection")]
    [InlineData("omron-sysmac", "multiple-pou")]
    [InlineData("siemens-tia-portal", "unknown")]
    [InlineData("siemens-tia-portal", "connection")]
    [InlineData("siemens-tia-portal", "multiple-pou")]
    public async Task LossOfControlData_RejectsPartialImport(string vendorId, string mutation)
    {
        var document = Document();
        XNamespace ns = PlcopenLdWriter.TargetNamespace;
        var ld = document.Descendants(ns + "LD").Single();
        if (mutation == "unknown") ld.Add(new XElement(ns + "jump", new XAttribute("localId", 999)));
        if (mutation == "connection") ld.Elements(ns + "coil").Single().Descendants(ns + "connection").Single().SetAttributeValue("refLocalId", 999);
        if (mutation == "multiple-pou")
        {
            var pou = document.Descendants(ns + "pou").Single();
            var clone = new XElement(pou);
            clone.SetAttributeValue("name", "OtherProgram");
            pou.Parent!.Add(clone);
        }
        var result = await LadderBackendRegistry.CreateDefault().GetRequired(vendorId).ImportAsync(await Save(document));
        Assert.False(result.Success);
        Assert.Empty(result.Programs);
        Assert.Contains(result.Diagnostics, d => d.Code == "BD-PLCOPEN-123");
        Assert.True(result.Evidence <= VerificationEvidence.FormatChecked);
    }

    private static XDocument Document() => new PlcopenLdWriter().Write(LadderTemplates.StartStopLatch(), [
        new VariableDefinition { Name = "Start", DataType = "BOOL", Kind = VariableKind.Input },
        new VariableDefinition { Name = "Stop", DataType = "BOOL", Kind = VariableKind.Input },
        new VariableDefinition { Name = "Run", DataType = "BOOL", Kind = VariableKind.Output }
    ]).LoadXml();

    private async Task<string> Save(XDocument document)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".xml");
        await File.WriteAllTextAsync(path, document.ToString());
        return path;
    }
}
