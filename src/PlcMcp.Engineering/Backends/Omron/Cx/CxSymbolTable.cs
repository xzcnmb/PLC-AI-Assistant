using System.Text;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Omron.Cx;

/// <summary>One row of the CX-Programmer symbol table: a variable name bound to a CS/CJ device address.</summary>
public sealed record CxSymbolEntry(
    string Name,
    CxDeviceAddress Address,
    string DataType,
    VariableKind Kind,
    string? Comment,
    bool AddressWasDeclared)
{
    /// <summary>Address as written into mnemonic operands and the CSV (CIO in its bare form).</summary>
    public string AddressText => Address.ToText(CxAddressStyle.BareCio);

    /// <summary>Address in the fully prefixed form, used as the unique key of the table and in bug reports.</summary>
    public string CanonicalAddress => Address.ToText(CxAddressStyle.Prefixed);
}

/// <summary>Address → variable/comment table of one generated program.</summary>
public sealed class CxSymbolTable
{
    private readonly Dictionary<string, CxSymbolEntry> _byName;
    private readonly Dictionary<string, CxSymbolEntry> _byAddress;

    internal CxSymbolTable(
        IReadOnlyList<CxSymbolEntry> entries,
        Dictionary<string, CxSymbolEntry> byName,
        Dictionary<string, CxSymbolEntry> byAddress)
    {
        Entries = entries;
        _byName = byName;
        _byAddress = byAddress;
    }

    public IReadOnlyList<CxSymbolEntry> Entries { get; }

    /// <summary>
    /// Resolves a variable reference. Composite IR names (<c>T1.Q</c>, <c>T1.ET</c>, <c>C1.CV</c>) resolve to the
    /// base timer/counter address and report the member through <paramref name="member"/>, because in CS/CJ the
    /// completion flag and the PV are read from the same TC number.
    /// </summary>
    public bool TryResolve(string? reference, out CxSymbolEntry entry, out string? member)
    {
        entry = null!;
        member = null;
        if (string.IsNullOrWhiteSpace(reference)) return false;

        var text = reference.Trim();
        var dot = text.IndexOf('.');
        var name = dot < 0 ? text : text[..dot];
        if (dot >= 0) member = text[(dot + 1)..];
        return _byName.TryGetValue(name, out entry!);
    }

    /// <summary>Resolves a variable reference, ignoring any instance member suffix.</summary>
    public bool TryResolve(string? reference, out CxSymbolEntry entry) => TryResolve(reference, out entry, out _);

    /// <summary>Reverse lookup: the variable bound to an address, if any.</summary>
    public bool TryGetByAddress(CxDeviceAddress address, out CxSymbolEntry entry)
        => _byAddress.TryGetValue(address.ToText(CxAddressStyle.Prefixed), out entry!);

    /// <summary>
    /// CSV rendering of the table (UTF-8, LF line endings, <c>,</c>-separated, RFC 4180 quoting).
    /// Columns: Name,Address,DataType,Kind,Comment,AddressSource.
    /// </summary>
    public string ToCsv()
    {
        var sb = new StringBuilder();
        sb.Append("Name,Address,DataType,Kind,Comment,AddressSource\n");
        foreach (var e in Entries)
        {
            sb.Append(Csv(e.Name)).Append(',')
              .Append(Csv(e.AddressText)).Append(',')
              .Append(Csv(e.DataType)).Append(',')
              .Append(Csv(e.Kind.ToString())).Append(',')
              .Append(Csv(e.Comment ?? string.Empty)).Append(',')
              .Append(Csv(e.AddressWasDeclared ? "declared" : "allocated"))
              .Append('\n');
        }
        return sb.ToString();
    }

    private static string Csv(string value)
        => value.IndexOfAny([',', '"', '\n', '\r']) >= 0
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
}

public sealed record CxSymbolTableBuildResult(CxSymbolTable Table, IReadOnlyList<LadderDiagnostic> Diagnostics);

