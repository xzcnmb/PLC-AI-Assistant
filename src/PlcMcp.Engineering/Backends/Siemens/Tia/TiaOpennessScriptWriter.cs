using System.Text;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Siemens.Tia;

/// <summary>Result of one <see cref="TiaOpennessScriptWriter.Write"/> call.</summary>
public sealed record TiaOpennessScriptWriteResult(
    string Script,
    string Sha256,
    IReadOnlyList<LadderDiagnostic> Diagnostics);

/// <summary>
/// Emits a TIA Openness (C#) import script as TEXT. PLCmcp never executes it, never loads
/// <c>Siemens.Engineering.dll</c> and never contacts a TIA Portal process, so this artifact is marked
/// <see cref="CapabilityStatus.Experimental"/> and always <see cref="VerificationEvidence.Generated"/>.
/// <para>
/// The Openness API calls below are written from public documentation only: they were not type-checked against the
/// Openness assemblies (not installed on the generating machine) and the script was never run. Treat every API call as
/// unverified and confirm it against the TIA Portal version and Openness assembly actually deployed.
/// </para>
/// </summary>
public sealed class TiaOpennessScriptWriter
{
    public const string FileExtension = ".OpennessImport.cs";
    public const string EntryPoint = "public static int Main(string[] args)";

    public TiaOpennessScriptWriteResult Write(
        EngineeringProject project,
        LadderProgram program,
        EngineeringTarget target,
        string sclRelativePath,
        string pouName,
        TiaPortalWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(sclRelativePath);
        options ??= new TiaPortalWriteOptions();

        var diagnostics = new List<LadderDiagnostic>
        {
            new(DiagnosticSeverity.Warning, TiaDiagnostics.OpennessScriptNotExecuted,
                "The TIA Openness import script was generated as TEXT only: it was not executed, Siemens.Engineering.dll is not " +
                "present on this machine and the API surface used by the script is unverified. 未验证：脚本未执行、未导入、未编译。",
                null, null)
        };

        var sclFileName = Path.GetFileName(sclRelativePath.Replace('\\', '/'));
        var projectName = TiaIdentifiers.Sanitize(target.ProjectName, "PLCmcpProject");
        var cpuType = TiaIdentifiers.SingleLine(target.CpuType ?? "unspecified CPU");
        var firmware = TiaIdentifiers.SingleLine(target.Firmware ?? "unspecified firmware");
        var productLine = TiaIdentifiers.SingleLine(target.ProductLine);
        var externalSourceName = TiaIdentifiers.CsString(TiaIdentifiers.Sanitize(pouName, "PLCmcpSource"));
        var script = new StringBuilder();

        script.Append("// ---------------------------------------------------------------------------------------------\n");
        script.Append("//  PLCmcp generated TIA Portal Openness import script  —  EXPERIMENTAL, GENERATED, NEVER EXECUTED\n");
        script.Append("// ---------------------------------------------------------------------------------------------\n");
        script.Append("//  Evidence      : Generated (text) only. PLCmcp did not run this script, did not load the Openness\n");
        script.Append("//                  assemblies and did not import or compile anything into TIA Portal.\n");
        script.Append("//  Unverified    : every Openness API call below. Written from public documentation, never\n");
        script.Append("//                  type-checked against Siemens.Engineering.dll, never executed.\n");
        script.Append("//  未验证        : 未执行、未导入、未编译、未实机验证。\n");
        script.Append("//\n");
        script.Append($"//  Project       : {TiaIdentifiers.CsString(projectName)}\n");
        script.Append($"//  Program (POU) : {TiaIdentifiers.CsString(pouName)}\n");
        script.Append($"//  Target        : {TiaIdentifiers.CsString(productLine)} / CPU {TiaIdentifiers.CsString(cpuType)} / firmware {TiaIdentifiers.CsString(firmware)}\n");
        script.Append($"//  Networks      : {program.Networks.Count}\n");
        script.Append($"//  SCL source    : {TiaIdentifiers.CsString(sclFileName)}\n");
        script.Append($"//  Project id    : {TiaIdentifiers.CsString(project?.ProjectId)}\n");
        script.Append($"//  Generated     : {TiaArtifactWriter.Timestamp(options.CreationDateTime)}Z by {TiaIdentifiers.CsString(options.Author)}\n");
        script.Append("//\n");
        script.Append("//  Usage (on a machine with TIA Portal V16–V19 and Openness enabled):\n");
        script.Append("//    - add a reference to Siemens.Engineering.dll (+ Siemens.Engineering.Hmi.dll if needed)\n");
        script.Append("//    - start TIA Portal, open the target project, then run this file as a console program:\n");
        script.Append("//          TiaPortalImport <path to the generated .scl> [path to the existing .ap1x/.ap16/.ap17/.ap18/.ap19]\n");
        script.Append("// ---------------------------------------------------------------------------------------------\n");
        script.Append("\n");
        script.Append("#nullable disable\n");
        script.Append("\n");
        script.Append("using System;\n");
        script.Append("using System.IO;\n");
        script.Append("using Siemens.Engineering;\n");
        script.Append("using Siemens.Engineering.HW;\n");
        script.Append("using Siemens.Engineering.SW;\n");
        script.Append("using Siemens.Engineering.SW.Blocks;\n");
        script.Append("using Siemens.Engineering.SW.ExternalSources;\n");
        script.Append("\n");
        script.Append("namespace PlcMcp.TiaPortal.Generated\n");
        script.Append("{\n");
        script.Append("    /// <summary>Generated by PLCmcp. EXPERIMENTAL: never executed, never verified against a real TIA Portal.</summary>\n");
        script.Append("    internal static class TiaPortalOpennessImport\n");
        script.Append("    {\n");
        script.Append($"        private const string SclFileName = \"{TiaIdentifiers.CsString(sclFileName)}\";\n");
        script.Append($"        private const string ExternalSourceName = \"{externalSourceName}\";\n");
        script.Append($"        private const string ExpectedPouName = \"{TiaIdentifiers.CsString(pouName)}\";\n");
        script.Append($"        private const string ExpectedProjectName = \"{TiaIdentifiers.CsString(projectName)}\";\n");
        script.Append($"        private const string ExpectedCpu = \"{TiaIdentifiers.CsString(cpuType)}\";\n");
        script.Append("\n");
        script.Append("        /// <summary>\n");
        script.Append("        /// Import entry point: attach to a running TIA Portal, import the generated SCL as an external source and\n");
        script.Append("        /// generate blocks from it. Returns 0 on success, non-zero on the first failed precondition.\n");
        script.Append("        /// </summary>\n");
        script.Append("        " + EntryPoint + "\n");
        script.Append("        {\n");
        script.Append("            var sclPath = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Environment.CurrentDirectory, SclFileName);\n");
        script.Append("            if (!File.Exists(sclPath))\n");
        script.Append("            {\n");
        script.Append("                Console.Error.WriteLine($\"[PLCmcp] SCL source not found: {sclPath}\");\n");
        script.Append("                return 1;\n");
        script.Append("            }\n");
        script.Append("\n");
        script.Append("            var projectPath = args.Length > 1 ? Path.GetFullPath(args[1]) : null;\n");
        script.Append("\n");
        script.Append("            var processes = TiaPortal.GetProcesses();\n");
        script.Append("            if (processes.Count == 0)\n");
        script.Append("            {\n");
        script.Append("                Console.Error.WriteLine(\"[PLCmcp] No TIA Portal instance is running. Start TIA Portal V16-V19 first; this script never launches it.\");\n");
        script.Append("                return 2;\n");
        script.Append("            }\n");
        script.Append("\n");
        script.Append("            using (var tia = processes[0].Attach())\n");
        script.Append("            {\n");
        script.Append("                var project = OpenProject(tia, projectPath);\n");
        script.Append("                if (project == null)\n");
        script.Append("                {\n");
        script.Append("                    Console.Error.WriteLine(\"[PLCmcp] No target project available; open a project in TIA Portal or pass its path as argv[1].\");\n");
        script.Append("                    return 3;\n");
        script.Append("                }\n");
        script.Append("\n");
        script.Append("                var plcSoftware = FindFirstPlcSoftware(project);\n");
        script.Append("                if (plcSoftware == null)\n");
        script.Append("                {\n");
        script.Append("                    Console.Error.WriteLine(\"[PLCmcp] The project contains no PLC software container (expected CPU \" + ExpectedCpu + \").\");\n");
        script.Append("                    return 4;\n");
        script.Append("                }\n");
        script.Append("\n");
        script.Append("                // Unverified Openness call: create the external source from the generated SCL file.\n");
        script.Append("                var externalSource = plcSoftware.ExternalSourceGroup.ExternalSources.CreateFromFile(\n");
        script.Append("                    ExternalSourceName + \"_\" + DateTime.UtcNow.ToString(\"yyyyMMddHHmmss\"), sclPath);\n");
        script.Append("\n");
        script.Append("                // Unverified Openness call: generate the blocks declared in the SCL source.\n");
        script.Append("                externalSource.GenerateBlocksFromSource();\n");
        script.Append("                Console.WriteLine($\"[PLCmcp] Imported '{SclFileName}' as external source and generated blocks (expected POU '{ExpectedPouName}').\");\n");
        script.Append("\n");
        script.Append("                // Compile step intentionally omitted: CompileProvider / ICompilable usage is NOT verified offline and\n");
        script.Append("                // must not be presented as a passing build. Add it manually after reviewing the Openness version.\n");
        script.Append("                //     var compileProvider = plcSoftware.GetService<Compiler.CompileProvider>();\n");
        script.Append("                //     var result = compileProvider.Compile(plcSoftware);\n");
        script.Append("            }\n");
        script.Append("\n");
        script.Append("            return 0;\n");
        script.Append("        }\n");
        script.Append("\n");
        script.Append("        /// <summary>Opens the project at <paramref name=\"projectPath\"/>, or returns the first open project.</summary>\n");
        script.Append("        private static Project OpenProject(TiaPortal tia, string projectPath)\n");
        script.Append("        {\n");
        script.Append("            if (!string.IsNullOrEmpty(projectPath) && File.Exists(projectPath))\n");
        script.Append("                return tia.Projects.Open(new FileInfo(projectPath));\n");
        script.Append("            return tia.Projects.Count > 0 ? tia.Projects[0] : null;\n");
        script.Append("        }\n");
        script.Append("\n");
        script.Append("        /// <summary>First <see cref=\"PlcSoftware\"/> of the project (device tree walk; unverified API usage).</summary>\n");
        script.Append("        private static PlcSoftware FindFirstPlcSoftware(Project project)\n");
        script.Append("        {\n");
        script.Append("            foreach (var device in project.Devices)\n");
        script.Append("            {\n");
        script.Append("                foreach (var item in device.DeviceItems)\n");
        script.Append("                {\n");
        script.Append("                    var container = item.GetService<SoftwareContainer>();\n");
        script.Append("                    if (container != null && container.Software is PlcSoftware plc)\n");
        script.Append("                        return plc;\n");
        script.Append("                }\n");
        script.Append("            }\n");
        script.Append("\n");
        script.Append("            return null;\n");
        script.Append("        }\n");
        script.Append("    }\n");
        script.Append("}\n");

        var text = script.ToString();
        return new TiaOpennessScriptWriteResult(text, LadderArtifactWriter.Sha256Hex(text), diagnostics);
    }
}

