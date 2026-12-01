using System.Globalization;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Backends.Omron.Cx;

/// <summary>Constant prefix the emitter uses for timer/counter preset values.</summary>
public enum CxPresetForm
{
    /// <summary><c>#</c> prefix (BCD constant), the usual CS/CJ timer/counter PV form.</summary>
    Bcd,
    /// <summary><c>&amp;</c> prefix (binary/decimal constant), used when the PLC's PV data format is decimal.</summary>
    Decimal
}

/// <summary>
/// Emitter switches. Every switch is a documented <see cref="EngineeringTarget.Options"/> key so that a run is reproducible
/// from the target alone; the defaults are the ones this emitter was designed and format-checked against.
/// </summary>
public sealed record CxMnemonicOptions(
    CxAddressStyle AddressStyle = CxAddressStyle.BareCio,
    CxPresetForm PresetForm = CxPresetForm.Bcd,
    bool EmitRungComments = true,
    bool EmitEnd = true,
    string? AlwaysOnAddress = null)
{
    /// <summary><c>bare</c> (default) | <c>prefixed</c>.</summary>
    public const string OptionAddressStyle = "Cx.AddressStyle";
    /// <summary><c>bcd</c> (default) | <c>decimal</c>.</summary>
    public const string OptionPresetForm = "Cx.PresetForm";
    /// <summary><c>true</c> (default) | <c>false</c>.</summary>
    public const string OptionEmitRungComments = "Cx.EmitRungComments";
    /// <summary><c>true</c> (default) | <c>false</c>.</summary>
    public const string OptionEmitEnd = "Cx.EmitEnd";
    /// <summary>Device address used for unconditional rungs, for example <c>A200.13</c> (always-ON flag of the target CPU).</summary>
    public const string OptionAlwaysOnAddress = "Cx.AlwaysOnAddress";

    public static CxMnemonicOptions FromTarget(EngineeringTarget target)
    {
        var defaults = new CxMnemonicOptions();
        var options = target.Options;

        var addressStyle = Read(options, OptionAddressStyle) is { } style && style.Equals("prefixed", StringComparison.OrdinalIgnoreCase)
            ? CxAddressStyle.Prefixed
            : defaults.AddressStyle;

        var presetForm = Read(options, OptionPresetForm) is { } preset && preset.Equals("decimal", StringComparison.OrdinalIgnoreCase)
            ? CxPresetForm.Decimal
            : defaults.PresetForm;

        return new CxMnemonicOptions(
            addressStyle,
            presetForm,
            ReadBool(options, OptionEmitRungComments) ?? defaults.EmitRungComments,
            ReadBool(options, OptionEmitEnd) ?? defaults.EmitEnd,
            Read(options, OptionAlwaysOnAddress));
    }

    private static string? Read(IReadOnlyDictionary<string, string> options, string key)
        => options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static bool? ReadBool(IReadOnlyDictionary<string, string> options, string key)
        => Read(options, key) is { } text ? bool.TryParse(text, out var parsed) ? parsed : null : null;
}

/// <summary>Mnemonic body of one program: instruction/comment lines plus everything the emitter could not represent.</summary>
public sealed record CxMnemonicProgram(
    IReadOnlyList<string> Lines,
    IReadOnlyList<LadderDiagnostic> Diagnostics,
    int InstructionCount,
    int RungCount);

