using System.Globalization;
using System.Text;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using PlcMcp.Engineering.Workers.Siemens;

namespace PlcMcp.Engineering.Backends.Siemens.Smart;

/// <summary>
/// Backend switches read from <see cref="EngineeringTarget.Options"/> (keys are case-insensitive):
/// <c>TimerTimeBaseMs</c> (default 100 — PT counts of an allocated TON/TOF device) and
/// <c>StringBytes</c> (default 82 — V-memory bytes reserved per STRING variable).
/// </summary>
public sealed record SmartBackendOptions(int TimerTimeBaseMs = 100, int StringBytes = 82)
{
    public static SmartBackendOptions Default { get; } = new();

    public static SmartBackendOptions FromTarget(EngineeringTarget? target)
    {
        if (target is null || target.Options.Count == 0) return Default;
        return new SmartBackendOptions(
            ReadInt(target.Options, "TimerTimeBaseMs", 100),
            ReadInt(target.Options, "StringBytes", 82));
    }

    private static int ReadInt(IReadOnlyDictionary<string, string> options, string key, int fallback)
    {
        foreach (var pair in options)
        {
            if (!string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
            return int.TryParse(pair.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
                ? value
                : fallback;
        }

        return fallback;
    }
}

/// <summary>One row of the generated symbol table (what a reviewer pastes into the Micro/WIN SMART symbol editor by hand).</summary>
public sealed record SmartSymbolEntry(
    string Name,
    string Address,
    string DataType,
    VariableKind Kind,
    string? Comment)
{
    /// <summary>True when <see cref="Address"/> addresses a device (false for constants).</summary>
    public bool HasDevice => !string.IsNullOrWhiteSpace(Address) && SmartAddressMap.TryParse(Address, out _);
}

/// <summary>
/// The project's variable table resolved to S7-200 SMART devices, plus text→device resolution for the emitters.
/// Every symbol in this map came either from <see cref="EngineeringProject.Variables"/> or from a program reference
/// recorded as an <see cref="SmartBackendCodes.ImplicitSymbol"/> warning — nothing is invented silently.
/// </summary>
public sealed class SmartSymbolMap
{
    public const string CsvHeader = "Symbol,Address,DataType,Kind,Comment";

    private readonly Dictionary<string, SmartSymbolEntry> _byName;

    private SmartSymbolMap(
        IReadOnlyList<SmartSymbolEntry> entries,
        IReadOnlyList<LadderDiagnostic> diagnostics,
        int tempMemoryByte,
        int timerTimeBaseMs)
    {
        Entries = entries;
        Diagnostics = diagnostics;
        TempMemoryByte = tempMemoryByte;
        TimerTimeBaseMs = timerTimeBaseMs;
        _byName = new Dictionary<string, SmartSymbolEntry>(StringComparer.Ordinal);
        foreach (var entry in entries) _byName[entry.Name] = entry;
    }

    public IReadOnlyList<SmartSymbolEntry> Entries { get; }

    public IReadOnlyList<LadderDiagnostic> Diagnostics { get; }

    /// <summary>First M byte above every allocated M bit — the base for emitter temporary markers.</summary>
    public int TempMemoryByte { get; }

    public int TimerTimeBaseMs { get; }

    public bool TryGetEntry(string name, out SmartSymbolEntry entry) => _byName.TryGetValue(name, out entry!);

    public static SmartSymbolMap Create(EngineeringProject project, LadderProgram? program, SmartBackendOptions? options = null)
    {
        var effectiveOptions = options ?? SmartBackendOptions.Default;
        var diagnostics = new List<LadderDiagnostic>();

        // Device comments carried by the device model win over nothing: they only fill a missing variable comment.
        var deviceComments = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var device in project.Devices)
        {
            foreach (var signal in device.Signals)
            {
                if (!string.IsNullOrWhiteSpace(signal.Comment) && !deviceComments.ContainsKey(signal.Variable))
                    deviceComments[signal.Variable] = signal.Comment!;
            }
        }

        var variables = new List<VariableDefinition>(project.Variables);
        var known = new HashSet<string>(variables.Select(v => v.Name), StringComparer.Ordinal);

        if (program is not null)
        {
            foreach (var reference in SmartSymbolReferences.Collect(program))
            {
                if (known.Contains(reference.Name)) continue;
                known.Add(reference.Name);
                variables.Add(new VariableDefinition
                {
                    Name = reference.Name,
                    DataType = reference.DataType,
                    Kind = VariableDefinition.StandardInstanceTypes.Contains(reference.DataType)
                        ? VariableKind.Instance
                        : VariableKind.Internal,
                    Comment = "implicitly declared from a program reference"
                });
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.ImplicitSymbol,
                    $"Variable '{reference.Name}' is used by the program but missing from the project variable table; " +
                    $"an implicit {reference.DataType} symbol was allocated. Add it to the project to make the symbol table authoritative."));
            }
        }

