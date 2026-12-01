using System.Globalization;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Siemens.Smart;

/// <summary>Emitted STL/AWL text plus everything the emitter had to say about it.</summary>
public sealed record SmartAwlDocument(string Text, IReadOnlyList<LadderDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    public int InstructionCount => Text.Split('\n').Count(line => IsInstructionLine(line));

    internal static bool IsInstructionLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal)) return false;
        return !trimmed.StartsWith("NETWORK", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Emits the S7-200 SMART statement list (STL / "AWL") form of a <see cref="LadderProgram"/>: per network, the
/// condition of every terminal element is reduced by <see cref="LadderConditionGraph"/> and then written as a
/// load/and/or instruction chain, followed by the box or coil instruction.
/// <para>
/// Only text is produced. Nothing here launches STEP 7-Micro/WIN SMART, imports or compiles — the listing is
/// <see cref="VerificationEvidence.Generated"/> (or <see cref="VerificationEvidence.FormatChecked"/> once
/// <see cref="SmartStlSyntaxChecker"/> has parsed it back). The mnemonic set used is documented in
/// <see cref="MnemonicSummary"/>; it is derived from the S7-200 SMART instruction set but has NOT been verified
/// against the vendor compiler on this machine.
/// </para>
/// <para>Codes: <see cref="SmartBackendCodes.ConditionReduction"/>, <c>BD-SMART-02x</c>, <c>BD-SMART-03x</c>.</para>
/// </summary>
public static class SmartStlEmitter
{
    /// <summary>The mnemonic families this emitter can produce (also the set the syntax checker validates against).</summary>
    public const string MnemonicSummary =
        "LD/LDN/A/AN/O/ON, LD|A|O + size(B/W/D/R) + compare(=, <>, >, >=, <, <=), " +
        "= / S / R / NOT, EU / ED (edges), TON / TOF / CTU / CTD / CTUD, MOVB / MOVW / MOVD / MOVR, " +
        "+I/-I/*I//I, +D/-D/*D//D, +R/-R/*R//R";

    public static SmartAwlDocument Emit(
        EngineeringProject project,
        LadderProgram program,
        SmartSymbolMap symbols,
        EngineeringTarget? target = null)
    {
        var emitter = new Emitter(symbols);
        var lines = emitter.Run(project, program, target);
        return new SmartAwlDocument(string.Join('\n', lines) + "\n", emitter.Diagnostics);
    }

    private sealed record CompareForm(char Size, string Operator)
    {
        public string With(string prefix) => prefix + Size + Operator;

        public CompareForm Invert() => this with
        {
            Operator = Operator switch
            {
                "=" => "<>",
                "<>" => "=",
                ">" => "<=",
                ">=" => "<",
                "<" => ">=",
                "<=" => ">",
                _ => Operator
            }
        };
    }

    private sealed record TermToken(string Operand, bool Negated, CompareForm? Compare);

    private sealed class Emitter
    {
        private readonly SmartSymbolMap _symbols;
        private readonly List<LadderDiagnostic> _diagnostics = new();
        private List<string> _sink = new();
        private string _networkId = string.Empty;
        private int _tempCount;

        public Emitter(SmartSymbolMap symbols) => _symbols = symbols;

        public IReadOnlyList<LadderDiagnostic> Diagnostics => _diagnostics;

        public List<string> Run(EngineeringProject project, LadderProgram program, EngineeringTarget? target)
        {
            var document = new List<string>();
            WriteHeader(document, project, program, target);

            var networkNumber = 0;
            foreach (var network in program.Networks)
            {
                networkNumber++;
                document.AddRange(EmitNetwork(network, networkNumber));
            }

            if (networkNumber == 0)
            {
                document.Add("// No network in the program: nothing to emit.");
                _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.EmptyProgram,
                    $"Program '{program.ProgramId}' has no networks, so no STL was generated."));
            }

            return document;
        }

        private void WriteHeader(List<string> document, EngineeringProject project, LadderProgram program, EngineeringTarget? target)
        {
            document.Add("// " + new string('=', 76));
            document.Add("// PLCmcp  S7-200 SMART  STL (AWL) listing  —  offline generation");
            document.Add($"// Project      : {project.ProjectId}{(string.IsNullOrWhiteSpace(project.Title) ? string.Empty : " — " + project.Title)}");
            document.Add($"// Program      : {program.ProgramId}{(string.IsNullOrWhiteSpace(program.Title) ? string.Empty : " — " + program.Title)}");
            document.Add($"// Target       : {VendorIdentity.SiemensSmart.ProductLines[0]}");
            document.Add($"// Hardware     : {(string.IsNullOrWhiteSpace(target?.CpuType) ? "(CPU unspecified)" : target!.CpuType)}" +
                         $"{(string.IsNullOrWhiteSpace(target?.Firmware) ? string.Empty : "; firmware " + target!.Firmware)}");
            document.Add($"// Symbol table : symbols.csv ({_symbols.Entries.Count} symbol(s))");
            document.Add($"// Timer base   : {_symbols.TimerTimeBaseMs} ms — PT counts = ceil(ms / {_symbols.TimerTimeBaseMs}); temporary markers start at MB{_symbols.TempMemoryByte}");
            document.Add($"// Mnemonics    : {MnemonicSummary}");
            document.Add("// Evidence     : Generated + PLCmcp format check only. No Siemens tool touched this file.");
            document.Add("// " + LadderBackendDisclaimers.Default);
            document.Add("// " + new string('=', 76));
            document.Add(string.Empty);
        }

        private List<string> EmitNetwork(LadderNetwork network, int networkNumber)
        {
            _networkId = network.Id;
            _tempCount = 0;

            var outer = _sink;
            _sink = new List<string>();
            try
            {
                foreach (var comment in network.Elements.OfType<RungComment>())
                {
                    if (!string.IsNullOrWhiteSpace(comment.Text)) _sink.Add("// " + comment.Text.Trim());
                }

                var terminals = network.Elements.Where(e => e is not PowerRailRight && LadderIrSchema.IsTerminal(e)).ToList();
                if (terminals.Count == 0)
                {
                    _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.EmptyProgram,
                        $"Network '{network.Id}' has no terminal element (coil, timer, counter, box); nothing was emitted for it.",
                        network.Id));
                }

                foreach (var terminal in terminals)
                {
                    EmitTerminal(network, terminal);
                }

                var body = _sink;
                var result = new List<string>
                {
                    $"NETWORK {networkNumber.ToString(CultureInfo.InvariantCulture)}" +
                    (string.IsNullOrWhiteSpace(network.Title) ? string.Empty : " // " + network.Title)
                };

                if (!string.IsNullOrWhiteSpace(network.Comment)) result.Insert(1, "// " + network.Comment.Trim());
                if (body.Count == 0) result.Add("// (nothing emitted)");
                result.AddRange(body);
                result.Add(string.Empty);
                return result;
            }
            finally
            {
                _sink = outer;
            }
        }

        private void EmitTerminal(LadderNetwork network, LadderElement terminal)
        {
            if (!string.IsNullOrWhiteSpace(terminal.Comment)) _sink.Add("// " + terminal.Comment.Trim());

            var reduction = LadderConditionGraph.Reduce(network, terminal);
            foreach (var diagnostic in reduction.Diagnostics)
            {
                _diagnostics.Add(new LadderDiagnostic(diagnostic.Severity, SmartBackendCodes.ConditionReduction,
                    $"Network '{network.Id}': {diagnostic.Message} ({diagnostic.Code})", network.Id, diagnostic.ElementId));
            }

            if (reduction.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                _sink.Add($"// element '{terminal.Id}' skipped: its condition cannot be reduced (see diagnostics)");
                return;
            }

            var condition = reduction.Condition;
            switch (terminal)
            {
                case OutputCoil coil:
                    if (TryDest(coil.Variable, coil.Id, out var output)) EmitInto(condition, ["= " + output]);
                    break;

                case SetCoil coil:
                    if (TryDest(coil.Variable, coil.Id, out var set)) EmitInto(condition, ["S " + set]);
                    break;

                case ResetCoil coil:
                    if (TryDest(coil.Variable, coil.Id, out var reset)) EmitInto(condition, ["R " + reset]);
                    break;

                case NegatedCoil coil:
                    if (TryDest(coil.Variable, coil.Id, out var negated)) EmitInto(condition, ["NOT", "= " + negated]);
                    break;

                case TimerOn timer:
                    EmitTimer(condition, "TON", timer.Instance, timer.Preset, timer.Id);
                    break;

                case TimerOff timer:
                    EmitTimer(condition, "TOF", timer.Instance, timer.Preset, timer.Id);
                    break;

                case TimerPulse timer:
                    _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.TimerPulseMapped,
                        $"Network '{network.Id}': TP instance '{timer.Instance}' has no S7-200 SMART pulse-timer box in this profile; " +
                        "it was emitted as TON. Review the retentive/edge behaviour before use.", network.Id, timer.Id));
                    EmitTimer(condition, "TON", timer.Instance, timer.Preset, timer.Id);
                    break;

                case CounterUp counter:
                    EmitCounter(condition, "CTU", counter.Instance, counter.Preset, counter.Reset, null, null, counter.Id);
                    break;

                case CounterDown counter:
                    EmitCounter(condition, "CTD", counter.Instance, counter.Preset, null, counter.Load, null, counter.Id);
                    break;

                case CounterUpDown counter:
                    EmitCounter(condition, "CTUD", counter.Instance, counter.Preset, counter.Reset, counter.Load, counter.CountDown, counter.Id);
                    break;

                case Move move:
                    EmitMove(condition, move, network.Id);
                    break;

                case Arithmetic arithmetic:
                    EmitArithmetic(condition, arithmetic, network.Id);
                    break;

                case FunctionBlockCall call:
                    _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.FunctionBlockCallUnsupported,
                        $"Network '{network.Id}': function block call '{call.BlockType}' (instance '{call.Instance}') has no STL form in this profile; " +
                        "it was not emitted. Rewrite it as coils/timers/counters or extend the backend.", network.Id, call.Id));
                    _sink.Add($"// FB call '{call.BlockType}' instance '{call.Instance}' not emitted (BD-SMART-033)");
                    break;

                case VendorInstruction instruction:
                    EmitVendorInstruction(instruction, network.Id);
                    break;

                default:
                    _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.UnsupportedElement,
                        $"Network '{network.Id}': element kind '{LadderIrSchema.KindOf(terminal)}' has no S7-200 SMART STL representation.",
                        network.Id, terminal.Id));
                    _sink.Add($"// element '{terminal.Id}' ({LadderIrSchema.KindOf(terminal)}) not emitted (BD-SMART-021)");
                    break;
            }
        }

        private void EmitTimer(LadderCondition condition, string mnemonic, string instance, string preset, string elementId)
        {
            if (!TryDest(instance, elementId, out var device)) return;
            if (!TryTimerPreset(preset, elementId, out var presetOperand)) return;
            EmitInto(condition, [$"{mnemonic} {device}, {presetOperand}"]);
        }

        private void EmitCounter(
            LadderCondition condition,
            string mnemonic,
            string instance,
            string preset,
            string? reset,
            string? load,
            string? countDown,
            string elementId)
        {
            if (!TryDest(instance, elementId, out var device)) return;
            if (!TryCounterPreset(preset, elementId, out var presetOperand)) return;

            EmitInto(condition, [$"{mnemonic} {device}, {presetOperand}"]);

            foreach (var (name, variable) in new[] { ("R", reset), ("LD", load), ("CD", countDown) })
            {
                if (string.IsNullOrWhiteSpace(variable)) continue;
                if (_symbols.TryResolveOperand(variable!, out var operand, out _))
                {
                    _sink.Add($"//   {name} input: {operand} — not expressible in the STL box form; wire it in the editor");
                    _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, SmartBackendCodes.ExtraBlockInput,
                        $"Network '{_networkId}': {mnemonic} '{instance}' {name} input '{variable}' is documented as a comment but not emitted as an instruction.",
                        _networkId, elementId));
                }
                else
                {
                    _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.MissingVariableReference,
                        $"Network '{_networkId}': {mnemonic} '{instance}' {name} input '{variable}' has no symbol in the S7-200 SMART symbol table.",
                        _networkId, elementId));
                }
            }
        }

        private void EmitMove(LadderCondition condition, Move move, string networkId)
        {
            if (!TryDest(move.Target, move.Id, out var target)) return;
            if (!TryOperand(move.Source, literalAllowed: true, move.Id, out var source)) return;

            var size = MoveSizeFor(move.Target);
            EmitInto(condition, [$"MOV{size} {source}, {target}"]);
            _ = networkId;
        }

        private void EmitArithmetic(LadderCondition condition, Arithmetic arithmetic, string networkId)
        {
            if (!TryDest(arithmetic.Target, arithmetic.Id, out var target)) return;

            var op = (arithmetic.Operator ?? string.Empty).Trim().ToUpperInvariant();
            if (op is not ("ADD" or "SUB" or "MUL" or "DIV"))
            {
                _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.UnsupportedArithmetic,
                    $"Network '{networkId}': arithmetic operator '{arithmetic.Operator}' has no S7-200 SMART equivalent in this profile; " +
                    "the element was not emitted.", networkId, arithmetic.Id));
                _sink.Add($"// arithmetic '{arithmetic.Operator}' not emitted (BD-SMART-023)");
                return;
            }

            if (!TryOperand(arithmetic.OperandA, literalAllowed: true, arithmetic.Id, out var operandA)) return;
            if (!TryOperand(arithmetic.OperandB, literalAllowed: true, arithmetic.Id, out var operandB)) return;

            var (arithSize, moveSize) = ArithmeticSizesFor(arithmetic.Target);
            var opLetter = op switch { "ADD" => "+", "SUB" => "-", "MUL" => "*", _ => "/" };

            // S7-200 SMART arithmetic keeps its accumulator in the destination: preload B, then apply A.
            EmitInto(condition, [$"MOV{moveSize} {operandB}, {target}", $"{opLetter}{arithSize} {operandA}, {target}"]);
        }

        private void EmitVendorInstruction(VendorInstruction instruction, string networkId)
        {
            if (!string.Equals(instruction.Vendor, "Siemens", StringComparison.OrdinalIgnoreCase))
            {
                _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.ForeignVendorInstruction,
                    $"Network '{networkId}': instruction '{instruction.InstructionCode}' is tagged for vendor '{instruction.Vendor}', not Siemens; " +
                    "it was rejected (the text is preserved in a comment).", networkId, instruction.Id));
                _sink.Add($"// rejected: {instruction.Vendor} '{instruction.InstructionCode}' {string.Join(", ", instruction.Operands)} (BD-SMART-031)");
                return;
            }

            _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.VendorInstructionPassThrough,
                $"Network '{networkId}': Siemens instruction '{instruction.InstructionCode}' was passed through verbatim and is unverified; " +
                "PLCmcp does not check its operand semantics.", networkId, instruction.Id));
            _sink.Add($"// vendor instruction passed through verbatim, unverified (BD-SMART-032)");
            _sink.Add($"// {instruction.InstructionCode} {string.Join(", ", instruction.Operands)}");
        }

        // ---- boolean condition emission ------------------------------------------------------------------------------

        private void EmitInto(LadderCondition condition, IReadOnlyList<string> assignments)
        {
            switch (condition)
            {
                case AndCondition andCondition when andCondition.Terms.Count > 1:
                    {
                        var tokens = andCondition.Terms.Select(TokenOf).ToList();
                        _sink.Add(LoadInstruction(tokens[0]));
                        for (var i = 1; i < tokens.Count; i++) _sink.Add(AndOrInstruction("A", tokens[i]));
                        _sink.AddRange(assignments);
                        return;
                    }
                case OrCondition orCondition when orCondition.Alternatives.Count > 1:
                    {
                        var tokens = orCondition.Alternatives.Select(TokenOf).ToList();
                        _sink.Add(LoadInstruction(tokens[0]));
                        for (var i = 1; i < tokens.Count; i++) _sink.Add(AndOrInstruction("O", tokens[i]));
                        _sink.AddRange(assignments);
                        return;
                    }
                default:
                    {
                        _sink.Add(LoadInstruction(TokenOf(condition)));
                        _sink.AddRange(assignments);
                        return;
                    }
            }
        }

        /// <summary>
        /// Turns a sub-expression into something usable inside a load/and/or instruction: a leaf becomes its operand
        /// (negation folded into the N-suffix), a composite becomes a temporary marker whose value is computed first.
        /// </summary>
        private TermToken TokenOf(LadderCondition condition)
        {
            switch (condition)
            {
                case ContactCondition contact:
                    var operand = OperandForCondition(contact.Variable);
                    if (contact.Form is ContactForm.NormallyOpen or ContactForm.NormallyClosed)
                        return new TermToken(operand, contact.Form == ContactForm.NormallyClosed, null);

                    var edgeMarker = NewTempMarker();
                    _sink.Add("LD " + operand);
                    _sink.Add(contact.Form == ContactForm.RisingEdge ? "EU" : "ED");
                    _sink.Add("= " + edgeMarker);
                    return new TermToken(edgeMarker, false, null);

                case CompareCondition compare:
                    {
                        var operandA = OperandForCondition(compare.OperandA, literalAllowed: true);
                        var operandB = OperandForCondition(compare.OperandB, literalAllowed: true);
                        return new TermToken($"{operandA}, {operandB}", false, new CompareForm(CompareSizeOf(compare), NormalizeOperator(compare.Operator)));
                    }

                case ConstCondition constant:
                    return new TermToken(SmartAddressMap.AlwaysOnBit, !constant.Value, null);

                case NotCondition notCondition:
                    {
                        var inner = TokenOf(notCondition.Inner);
                        return inner.Compare is null
                            ? inner with { Negated = !inner.Negated }
                            : inner with { Compare = inner.Compare.Invert() };
                    }

                default:
                    {
                        var marker = NewTempMarker();
                        EmitInto(condition, ["= " + marker]);
                        return new TermToken(marker, false, null);
                    }
            }
        }

        private string LoadInstruction(TermToken token)
        {
            if (token.Compare is { } compare) return compare.With("LD") + " " + token.Operand;
            return (token.Negated ? "LDN " : "LD ") + token.Operand;
        }

        private static string AndOrInstruction(string prefix, TermToken token)
        {
            if (token.Compare is { } compare) return compare.With(prefix) + " " + token.Operand;
            return prefix + (token.Negated ? "N " : " ") + token.Operand;
        }

        private string NewTempMarker()
        {
            var marker = "M" + (_symbols.TempMemoryByte + _tempCount / 8).ToString(CultureInfo.InvariantCulture) +
                         "." + (_tempCount % 8).ToString(CultureInfo.InvariantCulture);
            _tempCount++;
            return marker;
        }

        private string OperandForCondition(string variableOrLiteral, bool literalAllowed = false)
        {
            if (_symbols.TryResolveOperand(variableOrLiteral, out var operand, out _)) return operand;
            if (_symbols.TryResolveConstant(variableOrLiteral, out var constantValue)) return constantValue;
            var text = (variableOrLiteral ?? string.Empty).Trim();
            if (literalAllowed && !LadderConditionGraph.IsIdentifier(text)) return text;

            _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.MissingVariableReference,
                $"Network '{_networkId}': reference '{text}' has no symbol in the S7-200 SMART symbol table; the condition uses it verbatim.",
                _networkId));
            return text;
        }

        private char CompareSizeOf(CompareCondition compare)
        {
            var type = SmartTypeOf(compare.OperandA) ?? SmartTypeOf(compare.OperandB);
            return type switch
            {
                "DINT" => 'D',
                "REAL" => 'R',
                "INT" => 'W',
                _ => 'W'
            };
        }

        private static string NormalizeOperator(string? op) => (op ?? "EQ").Trim().ToUpperInvariant() switch
        {
            "EQ" or "=" => "=",
            "NE" or "<>" or "!=" => "<>",
            "GT" or ">" => ">",
            "GE" or ">=" => ">=",
            "LT" or "<" => "<",
            "LE" or "<=" => "<=",
            _ => "="
        };

        private string? SmartTypeOf(string variableOrMember)
        {
            if (string.IsNullOrWhiteSpace(variableOrMember)) return null;
            var name = variableOrMember.Trim();
            if (_symbols.TryGetEntry(name, out var entry)) return entry.DataType;

            var dot = name.IndexOf('.');
            if (dot > 0 && _symbols.TryGetEntry(name[..dot], out var baseEntry)) return baseEntry.DataType;
            return null;
        }

        private string MoveSizeFor(string? target) => SmartTypeOf(target ?? string.Empty) switch
        {
            "BOOL" => "B",
            "DINT" => "D",
            "REAL" => "R",
            _ => "W"
        };

        private (char Arithmetic, char Move) ArithmeticSizesFor(string? target) => SmartTypeOf(target ?? string.Empty) switch
        {
            "DINT" => ('D', 'D'),
            "REAL" => ('R', 'R'),
            _ => ('I', 'W')
        };

        // ---- operand helpers -----------------------------------------------------------------------------------------

        private bool TryDest(string? variable, string? elementId, out string destination)
        {
            destination = string.Empty;
            if (_symbols.TryResolveOperand(variable ?? string.Empty, out var resolved, out _))
            {
                destination = resolved;
                return true;
            }

            _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.MissingVariableReference,
                $"Network '{_networkId}': element '{elementId}' writes '{variable}', which has no device in the S7-200 SMART symbol table; " +
                "the element was skipped.", _networkId, elementId));
            return false;
        }

        private bool TryOperand(string? variableOrLiteral, bool literalAllowed, string? elementId, out string operand)
        {
            operand = string.Empty;
            if (_symbols.TryResolveOperand(variableOrLiteral ?? string.Empty, out var resolved, out _))
            {
                operand = resolved;
                return true;
            }
            if (_symbols.TryResolveConstant(variableOrLiteral ?? string.Empty, out var constantText))
            {
                operand = constantText;
                return true;
            }

            var text = (variableOrLiteral ?? string.Empty).Trim();
            if (literalAllowed && text.Length > 0 && !LadderConditionGraph.IsIdentifier(text))
            {
                operand = text;
                return true;
            }

            _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.MissingVariableReference,
                $"Network '{_networkId}': element '{elementId}' reads '{text}', which has no device in the S7-200 SMART symbol table; " +
                "the element was skipped.", _networkId, elementId));
            return false;
        }

        private bool TryTimerPreset(string preset, string elementId, out string operand)
        {
            operand = string.Empty;
            if (_symbols.TryResolveOperand(preset ?? string.Empty, out var resolved, out _))
            {
                operand = resolved;
                return true;
            }

            if (LadderValue.TryParseTime(preset, out var time))
            {
                var counts = (int)Math.Ceiling(time.TotalMilliseconds / _symbols.TimerTimeBaseMs);
                if (counts < 0) counts = 0;
                if (counts > 32767)
                {
                    _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.ExtraBlockInput,
                        $"Network '{_networkId}': timer '{elementId}' preset '{preset}' exceeds the 16-bit PT count range at a " +
                        $"{_symbols.TimerTimeBaseMs} ms time base; it was clamped to 32767.", _networkId, elementId));
                    counts = 32767;
                }

                operand = "+" + counts.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.MissingVariableReference,
                $"Network '{_networkId}': timer '{elementId}' preset '{preset}' is neither a TIME literal nor a symbol.",
                _networkId, elementId));
            return false;
        }

        private bool TryCounterPreset(string preset, string elementId, out string operand)
        {
            operand = string.Empty;
            if (_symbols.TryResolveOperand(preset ?? string.Empty, out var resolved, out _))
            {
                operand = resolved;
                return true;
            }

            if (int.TryParse((preset ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                operand = (value < 0 ? string.Empty : "+") + value.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.MissingVariableReference,
                $"Network '{_networkId}': counter '{elementId}' preset '{preset}' is neither an integer literal nor a symbol.",
                _networkId, elementId));
            return false;
        }
    }
}