/// <summary>
/// Builds the CX-Programmer symbol table for a program: declared addresses win, everything else is allocated
/// deterministically into documented pools so that two runs of the same project produce byte-identical output.
/// </summary>
public static class CxSymbolTableBuilder
{
    /// <summary>First CIO word used for declared/auto-allocated <see cref="VariableKind.Output"/> bits.</summary>
    public const int OutputCioStartWord = 100;

    private enum AddressClass { InputBit, OutputBit, InternalBit, Word, Timer, Counter }

    public static CxSymbolTableBuildResult Build(EngineeringProject project, LadderProgram program)
    {
        var diagnostics = new List<LadderDiagnostic>();
        var entries = new List<CxSymbolEntry>();
        var byName = new Dictionary<string, CxSymbolEntry>(StringComparer.Ordinal);
        var byAddress = new Dictionary<string, CxSymbolEntry>(StringComparer.Ordinal);
        var referenced = CollectReferencedNames(program);

        // Pass 1 — declared variables with an explicit address hint.
        foreach (var v in project.Variables)
        {
            if (v.Kind == VariableKind.Constant) continue;

            if (!string.IsNullOrWhiteSpace(v.Address))
            {
                if (CxDeviceAddress.TryParse(v.Address, out var address, out var parseDiagnostic))
                {
                    var entry = new CxSymbolEntry(v.Name, address, v.DataType, v.Kind, v.Comment, AddressWasDeclared: true);
                    AddEntry(entry, diagnostics);
                    continue;
                }
                diagnostics.Add(new LadderDiagnostic(
                    DiagnosticSeverity.Error,
                    CxMnemonicCodes.InvalidDeclaredAddress,
                    $"Variable '{v.Name}' declares address '{v.Address}', which is not a CS/CJ device address " +
                    $"({parseDiagnostic?.Code}: {parseDiagnostic?.Message}); it was auto-allocated instead."));
            }
        }

        // Pass 2 — declared variables without an address (or with a rejected one).
        foreach (var v in project.Variables)
        {
            if (v.Kind == VariableKind.Constant) continue;
            if (byName.ContainsKey(v.Name)) continue;

            var address = Allocate(Classify(v));
            if (address is null) continue; // exhausted pool: Allocate already reported it

            AddEntry(new CxSymbolEntry(v.Name, address, v.DataType, v.Kind, v.Comment, AddressWasDeclared: false), diagnostics);
            diagnostics.Add(new LadderDiagnostic(
                DiagnosticSeverity.Info,
                CxMnemonicCodes.AutoAllocated,
                $"Variable '{v.Name}' had no usable address and was allocated to {address.ToText()}."));
        }

        // Pass 3 — names the program references but the project never declares.
        foreach (var (name, cls) in referenced)
        {
            if (byName.ContainsKey(name)) continue;

            var dataType = cls switch
            {
                AddressClass.Timer => "TON",
                AddressClass.Counter => "CTU",
                AddressClass.Word => "INT",
                _ => "BOOL"
            };
            var address = Allocate(cls);
            if (address is null) continue;

            AddEntry(new CxSymbolEntry(name, address, dataType, VariableKind.Internal, Comment: null, AddressWasDeclared: false), diagnostics);
            diagnostics.Add(new LadderDiagnostic(
                DiagnosticSeverity.Warning,
                CxMnemonicCodes.UndeclaredVariable,
                $"Variable '{name}' is used by the program but not declared in the project; " +
                $"it was declared as {dataType} at {address.ToText()}."));
        }

        return new CxSymbolTableBuildResult(new CxSymbolTable(entries, byName, byAddress), diagnostics);

        // ---- local helpers ---------------------------------------------------------------
        void AddEntry(CxSymbolEntry entry, List<LadderDiagnostic> diagnostics)
        {
            if (byName.ContainsKey(entry.Name))
            {
                diagnostics.Add(new LadderDiagnostic(
                    DiagnosticSeverity.Error, CxMnemonicCodes.DuplicateAddress,
                    $"Variable '{entry.Name}' appears more than once in the variable table; only the first definition is used."));
                return;
            }

            if (byAddress.TryGetValue(entry.CanonicalAddress, out var clash))
            {
                diagnostics.Add(new LadderDiagnostic(
                    DiagnosticSeverity.Error, CxMnemonicCodes.DuplicateAddress,
                    $"Variables '{clash.Name}' and '{entry.Name}' both claim address {entry.Address.ToText()}; " +
                    "the second one is kept in the symbol table but the clash must be fixed by hand."));
            }

            byName[entry.Name] = entry;
            byAddress.TryAdd(entry.CanonicalAddress, entry);
            entries.Add(entry);

            if (!IsCxIdentifier(entry.Name))
            {
                diagnostics.Add(new LadderDiagnostic(
                    DiagnosticSeverity.Warning, CxMnemonicCodes.SymbolNameCharacters,
                    $"Symbol '{entry.Name}' contains characters outside [A-Za-z0-9_]; it is written to the symbol CSV " +
                    "only and never appears in the mnemonic text."));
            }
        }

        CxDeviceAddress? Allocate(AddressClass cls)
        {
            var address = cls switch
            {
                AddressClass.InputBit => NextCioBit(0),
                AddressClass.OutputBit => NextCioBit(OutputCioStartWord),
                AddressClass.InternalBit => NextWorkBit(),
                AddressClass.Word => NextDmWord(),
                AddressClass.Timer => NextTcNumber(CxMemoryArea.Timer),
                AddressClass.Counter => NextTcNumber(CxMemoryArea.Counter),
                _ => null
            };
            if (address is null)
            {
                diagnostics.Add(new LadderDiagnostic(
                    DiagnosticSeverity.Error, CxMnemonicCodes.NumberOutOfRange,
                    $"The auto-allocation pool for {cls} is exhausted; declare explicit addresses for the remaining variables."));
            }
            return address;
        }

        CxDeviceAddress? NextCioBit(int startWord)
        {
            for (var word = startWord; word <= CxMemoryAreas.MaxCioWord; word++)
            {
                for (var bit = 0; bit <= CxMemoryAreas.MaxBit; bit++)
                {
                    var candidate = new CxDeviceAddress(CxMemoryArea.Cio, word, bit);
                    if (!byAddress.ContainsKey(candidate.ToText(CxAddressStyle.Prefixed)))
                        return candidate;
                }
            }
            return null;
        }

        CxDeviceAddress? NextWorkBit()
        {
            for (var word = 0; word <= CxMemoryAreas.MaxWorkWord; word++)
                for (var bit = 0; bit <= CxMemoryAreas.MaxBit; bit++)
                {
                    var candidate = new CxDeviceAddress(CxMemoryArea.WorkRelay, word, bit);
                    if (!byAddress.ContainsKey(candidate.ToText(CxAddressStyle.Prefixed)))
                        return candidate;
                }
            return null;
        }

        CxDeviceAddress? NextDmWord()
        {
            for (var word = 0; word <= CxMemoryAreas.MaxDmWord; word++)
            {
                var candidate = new CxDeviceAddress(CxMemoryArea.DataMemory, word);
                if (!byAddress.ContainsKey(candidate.ToText(CxAddressStyle.Prefixed)))
                    return candidate;
            }
            return null;
        }

        CxDeviceAddress? NextTcNumber(CxMemoryArea area)
        {
            var max = CxMemoryAreas.MaxNumber(area);
            for (var number = 0; number <= max; number++)
            {
                var candidate = new CxDeviceAddress(area, number);
                if (!byAddress.ContainsKey(candidate.ToText(CxAddressStyle.Prefixed)))
                    return candidate;
            }
            return null;
        }
    }