/// <summary>
/// Turns a <see cref="LadderProgram"/> into CX-Programmer mnemonic-list text.
/// <para>
/// Dialect (documented, <b>not verified against CX-Programmer</b>): one instruction per line, mnemonic first, operands
/// separated by single spaces; <c>//</c> lines are comments. Boolean logic is linearised with the classic block scheme:
/// a leaf becomes <c>LD</c>/<c>LD NOT</c>, a series term becomes <c>AND</c>/<c>AND NOT</c>, a parallel term becomes
/// <c>OR</c>/<c>OR NOT</c>, and composite sub-blocks are combined with <c>AND LD</c>/<c>OR LD</c>. A rung ends with its coil
/// or block instruction.
/// </para>
/// <para>Anything this dialect cannot express faithfully is reported as an Error with a <c>CX-MN-*</c> code and the rung is
/// omitted — output is never silently wrong.</para>
/// </summary>
public static class CxMnemonicWriter
{
    /// <summary>Instruction set this emitter can emit, with the operand roles the format checker enforces.</summary>
    public static readonly IReadOnlyDictionary<string, CxInstructionSpec> Instructions =
        new Dictionary<string, CxInstructionSpec>(StringComparer.Ordinal)
        {
            ["LD"] = new("LD", [CxOperandRole.Address]),
            ["LD NOT"] = new("LD NOT", [CxOperandRole.Address]),
            ["AND"] = new("AND", [CxOperandRole.Address]),
            ["AND NOT"] = new("AND NOT", [CxOperandRole.Address]),
            ["OR"] = new("OR", [CxOperandRole.Address]),
            ["OR NOT"] = new("OR NOT", [CxOperandRole.Address]),
            ["AND LD"] = new("AND LD", []),
            ["OR LD"] = new("OR LD", []),
            ["OUT"] = new("OUT", [CxOperandRole.Address]),
            ["OUT NOT"] = new("OUT NOT", [CxOperandRole.Address]),
            ["SET"] = new("SET", [CxOperandRole.Address]),
            ["RSET"] = new("RSET", [CxOperandRole.Address]),
            ["DIFU"] = new("DIFU", [CxOperandRole.Address]),
            ["DIFD"] = new("DIFD", [CxOperandRole.Address]),
            ["KEEP"] = new("KEEP", [CxOperandRole.Address, CxOperandRole.Address]),
            ["TIM"] = new("TIM", [CxOperandRole.TcNumber, CxOperandRole.Constant]),
            ["TIMX"] = new("TIMX", [CxOperandRole.TcNumber, CxOperandRole.Constant]),
            ["CNT"] = new("CNT", [CxOperandRole.TcNumber, CxOperandRole.Constant]),
            ["CNTX"] = new("CNTX", [CxOperandRole.TcNumber, CxOperandRole.Constant]),
            ["MOV"] = new("MOV", [CxOperandRole.AddressOrConstant, CxOperandRole.Address]),
            ["NOP"] = new("NOP", []),
            ["END"] = new("END", [])
        };

    /// <summary>Instructions a <see cref="VendorInstruction"/> may pass through (Omron tag only).</summary>
    public static readonly IReadOnlySet<string> PassthroughInstructions =
        new HashSet<string>(Instructions.Keys, StringComparer.Ordinal);

    public static CxMnemonicProgram Build(LadderProgram program, CxSymbolTable symbols, CxMnemonicOptions? options = null)
    {
        var emitter = new Emitter(symbols, options ?? new CxMnemonicOptions());
        emitter.Run(program);
        return new CxMnemonicProgram(emitter.Lines, emitter.Diagnostics, emitter.InstructionCount, emitter.RungCount);
    }

    private sealed class Emitter
    {
        private readonly CxSymbolTable _symbols;
        private readonly CxMnemonicOptions _options;

        public Emitter(CxSymbolTable symbols, CxMnemonicOptions options)
        {
            _symbols = symbols;
            _options = options;
        }

        public List<string> Lines { get; } = [];
        public List<LadderDiagnostic> Diagnostics { get; } = [];
        public int InstructionCount { get; private set; }
        public int RungCount { get; private set; }

        private bool _rungFailed;
        private string _networkId = string.Empty;
        private string _elementId = string.Empty;

        public void Run(LadderProgram program)
        {
            if (program.Networks.Count == 0)
            {
                Diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, CxMnemonicCodes.NoNetworks,
                    $"Program '{program.ProgramId}' has no networks; only the END instruction was emitted."));
            }