        var allocator = new SmartAddressAllocator(effectiveOptions.TimerTimeBaseMs, effectiveOptions.StringBytes);
        var allocations = new List<SmartAddressAllocation>(variables.Count);
        var entries = new List<SmartSymbolEntry>(variables.Count);

        foreach (var variable in variables)
        {
            var allocation = allocator.Allocate(variable);
            allocations.Add(allocation);

            if (!SiemensSmartEngineeringWorker.IsValidSymbolName(variable.Name))
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.InvalidSymbolName,
                    $"Variable name '{variable.Name}' would be rejected by the Siemens SMART symbol-name guard; it is emitted unchanged."));
            }

            var comment = string.IsNullOrWhiteSpace(variable.Comment)
                ? (deviceComments.TryGetValue(variable.Name, out var deviceComment) ? deviceComment : null)
                : variable.Comment;

            entries.Add(new SmartSymbolEntry(variable.Name, allocation.Address, allocation.DataType, variable.Kind, comment));

            if (allocation.Note.Contains("unparsable hint", StringComparison.Ordinal))
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.AddressHintIgnored,
                    $"Variable '{variable.Name}': {allocation.Note}. The variable was allocated instead."));
            }

            if (string.IsNullOrEmpty(allocation.Address) && variable.Kind != VariableKind.Constant)
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.DevicePoolExhausted,
                    $"Variable '{variable.Name}': {allocation.Note}. No device could be allocated."));
            }
        }

        diagnostics.AddRange(allocator.Validate(allocations));

        var tempMemoryByte = allocator.HighestMemoryByte + 1;
        if (tempMemoryByte < 0) tempMemoryByte = 0;

        return new SmartSymbolMap(entries, diagnostics, tempMemoryByte, allocator.TimerTimeBaseMs);
    }

    /// <summary>
    /// Resolves an IR variable reference to a device operand. Composite references such as <c>T1.Q</c>, <c>T1.ET</c>,
    /// <c>C1.CV</c> resolve to the base device (on an S7-200 SMART the timer device number is both the timer bit and its
    /// current-value word).
    /// </summary>
    public bool TryResolveOperand(string variableOrMember, out string operand, out string? note)
    {
        operand = string.Empty;
        note = null;
        if (string.IsNullOrWhiteSpace(variableOrMember)) return false;

        var name = variableOrMember.Trim();
        if (_byName.TryGetValue(name, out var direct))
        {
            if (!direct.HasDevice) return false;
            operand = direct.Address;
            return true;
        }

        var dot = name.IndexOf('.');
        if (dot <= 0) return false;

        var baseName = name[..dot];
        var member = name[(dot + 1)..].ToUpperInvariant();
        if (!_byName.TryGetValue(baseName, out var baseEntry) || !baseEntry.HasDevice) return false;

        var type = baseEntry.DataType.ToUpperInvariant();
        var isTimer = type is "TON" or "TOF" or "TP";
        var isCounter = type is "CTU" or "CTD" or "CTUD";

        if (isTimer && member is "Q" or "ET")
        {
            operand = baseEntry.Address;
            note = member == "Q" ? "timer bit" : "timer current value (same device number as a word)";
            return true;
        }

        if (isCounter && member is "Q" or "CV" or "QU" or "QD")
        {
            operand = baseEntry.Address;
            note = member is "Q" or "QU" or "QD" ? "counter bit" : "counter current value";
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves a <see cref="VariableKind.Constant"/> variable to its literal text: constants occupy no device, so the
    /// emitters substitute the value where a constant is referenced.
    /// </summary>
    public bool TryResolveConstant(string name, out string literal)
    {
        literal = string.Empty;
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (!_byName.TryGetValue(name.Trim(), out var entry)) return false;
        if (entry.Kind != VariableKind.Constant || string.IsNullOrWhiteSpace(entry.Address)) return false;
        literal = entry.Address;
        return true;
    }

    public string ToCsv()
    {
        var builder = new StringBuilder();
        builder.Append(CsvHeader).Append('\n');
        foreach (var entry in Entries)
        {
            builder.Append(CsvField(entry.Name)).Append(',')
                .Append(CsvField(entry.Address)).Append(',')
                .Append(CsvField(entry.DataType)).Append(',')
                .Append(CsvField(entry.Kind.ToString())).Append(',')
                .Append(CsvField(entry.Comment ?? string.Empty)).Append('\n');
        }

        return builder.ToString();
    }

    private static string CsvField(string value)
    {
        if (value.Length == 0) return string.Empty;
        var needsQuote = value.IndexOfAny([',', '"', '\n', '\r']) >= 0;
        if (!needsQuote) return value;
        return '"' + value.Replace("\"", "\"\"") + '"';
    }

    /// <summary>
    /// Parses a symbol table produced by <see cref="ToCsv"/>. Used by the format check (round trip) and by
    /// <see cref="SmartLadderEngineeringBackend.ImportAsync"/> (symbol-only import).
    /// </summary>
    public static bool TryParseCsv(string? text, out IReadOnlyList<SmartSymbolEntry> entries, out string error)
    {
        entries = [];
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Symbol table is empty.";
            return false;
        }

        var lines = LadderArtifactWriter.NormalizeLineEndings(text).Split('\n');
        var rows = new List<SmartSymbolEntry>();
        var headerSeen = false;

        for (var lineNumber = 0; lineNumber < lines.Length; lineNumber++)
        {
            var line = lines[lineNumber];
            if (line.Length == 0) continue;

            var fields = SplitCsvLine(line);
            if (!headerSeen)
            {
                if (fields.Count < 4 || !string.Equals(fields[0], "Symbol", StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Line {lineNumber + 1}: expected the header '{CsvHeader}'.";
                    return false;
                }

                headerSeen = true;
                continue;
            }

            if (fields.Count < 4)
            {
                error = $"Line {lineNumber + 1}: expected at least 4 fields, found {fields.Count}.";
                return false;
            }

            if (!Enum.TryParse<VariableKind>(fields[3], ignoreCase: true, out var kind))
            {
                error = $"Line {lineNumber + 1}: unknown variable kind '{fields[3]}'.";
                return false;
            }

            rows.Add(new SmartSymbolEntry(
                fields[0],
                fields[1],
                fields[2],
                kind,
                fields.Count > 4 && fields[4].Length > 0 ? fields[4] : null));
        }

        if (!headerSeen)
        {
            error = "Symbol table has no header row.";
            return false;
        }

        if (rows.Count == 0)
        {
            error = "Symbol table contains no symbols.";
            return false;
        }

        entries = rows;
        return true;
    }

    private static List<string> SplitCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c == '"')
            {
                inQuotes = true;
                continue;
            }

            if (c == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        fields.Add(current.ToString());
        return fields;
    }
}