    private static AddressClass Classify(VariableDefinition v)
    {
        var dataType = v.DataType.ToUpperInvariant();
        if (v.Kind == VariableKind.Instance || VariableDefinition.StandardInstanceTypes.Contains(v.DataType))
        {
            if (dataType is "TON" or "TOF" or "TP") return AddressClass.Timer;
            if (dataType is "CTU" or "CTD" or "CTUD" or "CTR") return AddressClass.Counter;
        }

        return LadderValue.KindForDataType(v.DataType) switch
        {
            LadderValueKind.Bool => v.Kind switch
            {
                VariableKind.Input => AddressClass.InputBit,
                VariableKind.Output => AddressClass.OutputBit,
                _ => AddressClass.InternalBit
            },
            _ => AddressClass.Word
        };
    }

    private static Dictionary<string, AddressClass> CollectReferencedNames(LadderProgram program)
    {
        var map = new Dictionary<string, AddressClass>(StringComparer.Ordinal);

        void Add(string? reference, AddressClass cls = AddressClass.InternalBit)
        {
            if (string.IsNullOrWhiteSpace(reference)) return;
            var baseName = reference.Split('.')[0].Trim();
            if (baseName.Length == 0) return;
            // A timer/counter/word classification must win over the generic BOOL default.
            if (map.TryGetValue(baseName, out var existing) && existing != AddressClass.InternalBit) return;
            map[baseName] = cls;
        }

        // A device address written directly in an operand (D100, W10.03) is not a variable name and must not be
        // auto-declared, otherwise "D100" would silently become the variable D100 allocated at D0.
        void AddOperandIfIdentifier(string? operand, AddressClass cls = AddressClass.Word)
        {
            if (string.IsNullOrWhiteSpace(operand)) return;
            var text = operand.Trim();
            if (!LadderConditionGraph.IsIdentifier(text)) return;
            if (CxDeviceAddress.TryParse(text, out _, out _)) return;
            Add(text, cls);
        }

        foreach (var network in program.Networks)
        {
            foreach (var element in network.Elements)
            {
                Add(element.Variable);
                switch (element)
                {
                    case TimerOn t:
                        Add(t.Instance, AddressClass.Timer);
                        break;
                    case TimerOff t:
                        Add(t.Instance, AddressClass.Timer);
                        break;
                    case TimerPulse t:
                        Add(t.Instance, AddressClass.Timer);
                        break;
                    case CounterUp c:
                        Add(c.Instance, AddressClass.Counter);
                        Add(c.Reset);
                        break;
                    case CounterDown c:
                        Add(c.Instance, AddressClass.Counter);
                        Add(c.Load);
                        break;
                    case CounterUpDown c:
                        Add(c.Instance, AddressClass.Counter);
                        Add(c.Reset);
                        Add(c.Load);
                        Add(c.CountDown);
                        break;
                    case Compare cmp:
                        AddOperandIfIdentifier(cmp.OperandA);
                        AddOperandIfIdentifier(cmp.OperandB);
                        break;
                    case Move mv:
                        AddOperandIfIdentifier(mv.Source);
                        AddOperandIfIdentifier(mv.Target);
                        break;
                    case Arithmetic ar:
                        AddOperandIfIdentifier(ar.OperandA);
                        AddOperandIfIdentifier(ar.OperandB);
                        AddOperandIfIdentifier(ar.Target);
                        break;
                    case FunctionBlockCall fb:
                        Add(fb.Instance);
                        foreach (var argument in fb.Arguments.Values) AddOperandIfIdentifier(argument);
                        break;
                    case VendorInstruction vi:
                        foreach (var operand in vi.Operands) AddOperandIfIdentifier(operand);
                        break;
                }
            }
        }

        return map;
    }

    /// <summary>True for names that are valid as a CX-Programmer symbol (<c>[A-Za-z_][A-Za-z0-9_]*</c>, ≤ 32 characters).</summary>
    public static bool IsCxIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 32) return false;
        if (!char.IsLetter(name[0]) && name[0] != '_') return false;
        foreach (var ch in name)
            if (!char.IsLetterOrDigit(ch) && ch != '_') return false;
        return true;
    }
}