            foreach (var network in program.Networks)
            {
                _networkId = network.Id;

                if (_options.EmitRungComments && !string.IsNullOrWhiteSpace(network.Title))
                    Lines.Add($"// N:{network.Id} {network.Title}");
                if (_options.EmitRungComments)
                    foreach (var text in network.Elements.OfType<RungComment>())
                        Lines.Add($"// {text.Text}");

                var terminals = network.Elements
                    .Where(e => LadderIrSchema.IsTerminal(e) && e is not PowerRailRight)
                    .ToList();

                if (terminals.Count == 0)
                {
                    Diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, CxMnemonicCodes.RungWithoutTerminal,
                        $"Network '{network.Id}' has no terminal element, so it produced no mnemonic.", network.Id));
                    continue;
                }

                foreach (var terminal in terminals) EmitRung(network, terminal);
            }

            if (_options.EmitEnd)
            {
                Lines.Add("END");
                InstructionCount++;
            }
        }

        private void EmitRung(LadderNetwork network, LadderElement terminal)
        {
            _rungFailed = false;
            _elementId = terminal.Id;

            var prolog = new List<string>();
            var body = new List<string>();

            EmitProlog(terminal, prolog);
            if (_rungFailed) return;

            var reduction = LadderConditionGraph.Reduce(network, terminal);
            var reductionErrors = reduction.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (reductionErrors.Count > 0)
            {
                Diagnostics.AddRange(reductionErrors);
                return;
            }

            EmitCondition(reduction.Condition, body);
            if (_rungFailed) return;

            EmitTerminalInstruction(terminal, body);
            if (_rungFailed) return;

            if (body.Count == 0)
            {
                Diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, CxMnemonicCodes.RungWithoutTerminal,
                    $"Element '{terminal.Id}' produced no instruction.", network.Id, terminal.Id));
                return;
            }

            Lines.AddRange(prolog);
            Lines.AddRange(body);
            InstructionCount += prolog.Count + body.Count;
            RungCount++;
        }

        // ---- condition tree -> LD/AND/OR block sequence ------------------------------------

        private void EmitCondition(LadderCondition condition, List<string> body)
        {
            if (_rungFailed) return;
            switch (condition)
            {
                case ContactCondition contact:
                    EmitLoad(body, contact);
                    return;
                case CompareCondition compare:
                    Fail(CxMnemonicCodes.CompareNotRepresentable,
                        $"Compare '{compare.OperandA} {compare.Operator} {compare.OperandB}' feeds the rung, but this emitter does not " +
                        "emit comparison contacts (the CX-Programmer symbol-comparison contact syntax is unverified); the rung was omitted.");
                    return;
                case ConstCondition { Value: true }:
                    EmitAlwaysOn(body);
                    return;
                case ConstCondition:
                    Fail(CxMnemonicCodes.UnconditionalRung, "The rung condition is constant FALSE, which cannot be emitted.");
                    return;
                case NotCondition:
                    Fail(CxMnemonicCodes.BlockNotRepresentable,
                        "A negated composite condition cannot be emitted; none of the modelled instructions inverts a logic block.");
                    return;
                case AndCondition and:
                    EmitAnd(and, body);
                    return;
                case OrCondition or:
                    EmitOr(or, body);
                    return;
                default:
                    Fail(CxMnemonicCodes.BlockNotRepresentable, $"Condition type '{condition.GetType().Name}' is not supported.");
                    return;
            }
        }

        private void EmitAlwaysOn(List<string> body)
        {
            if (string.IsNullOrWhiteSpace(_options.AlwaysOnAddress))
            {
                Fail(CxMnemonicCodes.UnconditionalRung,
                    "The rung has no condition. Set the target option '" + CxMnemonicOptions.OptionAlwaysOnAddress +
                    "' to the always-ON flag address of the target CPU (for example A200.13) to emit such rungs.");
                return;
            }

            if (!CxDeviceAddress.TryParse(_options.AlwaysOnAddress, out var address, out var addressDiagnostic))
            {
                Fail(addressDiagnostic?.Code ?? CxMnemonicCodes.MalformedAddress,
                    $"Option '{CxMnemonicOptions.OptionAlwaysOnAddress}' is not a valid device address: {addressDiagnostic?.Message}");
                return;
            }

            body.Add("LD " + address.ToText(_options.AddressStyle));
        }

        private void EmitLoad(List<string> body, ContactCondition contact)
        {
            if (contact.Form is ContactForm.RisingEdge or ContactForm.FallingEdge)
            {
                Fail(CxMnemonicCodes.EdgeContactNotRepresentable,
                    $"Contact '{contact.Variable}' is {(contact.Form == ContactForm.RisingEdge ? "rising" : "falling")}-edge " +
                    "differentiated; plain LD/AND/OR operands cannot carry differentiation and the rung was omitted.");
                return;
            }

            var address = ResolveAddress(contact.Variable);
            if (address is null) return;
            body.Add((contact.Form == ContactForm.NormallyClosed ? "LD NOT " : "LD ") + address);
        }

        private void EmitAnd(AndCondition and, List<string> body)
        {
            if (and.Terms.Count == 0) return;
            EmitCondition(and.Terms[0], body);
            if (_rungFailed) return;

            for (var i = 1; i < and.Terms.Count; i++)
            {
                EmitSeriesOrParallelTerm(and.Terms[i], body, series: true);
                if (_rungFailed) return;
            }
        }

        private void EmitOr(OrCondition or, List<string> body)
        {
            if (or.Alternatives.Count == 0) return;
            EmitCondition(or.Alternatives[0], body);
            if (_rungFailed) return;

            for (var i = 1; i < or.Alternatives.Count; i++)
            {
                EmitSeriesOrParallelTerm(or.Alternatives[i], body, series: false);
                if (_rungFailed) return;
            }
        }

        private void EmitSeriesOrParallelTerm(LadderCondition term, List<string> body, bool series)
        {
            if (term is ContactCondition contact)
            {
                if (contact.Form is ContactForm.RisingEdge or ContactForm.FallingEdge)
                {
                    Fail(CxMnemonicCodes.EdgeContactNotRepresentable,
                        $"Contact '{contact.Variable}' is edge differentiated; the rung was omitted.");
                    return;
                }

                var address = ResolveAddress(contact.Variable);
                if (address is null) return;

                var mnemonic = (series, contact.Form == ContactForm.NormallyClosed) switch
                {
                    (true, false) => "AND",
                    (true, true) => "AND NOT",
                    (false, false) => "OR",
                    (false, true) => "OR NOT"
                };
                body.Add(mnemonic + " " + address);
                return;
            }

            // Composite operand: emit it as its own block, then combine the last two blocks.
            EmitCondition(term, body);
            if (_rungFailed) return;
            body.Add(series ? "AND LD" : "OR LD");
        }

        // ---- terminal instructions --------------------------------------------------------

        /// <summary>Extra rung that must be committed before the terminal's own condition block.</summary>
        private void EmitProlog(LadderElement terminal, List<string> prolog)
        {
            // A CTU reset is a separate input in CX-Programmer; emit it as its own rung in front of the counter.
            if (terminal is not CounterUp counter || string.IsNullOrWhiteSpace(counter.Reset)) return;

            var counterEntry = ResolveSymbolEntry(counter.Instance);
            if (counterEntry is null) return;
            if (counterEntry.Address.Area != CxMemoryArea.Counter)
            {
                Fail(CxMnemonicCodes.WrongArea,
                    $"Counter instance '{counter.Instance}' is bound to {counterEntry.AddressText}, which is not in the C area.");
                return;
            }

            var resetAddress = ResolveAddress(counter.Reset);
            if (resetAddress is null) return;
            prolog.Add("LD " + resetAddress);
            prolog.Add("RSET " + counterEntry.Address.ToText(_options.AddressStyle));
        }

        private void EmitTerminalInstruction(LadderElement terminal, List<string> body)
        {
            switch (terminal)
            {
                case OutputCoil coil:
                    EmitCoil(body, coil.Variable, "OUT");
                    return;
                case NegatedCoil coil:
                    EmitCoil(body, coil.Variable, "OUT NOT");
                    return;
                case SetCoil coil:
                    EmitCoil(body, coil.Variable, "SET");
                    return;
                case ResetCoil coil:
                    EmitCoil(body, coil.Variable, "RSET");
                    return;
                case TimerOn timer:
                    EmitTimer(timer, body);
                    return;
                case CounterUp counter:
                    EmitCounter(counter, body);
                    return;
                case Move move:
                    EmitMove(move, body);
                    return;
                case VendorInstruction vendor:
                    EmitVendorInstruction(vendor, body);
                    return;
                case TimerOff:
                    Fail(CxMnemonicCodes.TimerOffNotRepresentable,
                        $"TimerOff '{terminal.Id}' (IEC TOF) has no single CS/CJ instruction; model it as TIM plus auxiliary logic " +
                        "and re-generate. The rung was omitted.");
                    return;
                case TimerPulse:
                    Fail(CxMnemonicCodes.TimerPulseNotRepresentable,
                        $"TimerPulse '{terminal.Id}' (IEC TP) has no single CS/CJ instruction; the rung was omitted.");
                    return;
                case CounterDown:
                    Fail(CxMnemonicCodes.CounterDownNotRepresentable,
                        $"CounterDown '{terminal.Id}' (IEC CTD) has no faithful CS/CJ instruction; the rung was omitted.");
                    return;
                case CounterUpDown:
                    Fail(CxMnemonicCodes.CounterUpDownNotRepresentable,
                        $"CounterUpDown '{terminal.Id}' (IEC CTUD) has no faithful CS/CJ instruction; the rung was omitted.");
                    return;
                case Arithmetic:
                    Fail(CxMnemonicCodes.ArithmeticNotRepresentable,
                        $"Arithmetic '{terminal.Id}' needs a BCD (ADD/SUB/MUL/DIV) or binary (+/-/*//) instruction choice that the IR " +
                        "does not state; use a VendorInstruction with the explicit Omron instruction code. The rung was omitted.");
                    return;
                case FunctionBlockCall:
                    Fail(CxMnemonicCodes.FunctionBlockNotRepresentable,
                        $"FunctionBlockCall '{terminal.Id}' needs CX-Programmer function-block instance syntax; the rung was omitted.");
                    return;
                default:
                    Fail(CxMnemonicCodes.BlockNotRepresentable,
                        $"Element kind '{LadderIrSchema.KindOf(terminal)}' has no mnemonic mapping; the rung was omitted.");
                    return;
            }
        }

        private void EmitCoil(List<string> body, string? variable, string mnemonic)
        {
            var address = ResolveAddress(variable);
            if (address is null) return;
            body.Add(mnemonic + " " + address);
        }

        private void EmitTimer(TimerOn timer, List<string> body)
        {
            var entry = ResolveSymbolEntry(timer.Instance);
            if (entry is null) return;
            if (entry.Address.Area != CxMemoryArea.Timer)
            {
                Fail(CxMnemonicCodes.WrongArea,
                    $"Timer instance '{timer.Instance}' is bound to {entry.AddressText}, which is not in the T area.");
                return;
            }

            if (!TryConvertPreset(timer.Preset, timerUnits: true, out var value)) return;
            body.Add($"TIM {entry.Address.ToTcOperandText()} {FormatConstant(value)}");
        }

        private void EmitCounter(CounterUp counter, List<string> body)
        {
            var entry = ResolveSymbolEntry(counter.Instance);
            if (entry is null) return;
            if (entry.Address.Area != CxMemoryArea.Counter)
            {
                Fail(CxMnemonicCodes.WrongArea,
                    $"Counter instance '{counter.Instance}' is bound to {entry.AddressText}, which is not in the C area.");
                return;
            }

            if (!TryConvertPreset(counter.Preset, timerUnits: false, out var value)) return;
            body.Add($"CNT {entry.Address.ToTcOperandText()} {FormatConstant(value)}");
        }

        private void EmitMove(Move move, List<string> body)
        {
            if (!TryOperandText(move.Source, CxOperandRole.AddressOrConstant, out var source)) return;
            if (!TryAddressText(move.Target, out var target)) return;
            body.Add($"MOV {source} {target}");
        }

        private void EmitVendorInstruction(VendorInstruction vendor, List<string> body)
        {
            if (!vendor.Vendor.Equals("Omron", StringComparison.OrdinalIgnoreCase))
            {
                Fail(CxMnemonicCodes.VendorMismatch,
                    $"VendorInstruction '{vendor.Id}' is tagged for vendor '{vendor.Vendor}', not Omron; the rung was omitted.");
                return;
            }

            var code = vendor.InstructionCode.Trim().ToUpperInvariant();
            if (!Instructions.TryGetValue(code, out var spec))
            {
                Fail(CxMnemonicCodes.UnsupportedInstructionCode,
                    $"Instruction '{vendor.InstructionCode}' is not in this emitter's Omron instruction table; the rung was omitted.");
                return;
            }

            if (spec.Operands.Count != vendor.Operands.Count)
            {
                Fail(CxMnemonicCodes.InvalidInstructionOperand,
                    $"Instruction '{code}' takes {spec.Operands.Count} operand(s) but {vendor.Operands.Count} were supplied.");
                return;
            }

            var rendered = new List<string>(vendor.Operands.Count);
            for (var i = 0; i < spec.Operands.Count; i++)
            {
                if (!TryOperandText(vendor.Operands[i], spec.Operands[i], out var operand)) return;
                rendered.Add(operand);
            }

            body.Add(rendered.Count == 0 ? code : code + " " + string.Join(' ', rendered));
        }

        // ---- operand and address helpers ---------------------------------------------------

        private string? ResolveSymbol(string? variable)
        {
            if (_symbols.TryResolve(variable, out var entry))
                return entry.Address.ToText(_options.AddressStyle);

            Fail(CxMnemonicCodes.UnresolvedVariable,
                $"Variable '{variable}' has no symbol-table entry, so no device address is available.");
            return null;
        }

        /// <summary>Symbol-table entry of a timer/counter instance, or null after reporting <c>CX-MN-104</c>.</summary>
        private CxSymbolEntry? ResolveSymbolEntry(string? variable)
        {
            if (_symbols.TryResolve(variable, out var entry)) return entry;

            Fail(CxMnemonicCodes.UnresolvedVariable,
                $"Variable '{variable}' has no symbol-table entry, so no device address is available.");
            return null;
        }

        /// <summary>Address text of a variable reference, or null after reporting <c>CX-MN-104</c>.</summary>
        private string? ResolveAddress(string? variable) => ResolveSymbol(variable);

        private bool TryAddressText(string operand, out string text)
        {
            text = string.Empty;
            if (_symbols.TryResolve(operand, out var entry))
            {
                text = entry.Address.ToText(_options.AddressStyle);
                return true;
            }

            if (!string.IsNullOrWhiteSpace(operand) && CxDeviceAddress.TryParse(operand, out var address, out _))
            {
                text = address.ToText(_options.AddressStyle);
                return true;
            }

            Fail(CxMnemonicCodes.UnresolvedVariable,
                $"Operand '{operand}' is neither a declared variable nor a CS/CJ device address.");
            return false;
        }

        /// <summary>
        /// Renders one operand. A literal position treats a pure decimal integer as a constant (CX-Programmer itself wants
        /// <c>#</c>/<c>&amp;</c> prefixes for constants, so a bare number is ambiguous); address positions treat a bare number
        /// as CIO.
        /// </summary>
        private bool TryOperandText(string? operand, CxOperandRole role, out string text)
        {
            text = string.Empty;
            if (string.IsNullOrWhiteSpace(operand))
            {
                Fail(CxMnemonicCodes.InvalidInstructionOperand, "An operand is empty.");
                return false;
            }

            var raw = operand.Trim();

            if (role == CxOperandRole.Constant)
            {
                if (IsConstant(raw))
                {
                    text = raw;
                    return true;
                }
                Fail(CxMnemonicCodes.InvalidInstructionOperand, $"Operand '{raw}' is not a constant (#BCD, &decimal or an integer).");
                return false;
            }

            if (role == CxOperandRole.AddressOrConstant && IsConstant(raw))
            {
                text = raw;
                return true;
            }

            if (role == CxOperandRole.TcNumber)
            {
                if (CxDeviceAddress.TryParse(raw, out var tc, out var tcDiagnostic) && CxMemoryAreas.IsTimerOrCounter(tc.Area))
                {
                    text = tc.ToTcOperandText();
                    return true;
                }
                if (raw.All(char.IsAsciiDigit))
                {
                    text = raw; // TIM/CNT accept the TC number without the area letter
                    return true;
                }
                Fail(CxMnemonicCodes.InvalidInstructionOperand,
                    $"Operand '{raw}' is not a timer/counter number ({tcDiagnostic?.Message}).");
                return false;
            }

            return TryAddressText(raw, out text);
        }

        /// <summary>#BCD constant, &amp;decimal constant, signed or plain integer.</summary>
        private static bool IsConstant(string text)
        {
            if (text.Length == 0) return false;
            var body = text[0] is '#' or '&' or '+' or '-' ? text[1..] : text;
            return body.Length > 0 && body.All(char.IsAsciiDigit);
        }

        private string FormatConstant(int value)
            => (_options.PresetForm == CxPresetForm.Decimal ? "&" : "#") + value.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// Converts an IR preset into a timer/counter PV. A TIME literal is converted to 0.1 s units (TIM resolution) for
        /// timers and rejected for counters; a bare integer is passed through unchanged as the instruction's own PV.
        /// </summary>
        private bool TryConvertPreset(string? preset, bool timerUnits, out int value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(preset))
            {
                Fail(CxMnemonicCodes.PresetNotANumber, "The preset is empty.");
                return false;
            }

            var raw = preset.Trim();
            double units;

            if (raw.Contains('#') && LadderValue.TryParseTime(raw, out var time))
            {
                if (!timerUnits)
                {
                    Fail(CxMnemonicCodes.PresetNotANumber,
                        $"Counter preset '{raw}' is a TIME literal; counters take a count value.");
                    return false;
                }

                var milliseconds = time.TotalMilliseconds;
                units = Math.Ceiling(milliseconds / 100.0);
                if (Math.Abs(milliseconds % 100.0) > double.Epsilon)
                {
                    Diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, CxMnemonicCodes.PresetRounded,
                        $"Preset '{raw}' was rounded up to {units.ToString(CultureInfo.InvariantCulture)} × 0.1 s (TIM resolution).",
                        _networkId, _elementId));
                }
            }
            else if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
            {
                units = integer;
            }
            else if (CxSymbolTableBuilder.IsCxIdentifier(raw))
            {
                Fail(CxMnemonicCodes.VariablePresetUnsupported,
                    $"Preset '{raw}' names a variable; this emitter writes constant presets only and the rung was omitted.");
                return false;
            }
            else
            {
                Fail(CxMnemonicCodes.PresetNotANumber,
                    $"Preset '{raw}' is neither a TIME literal (T#3s) nor an integer.");
                return false;
            }

            var max = _options.PresetForm == CxPresetForm.Decimal ? 65535 : 9999;
            if (units < 0 || units > max)
            {
                Fail(CxMnemonicCodes.PresetOutOfRange,
                    $"Preset '{raw}' resolves to {units.ToString(CultureInfo.InvariantCulture)} unit(s), outside 0–{max} for " +
                    $"the {_options.PresetForm} constant form.");
                return false;
            }

            value = (int)Math.Round(units);
            return true;
        }

        private void Fail(string code, string message)
        {
            _rungFailed = true;
            Diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, code, message, _networkId, _elementId));
        }
    }
}

/// <summary>What an operand position accepts.</summary>
public enum CxOperandRole
{
    /// <summary>A device address (<c>0.00</c>, <c>D100</c>, …).</summary>
    Address,
    /// <summary>A timer/counter number (<c>0</c> or <c>T0</c>).</summary>
    TcNumber,
    /// <summary>A constant (<c>#100</c>, <c>&amp;100</c>, <c>100</c>).</summary>
    Constant,
    /// <summary>Either an address or a constant.</summary>
    AddressOrConstant
}

/// <summary>Mnemonic + operand roles, shared by the emitter and the structural format checker.</summary>
public sealed record CxInstructionSpec(string Mnemonic, IReadOnlyList<CxOperandRole> Operands);
