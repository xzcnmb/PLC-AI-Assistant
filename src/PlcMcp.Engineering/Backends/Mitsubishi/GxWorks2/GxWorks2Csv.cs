using System.Text;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks2;

/// <summary>
/// Minimal, deterministic CSV dialect used by every GX Works2 artifact of this backend (RFC 4180 field quoting, one
/// physical line per record, configurable delimiter).
/// <para>
/// <b>Encoding is NOT verified.</b> Artifacts are written as UTF-8 without BOM by
/// <see cref="LadderArtifactWriter.WriteUtf8"/> so hashes are reproducible. What a real GX Works2 installation expects
/// for CSV import (UTF-8, UTF-8 with BOM, or the ANSI/Shift-JIS code page of the Windows locale) was NOT verified on a
/// machine with GX Works2 installed and must be confirmed before relying on non-ASCII comment text. ASCII-only comments
/// are safe under every candidate encoding.
/// </para>
/// <para>
/// Line breaks inside a field are folded to a single space: the shared artifact writer normalises line endings to LF and
/// every record must stay on exactly one physical line.
/// </para>
/// </summary>
public static class GxWorks2Csv
{
    public const char DefaultDelimiter = ',';

    /// <summary>Quotes a field only when required: empty fields and plain text stay unquoted, so diffs stay readable.</summary>
    public static string Escape(string? value, char delimiter = DefaultDelimiter)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var folded = FoldLineBreaks(value);
        var mustQuote = folded.Contains(delimiter)
                        || folded.Contains('"')
                        || folded.Contains('\t') && delimiter != '\t'
                        || folded[0] == ' '
                        || folded[^1] == ' ';
        if (!mustQuote) return folded;
        return string.Concat("\"", folded.Replace("\"", "\"\""), "\"");
    }

    public static string FormatRow(IReadOnlyList<string?> fields, char delimiter = DefaultDelimiter)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var builder = new StringBuilder();
        for (var i = 0; i < fields.Count; i++)
        {
            if (i > 0) builder.Append(delimiter);
            builder.Append(Escape(fields[i], delimiter));
        }
        return builder.ToString();
    }

    public static string FormatRow(char delimiter, params string?[] fields) => FormatRow(fields, delimiter);

    /// <summary>Parses one physical CSV line. Throws <see cref="FormatException"/> on an unterminated quoted field.</summary>
    public static IReadOnlyList<string> ParseRow(string line, char delimiter = DefaultDelimiter)
    {
        ArgumentNullException.ThrowIfNull(line);
        var fields = new List<string>();
        var index = 0;
        while (true)
        {
            var field = new StringBuilder();
            if (index < line.Length && line[index] == '"')
            {
                index++;
                var closed = false;
                while (index < line.Length)
                {
                    var ch = line[index];
                    if (ch == '"')
                    {
                        if (index + 1 < line.Length && line[index + 1] == '"') { field.Append('"'); index += 2; continue; }
                        index++;
                        closed = true;
                        break;
                    }
                    field.Append(ch);
                    index++;
                }
                if (!closed) throw new FormatException($"Unterminated quoted field on line '{line}'.");
                while (index < line.Length && line[index] != delimiter)
                {
                    // Tolerate stray characters after a closing quote instead of losing the row.
                    field.Append(line[index]);
                    index++;
                }
            }
            else
            {
                while (index < line.Length && line[index] != delimiter) { field.Append(line[index]); index++; }
            }

            fields.Add(field.ToString());
            if (index >= line.Length) break;
            index++; // skip delimiter
            if (index >= line.Length) { fields.Add(string.Empty); break; }
        }
        return fields;
    }

    /// <summary>Splits a whole document into rows, skipping blank lines.</summary>
    public static IReadOnlyList<IReadOnlyList<string>> Parse(string csv, char delimiter = DefaultDelimiter)
    {
        ArgumentNullException.ThrowIfNull(csv);
        var rows = new List<IReadOnlyList<string>>();
        foreach (var raw in csv.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length == 0) continue;
            rows.Add(ParseRow(raw, delimiter));
        }
        return rows;
    }

    private static string FoldLineBreaks(string value)
    {
        if (value.IndexOfAny(['\r', '\n']) < 0) return value;
        var folded = value.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
        while (folded.Contains("  ")) folded = folded.Replace("  ", " ");
        return folded.Trim();
    }
}
