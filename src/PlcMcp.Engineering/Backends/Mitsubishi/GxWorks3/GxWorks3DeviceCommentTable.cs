using System.Text;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks3;

/// <summary>One row of the generated device comment table: one project variable and the device it owns.</summary>
public sealed record GxWorks3DeviceCommentRow(
    string Device,
    string DeviceClass,
    string Variable,
    string DataType,
    string Kind,
    string Comment,
    bool Truncated);

public sealed record GxWorks3CommentTableResult(IReadOnlyList<GxWorks3DeviceCommentRow> Rows, IReadOnlyList<LadderDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

public sealed record GxWorks3CommentTableReadResult(
    bool Success,
    IReadOnlyList<GxWorks3DeviceCommentRow> Rows,
    IReadOnlyList<LadderDiagnostic> Diagnostics,
    string Summary)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Builds, writes and reads back the device comment table (工程注释表) of the generated project.
/// <para>
/// Honest scope: this is a CSV/JSON REVIEW ARTIFACT. The column set and the row set are defined here, not by GX Works3;
/// the file was never imported into a real GX Works3 project, so whether GX Works3's own device-comment import accepts
/// this layout is unverified. The length limit (<see cref="GxWorks3BackendOptions.MaxCommentLength"/>, default 32) is a
/// conservative convention: comments longer than it are shortened and reported with <c>BD-GXW3-053</c>, never silently.
/// </para>
/// </summary>
public static class GxWorks3DeviceCommentTable
{
    public const string Header = "device,deviceClass,variable,dataType,kind,comment,truncated";
    public const string FileNameSuffix = ".devices.csv";
    public const string ArtifactKind = "melsec-device-comments";

    public static GxWorks3CommentTableResult Build(
        GxWorks3DeviceMap map,
        IReadOnlyList<VariableDefinition> variables,
        GxWorks3BackendOptions options)
    {
        if (map is null) throw new ArgumentNullException(nameof(map));
        if (variables is null) throw new ArgumentNullException(nameof(variables));
        options ??= new GxWorks3BackendOptions();

        var diagnostics = new List<LadderDiagnostic>();
        var rows = new List<GxWorks3DeviceCommentRow>();

        // One row per variable WITH a device, in variable declaration order (constants have no device and no row).
        foreach (var variable in variables)
        {
            if (!map.TryGetBinding(variable.Name, out var binding) || !binding.HasDevice) continue;

            var text = NormalizeComment(variable.Comment, variable.Name);
            var truncated = false;
            if (options.MaxCommentLength > 0 && text.Length > options.MaxCommentLength)
            {
                text = text[..options.MaxCommentLength];
                truncated = true;
                diagnostics.Add(GxWorks3DiagnosticCodes.Warning(
                    GxWorks3DiagnosticCodes.CommentTruncated,
                    $"Comment of variable '{variable.Name}' was shortened to {options.MaxCommentLength} character(s) for device '{binding.DeviceText}'."));
            }

            rows.Add(new GxWorks3DeviceCommentRow(
                binding.DeviceText,
                binding.Device!.Value.DeviceClass.ToString(),
                variable.Name,
                variable.DataType,
                variable.Kind.ToString(),
                text,
                truncated));
        }

        return new GxWorks3CommentTableResult(rows, diagnostics);
    }

    /// <summary>Single-line comment text: control characters and line breaks collapse to spaces, empty comments fall back to the variable name.</summary>
    public static string NormalizeComment(string? comment, string variableName)
    {
        var source = string.IsNullOrWhiteSpace(comment) ? variableName : comment!;
        var sb = new StringBuilder(source.Length);
        var lastWasSpace = false;
        foreach (var ch in source)
        {
            var isSpace = char.IsWhiteSpace(ch) || char.IsControl(ch);
            if (isSpace)
            {
                if (!lastWasSpace && sb.Length > 0) sb.Append(' ');
                lastWasSpace = true;
                continue;
            }
            sb.Append(ch);
            lastWasSpace = false;
        }
        var text = sb.ToString().Trim();
        return text.Length == 0 ? variableName : text;
    }

    public static string ToCsv(IReadOnlyList<GxWorks3DeviceCommentRow> rows)
    {
        if (rows is null) throw new ArgumentNullException(nameof(rows));
        var sb = new StringBuilder();
        sb.Append(Header).Append('\n');
        foreach (var row in rows)
        {
            sb.Append(Field(row.Device)).Append(',')
              .Append(Field(row.DeviceClass)).Append(',')
              .Append(Field(row.Variable)).Append(',')
              .Append(Field(row.DataType)).Append(',')
              .Append(Field(row.Kind)).Append(',')
              .Append(Field(row.Comment)).Append(',')
              .Append(row.Truncated ? "true" : "false").Append('\n');
        }
        return sb.ToString();
    }

    public static GxWorks3CommentTableReadResult Parse(string? csv)
    {
        var diagnostics = new List<LadderDiagnostic>();
        var rows = new List<GxWorks3DeviceCommentRow>();
        if (string.IsNullOrWhiteSpace(csv))
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                GxWorks3DiagnosticCodes.CheckCommentTableMismatch,
                "The device comment table is empty; there is nothing to read."));
            return new GxWorks3CommentTableReadResult(false, rows, diagnostics, "Empty device comment table.");
        }

        var lines = csv.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Where(l => l.Length > 0)
            .ToList();
        if (lines.Count == 0 || lines[0] != Header)
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                GxWorks3DiagnosticCodes.CheckCommentTableMismatch,
                $"The device comment table does not start with the expected header '{Header}'."));
            return new GxWorks3CommentTableReadResult(false, rows, diagnostics, "Unexpected device comment table header.");
        }

        for (var i = 1; i < lines.Count; i++)
        {
            var fields = SplitCsvLine(lines[i]);
            if (fields.Count != 7)
            {
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                    GxWorks3DiagnosticCodes.CheckCommentTableMismatch,
                    $"Table row {i + 1}: expected 7 fields but {fields.Count} were found."));
                return new GxWorks3CommentTableReadResult(false, rows, diagnostics, "Malformed device comment table row.");
            }
            rows.Add(new GxWorks3DeviceCommentRow(
                fields[0], fields[1], fields[2], fields[3], fields[4], fields[5],
                string.Equals(fields[6], "true", StringComparison.OrdinalIgnoreCase)));
        }

        return new GxWorks3CommentTableReadResult(true, rows, diagnostics, $"Read {rows.Count} device comment row(s).");
    }

    private static string Field(string value)
    {
        if (value.IndexOfAny([',', '"', '\n', '\r']) < 0) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static List<string> SplitCsvLine(string line)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                        continue;
                    }
                    inQuotes = false;
                    continue;
                }
                sb.Append(ch);
                continue;
            }
            switch (ch)
            {
                case '"':
                    inQuotes = true;
                    break;
                case ',':
                    fields.Add(sb.ToString());
                    sb.Clear();
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }
        fields.Add(sb.ToString());
        return fields;
    }
}