/// <summary>A variable name the program refers to, with the data type that reference implies.</summary>
public sealed record SmartSymbolReference(string Name, string DataType);

/// <summary>
/// Collects variable references out of a <see cref="LadderProgram"/> so the symbol map can declare what the program
/// needs before any text is emitted. Composite references (<c>T1.Q</c>) are recorded as their base variable.
/// </summary>
public static class SmartSymbolReferences
{
    public static IReadOnlyList<SmartSymbolReference> Collect(LadderProgram program)
    {
        var ordered = new List<SmartSymbolReference>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string? name, string dataType)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            var trimmed = name.Trim();
            var dot = trimmed.IndexOf('.');
            var candidate = dot > 0 ? trimmed[..dot] : trimmed;
            if (candidate.Length == 0) return;

            if (!seen.Add(candidate)) return;
            ordered.Add(new SmartSymbolReference(candidate, dataType));
        }

        void AddOperand(string? operand, string dataType)
        {
            if (operand is null) return;
            var text = operand.Trim();
            if (!LadderConditionGraph.IsIdentifier(text)) return; // literal, not a variable
            Add(text, dataType);
        }

        foreach (var network in program.Networks)
        {
            foreach (var element in network.Elements)
            {
                switch (element)
                {
                    case NormallyOpenContact or NormallyClosedContact or PositiveEdgeContact or NegativeEdgeContact
                        or OutputCoil or SetCoil or ResetCoil or NegatedCoil:
                        Add(element.Variable, "BOOL");
                        break;
                    case TimerOn timerOn:
                        Add(timerOn.Variable, "BOOL");
                        Add(timerOn.Instance, "TON");
                        break;
                    case TimerOff timerOff:
                        Add(timerOff.Variable, "BOOL");
                        Add(timerOff.Instance, "TOF");
                        break;
                    case TimerPulse timerPulse:
                        Add(timerPulse.Variable, "BOOL");
                        Add(timerPulse.Instance, "TP");
                        break;
                    case CounterUp counterUp:
                        Add(counterUp.Variable, "BOOL");
                        Add(counterUp.Instance, "CTU");
                        AddOperand(counterUp.Reset, "BOOL");
                        break;
                    case CounterDown counterDown:
                        Add(counterDown.Variable, "BOOL");
                        Add(counterDown.Instance, "CTD");
                        AddOperand(counterDown.Load, "BOOL");
                        break;
                    case CounterUpDown counterUpDown:
                        Add(counterUpDown.Variable, "BOOL");
                        Add(counterUpDown.Instance, "CTUD");
                        AddOperand(counterUpDown.CountDown, "BOOL");
                        AddOperand(counterUpDown.Reset, "BOOL");
                        AddOperand(counterUpDown.Load, "BOOL");
                        break;
                    case Compare compare:
                        AddOperand(compare.OperandA, "INT");
                        AddOperand(compare.OperandB, "INT");
                        break;
                    case Move move:
                        AddOperand(move.Source, "INT");
                        AddOperand(move.Target, "INT");
                        break;
                    case Arithmetic arithmetic:
                        AddOperand(arithmetic.OperandA, "INT");
                        AddOperand(arithmetic.OperandB, "INT");
                        AddOperand(arithmetic.Target, "INT");
                        break;
                    case FunctionBlockCall call:
                        Add(call.Instance, string.IsNullOrWhiteSpace(call.BlockType) ? "BOOL" : call.BlockType.Trim().ToUpperInvariant());
                        foreach (var argument in call.Arguments)
                        {
                            if (LadderConditionGraph.IsIdentifier(argument.Value)) Add(argument.Value.Trim(), "BOOL");
                        }

                        break;
                    case VendorInstruction instruction:
                        foreach (var operand in instruction.Operands)
                        {
                            if (LadderConditionGraph.IsIdentifier(operand)) Add(operand.Trim(), "BOOL");
                        }

                        break;
                }
            }
        }

        return ordered;
    }
}
