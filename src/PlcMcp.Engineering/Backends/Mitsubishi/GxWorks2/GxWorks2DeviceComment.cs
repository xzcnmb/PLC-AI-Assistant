using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks2;

/// <summary>One device comment record: a Mitsubishi device token and its operator-facing text.</summary>
public sealed record GxWorks2CommentRow(string Device, string Comment);

public sealed record GxWorks2CommentTable(IReadOnlyList<GxWorks2CommentRow> Rows, IReadOnlyList<LadderDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// GX Works2 device comment table, emitted as a two-column CSV (<c>Device,Comment</c>) and read back by PLCmcp's own
/// parser.
/// <para>
/// <b>Honest scope:</b> the column set, the header row and the accepted file encoding of the real GX Works2
/// "device comment" import were NOT verified here (no GX Works2 on this machine); the layout is documented, stable and
/// self-consistent, and the readback check proves nothing beyond PLCmcp being able to re-parse its own output. Every
/// comment row is derived from an address that the project already declares — no device is invented.
/// </para>
/// </summary>
public static class GxWorks2DeviceComment
{
    public const string ArtifactKind = "gxworks2-device-comment-csv";
    public const string Checker = "plcmcp-gxworks2-device-comment-readback";

    /// <summary>Builds the comment table from the project variable table and the declared device signals, in declaration order.</summary>
    public static GxWorks2CommentTable Build(EngineeringProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var map = GxWorks2DeviceMap.Build(project);
        var rows = new List<GxWorks2CommentRow>();
        var diagnostics = new List<LadderDiagnostic>();
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var variable in project.Variables)
        {
            if (!map.TryResolve(variable.Name, out var device, out var problem))
            {
                diagnostics.Add(GxWorks2Diagnostics.Warning(GxWorks2Diagnostics.VariableWithoutDevice,
                    $"Variable '{variable.Name}' has no device comment: {problem}."));
                continue;
            }

            if (seen.TryGetValue(device, out var owner))
            {
                diagnostics.Add(GxWorks2Diagnostics.Warning(GxWorks2Diagnostics.DuplicateDevice,
                    $"Device '{device}' is already commented for '{owner}'; the row for '{variable.Name}' was dropped."));
                continue;
            }

            seen[device] = variable.Name;
            rows.Add(new GxWorks2CommentRow(device, CommentText(variable.Name, variable.Comment)));
        }

        foreach (var definition in project.Devices)
        {
            foreach (var signal in definition.Signals)
            {
                if (project.FindVariable(signal.Variable) is not null) continue; // already covered above
                var device = GxWorks2DeviceMap.Normalize(signal.Address);
                if (!GxWorks2DeviceMap.IsPlausibleDevice(device))
                {
                    diagnostics.Add(GxWorks2Diagnostics.Warning(GxWorks2Diagnostics.VariableWithoutDevice,
                        $"Signal '{signal.Name}' ({signal.Variable}) has no plausible Mitsubishi device address; no device comment emitted."));
                    continue;
                }
                if (seen.ContainsKey(device)) continue;
                seen[device] = signal.Variable;
                rows.Add(new GxWorks2CommentRow(device, CommentText(signal.Name, signal.Comment)));
            }
        }

        return new GxWorks2CommentTable(rows, diagnostics);
    }

    public static string ToCsv(GxWorks2CommentTable table, GxWorks2Options? options = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        options ??= new GxWorks2Options();

        var builder = new System.Text.StringBuilder();
        if (options.IncludeHeaderRow)
            builder.Append(GxWorks2Csv.FormatRow(GxWorks2Options.DeviceCommentHeader, options.Delimiter)).Append('\n');
        foreach (var row in table.Rows)
            builder.Append(GxWorks2Csv.FormatRow([row.Device, row.Comment], options.Delimiter)).Append('\n');
        return builder.ToString();
    }

    /// <summary>Reads a device comment CSV back. Malformed rows are reported, never silently skipped.</summary>
    public static IReadOnlyList<GxWorks2CommentRow> Read(string csv, GxWorks2Options? options, out IReadOnlyList<LadderDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(csv);
        options ??= new GxWorks2Options();
        var found = new List<LadderDiagnostic>();
        var rows = new List<GxWorks2CommentRow>();
        IReadOnlyList<IReadOnlyList<string>> parsed;
        try
        {
            parsed = GxWorks2Csv.Parse(csv, options.Delimiter);
        }
        catch (FormatException ex)
        {
            found.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed, $"Device comment CSV is not parseable: {ex.Message}"));
            diagnostics = found;
            return rows;
        }

        var index = 0;
        if (parsed.Count > 0 && IsHeader(parsed[0]))
        {
            if (parsed[0].Count != GxWorks2Options.DeviceCommentHeader.Count)
                found.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed,
                    $"Device comment header has {parsed[0].Count} column(s), expected {GxWorks2Options.DeviceCommentHeader.Count}."));
            index = 1;
        }
        else if (options.IncludeHeaderRow)
        {
            found.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed,
                "Device comment CSV is missing the 'Device,Comment' header row the backend writes."));
        }

        for (; index < parsed.Count; index++)
        {
            var fields = parsed[index];
            if (fields.Count != GxWorks2Options.DeviceCommentHeader.Count)
            {
                found.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed,
                    $"Device comment row {index + 1} has {fields.Count} column(s), expected {GxWorks2Options.DeviceCommentHeader.Count}."));
                continue;
            }
            rows.Add(new GxWorks2CommentRow(fields[0], fields[1]));
        }

        diagnostics = found;
        return rows;
    }

    /// <summary>
    /// Re-parses the emitted CSV with PLCmcp's own reader. This is a schema/round-trip check (<see
    /// cref="VerificationEvidence.FormatChecked"/>), NOT a GX Works2 import.
    /// </summary>
    public static FormatCheckResult CheckFormat(string csv, GxWorks2Options? options = null)
    {
        ArgumentNullException.ThrowIfNull(csv);
        options ??= new GxWorks2Options();
        var rows = Read(csv, options, out var diagnostics);
        var issues = new List<LadderDiagnostic>(diagnostics);

        var duplicates = rows.GroupBy(r => GxWorks2DeviceMap.Normalize(r.Device), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        foreach (var duplicate in duplicates)
            issues.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed,
                $"Device comment CSV repeats device '{duplicate}'."));

        foreach (var row in rows)
        {
            if (!GxWorks2DeviceMap.IsPlausibleDevice(row.Device))
                issues.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed,
                    $"Device comment CSV contains the implausible device token '{row.Device}'."));
        }

        var passed = issues.All(d => d.Severity != DiagnosticSeverity.Error);
        var summary = passed
            ? $"Device comment CSV re-read: {rows.Count} row(s), columns 'Device,Comment', no duplicate or implausible device tokens. "
              + "PLCmcp readback only — GX Works2 import NOT verified."
            : $"Device comment CSV re-read FAILED: {issues.Count(d => d.Severity == DiagnosticSeverity.Error)} error(s) in {rows.Count} readable row(s).";
        return new FormatCheckResult(passed, Checker, issues, summary);
    }

    private static bool IsHeader(IReadOnlyList<string> fields)
        => fields.Count > 0 && string.Equals(fields[0].Trim(), "Device", StringComparison.OrdinalIgnoreCase);

    private static string CommentText(string name, string? comment)
        => string.IsNullOrWhiteSpace(comment) ? name : comment!.Trim();
}
