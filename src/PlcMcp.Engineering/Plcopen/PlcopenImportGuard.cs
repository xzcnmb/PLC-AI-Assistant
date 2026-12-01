using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Plcopen;

/// <summary>Preview readers may recover partial documents; backend imports must not silently accept dropped control logic.</summary>
internal static class PlcopenImportGuard
{
    public const string IncompleteImport = "BD-PLCOPEN-123";
    private static readonly HashSet<string> LossCodes = new(StringComparer.Ordinal)
    {
        PlcopenLdReader.CodeUnknownElement, PlcopenLdReader.CodeUnknownReference, PlcopenLdReader.CodeUnfedElement,
        PlcopenLdReader.CodePowerFlowCycle, PlcopenLdReader.CodeCompareFlagMissing, PlcopenLdReader.CodeDuplicateLocalId,
        PlcopenLdReader.CodeMultipleLdPous, PlcopenLdReader.CodeBlockNotRepresentable, PlcopenLdReader.CodeUnexpectedNamespace,
        PlcopenLdReader.CodeEdgeNotRepresentable, PlcopenLdReader.CodeInOutVariables, PlcopenLdReader.CodeUnnamedVariable
    };

    public static List<LadderDiagnostic> Check(PlcopenReadResult result)
    {
        var diagnostics = result.Diagnostics.ToList();
        if (result.Diagnostics.Any(d => LossCodes.Contains(d.Code)))
            diagnostics.Add(new(DiagnosticSeverity.Error, IncompleteImport,
                "Readback contains dropped, ambiguous or unsupported control data. Partial import was rejected; inspect the original PLCopen diagnostics."));
        return diagnostics;
    }
}