/// <summary>
/// Structural self-check of the generated Openness script TEXT. Not a C# compiler and not a TIA Portal check; it only
/// proves the entry point and the import calls the task requires are present.
/// </summary>
public static class TiaOpennessScriptChecker
{
    public const string CheckerName = "TiaOpennessScriptChecker (PLCmcp internal text scan; script is never executed)";

    public static FormatCheckResult Check(string script, string? expectedSclFileName = null)
    {
        var diagnostics = new List<LadderDiagnostic>();
        var text = script ?? string.Empty;

        void Require(string needle, string message)
        {
            if (!text.Contains(needle, StringComparison.Ordinal))
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.OpennessMissingEntry, message));
        }

        Require(TiaOpennessScriptWriter.EntryPoint, $"Generated script has no '{TiaOpennessScriptWriter.EntryPoint}' import entry point.");
        Require("TiaPortal.GetProcesses()", "Generated script does not attach to a running TIA Portal instance.");
        Require("ExternalSources.CreateFromFile", "Generated script does not create an external source from the generated SCL file.");
        Require("GenerateBlocksFromSource", "Generated script does not generate blocks from the imported SCL source.");
        Require("EXPERIMENTAL", "Generated script does not carry the EXPERIMENTAL marker in its header.");
        Require("never executed", "Generated script does not state that it was never executed.");

        if (expectedSclFileName is not null && !text.Contains(expectedSclFileName, StringComparison.Ordinal))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.OpennessMissingEntry,
                $"Generated script does not reference the SCL artifact '{expectedSclFileName}'."));

        var passed = diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
        var summary = passed
            ? "Openness script text OK: Main entry point, TIA Portal attach, external-source import and block generation are present. " +
              "Script NOT executed; Openness assemblies NOT present; API usage UNVERIFIED."
            : $"Openness script check failed with {diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)} error(s).";
        return new FormatCheckResult(passed, CheckerName, diagnostics, summary);
    }
}
