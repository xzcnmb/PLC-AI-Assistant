using System.Globalization;
using System.Text;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks3;

/// <summary>
/// The MELSEC mnemonic subset this backend emits and reads. Every mnemonic here is a documented MELSEC basic
/// instruction NAME; the exact operand acceptance of a specific CPU is NOT verified offline (no GX Works3 on the
/// generating machine) and no step count is claimed anywhere.
/// </summary>
public static class GxWorks3Mnemonics
{
    public const string Load = "LD";
    public const string LoadInverse = "LDI";
    public const string LoadRising = "LDP";
    public const string LoadFalling = "LDF";
    public const string And = "AND";
    public const string AndInverse = "ANI";
    public const string AndRising = "ANDP";
    public const string AndFalling = "ANDF";
    public const string Or = "OR";
    public const string OrInverse = "ORI";
    public const string OrRising = "ORP";
    public const string OrFalling = "ORF";
    /// <summary>AND of the two preceding blocks.</summary>
    public const string AndBlock = "ANB";
    /// <summary>OR of the two preceding blocks.</summary>
    public const string OrBlock = "ORB";
    public const string Out = "OUT";
    public const string Set = "SET";
    public const string Reset = "RST";
    public const string Move = "MOV";
    public const string DoubleMove = "DMOV";
    public const string Add = "ADD";
    public const string Sub = "SUB";
    public const string Mul = "MUL";
    public const string Div = "DIV";
    public const string DoubleAdd = "DADD";
    public const string DoubleSub = "DSUB";
    public const string DoubleMul = "DMUL";
    public const string DoubleDiv = "DDIV";
    /// <summary>Program end marker.</summary>
    public const string End = "END";

    /// <summary>Comparison-contact suffixes (<c>LD=</c>, <c>AND&lt;&gt;</c>, …) in the IR operator vocabulary order.</summary>
    public static readonly IReadOnlyDictionary<string, string> ComparisonSuffix =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["EQ"] = "=",
            ["NE"] = "<>",
            ["GT"] = ">",
            ["GE"] = ">=",
            ["LT"] = "<",
            ["LE"] = "<="
        };

    private static readonly Dictionary<string, int> Operands = new(StringComparer.Ordinal)
    {
        [Load] = 1, [LoadInverse] = 1, [LoadRising] = 1, [LoadFalling] = 1,
        [And] = 1, [AndInverse] = 1, [AndRising] = 1, [AndFalling] = 1,
        [Or] = 1, [OrInverse] = 1, [OrRising] = 1, [OrFalling] = 1,
        [AndBlock] = 0, [OrBlock] = 0,
        [Out] = 1, [Set] = 1, [Reset] = 1,
        [Move] = 2, [DoubleMove] = 2,
        [Add] = 3, [Sub] = 3, [Mul] = 3, [Div] = 3,
        [DoubleAdd] = 3, [DoubleSub] = 3, [DoubleMul] = 3, [DoubleDiv] = 3,
        [End] = 0
    };

    static GxWorks3Mnemonics()
    {
        foreach (var suffix in ComparisonSuffix.Values)
        {
            Operands[Load + suffix] = 2;
            Operands[And + suffix] = 2;
            Operands[Or + suffix] = 2;
        }
        All = Operands.Keys.ToList();
    }

    /// <summary>Every mnemonic accepted by the reader (uppercase).</summary>
    public static IReadOnlyList<string> All { get; }

    public static bool IsKnown(string? mnemonic) => mnemonic is not null && Operands.ContainsKey(mnemonic);

    /// <summary>Expected operand count, or -1 for an unknown mnemonic.</summary>
    public static int OperandCount(string? mnemonic)
        => mnemonic is not null && Operands.TryGetValue(mnemonic, out var count) ? count : -1;

    /// <summary>True when the mnemonic starts a new operation block (its own <c>LD</c> group).</summary>
    public static bool IsBlockStart(string mnemonic)
        => mnemonic is Load or LoadInverse or LoadRising or LoadFalling
           || (mnemonic.StartsWith(Load, StringComparison.Ordinal) && mnemonic.Length > Load.Length);

    public static bool IsCoil(string mnemonic) => mnemonic is Out or Set or Reset;

    public static bool IsDataInstruction(string mnemonic)
        => mnemonic is Move or DoubleMove or Add or Sub or Mul or Div or DoubleAdd or DoubleSub or DoubleMul or DoubleDiv;

    public static bool IsComparisonContact(string mnemonic)
        => (mnemonic.StartsWith(Load, StringComparison.Ordinal) || mnemonic.StartsWith(And, StringComparison.Ordinal) || mnemonic.StartsWith(Or, StringComparison.Ordinal))
           && mnemonic.Length > 2
           && ComparisonSuffix.Values.Any(s => mnemonic.EndsWith(s, StringComparison.Ordinal));

    /// <summary>IR comparison operator of a comparison-contact mnemonic (<c>AND&gt;=</c> → <c>GE</c>).</summary>
    public static string? ComparisonOperatorOf(string mnemonic)
    {
        foreach (var pair in ComparisonSuffix)
        {
            if (mnemonic.EndsWith(pair.Value, StringComparison.Ordinal)) return pair.Key;
        }
        return null;
    }

    /// <summary>
    /// True when <paramref name="count"/> operands are acceptable. <c>OUT</c> is the only overloaded form modelled here:
    /// <c>OUT Y0</c> (coil) versus <c>OUT T0 K30</c> / <c>OUT C0 K3</c> (timer/counter with its preset).
    /// </summary>
    public static bool AcceptsOperandCount(string? mnemonic, int count)
    {
        if (mnemonic == Out) return count is 1 or 2;
        var expected = OperandCount(mnemonic);
        return expected >= 0 && expected == count;
    }
}

/// <summary>One emitted mnemonic line: mnemonic plus operands, nothing else (no fabricated step numbers).</summary>
public sealed record GxWorks3Instruction(string Mnemonic, IReadOnlyList<string> Operands)
{
    public string ToText()
        => Operands.Count == 0 ? Mnemonic : Mnemonic.PadRight(6) + " " + string.Join(" ", Operands);

    public override string ToString() => ToText();
}

/// <summary>
/// One rung of the instruction list. <see cref="Index"/> is a sequential rung number inside the generated file — it is
/// NOT a GX Works3 step/device number. <see cref="Synthesised"/> marks rungs this backend created from an IR element
/// (for example the reset rung of a counter) rather than from a terminal element of the IR.
/// </summary>
public sealed record GxWorks3Rung(
    int Index,
    string NetworkId,
    string? NetworkTitle,
    string TerminalElementId,
    string? TerminalVariable,
    bool Synthesised,
    IReadOnlyList<GxWorks3Instruction> Instructions);

public sealed record GxWorks3InstructionListResult(
    string Text,
    IReadOnlyList<GxWorks3Rung> Rungs,
    int NetworkCount,
    IReadOnlyList<LadderDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Writes a vendor-neutral <see cref="LadderProgram"/> as MELSEC mnemonic text (instruction list).
/// <para>
/// Honest scope — this is a REVIEW ARTIFACT, not a GX Works3 export:
/// </para>
/// <list type="bullet">
/// <item>No GX Works3 was available on the generating machine: the file was never imported, never compiled and never
/// downloaded. Nothing here is evidence of a valid ladder program for a real CPU.</item>
/// <item>Rung directives carry a sequential rung number only. MELSEC step counts are deliberately NOT emitted because a
/// step count depends on the CPU instruction set and could not be verified.</item>
/// <item>Condition graphs are lowered with the existing <see cref="LadderConditionGraph"/> reduction (no duplicated graph
/// logic): single-contact terms become <c>AND</c>/<c>OR</c> forms, multi-instruction terms become their own block
/// combined with <c>ANB</c>/<c>ORB</c>. A negated coil is lowered by De Morgan inversion of the condition (edge contacts
/// are not invertible and are rejected with an Error diagnostic).</item>
/// <item>Word instructions (<c>MOV</c>/<c>DMOV</c>/<c>ADD</c>/…) rely on the MELSEC rule that a data instruction executes
/// only while the operation result of the preceding contacts is TRUE; the IR "execute when In is TRUE" semantics therefore
/// survives without an explicit EN pin.</item>
/// <item>Elements with no single MELSEC mnemonic in this backend (TOF, TP, CTD, CTUD, FB calls, BOOL moves, MOD) are
/// reported with <c>BD-GXW3-010</c> and NOT emitted — never silently dropped and never guessed.</item>
/// </list>
/// </summary>
public sealed class GxWorks3InstructionListWriter
{
    public const string FileNameSuffix = ".il.txt";
    public const string ArtifactKind = "melsec-instruction-list";
    public const string CommentPrefix = ";";
    public const string RungDirective = ";@rung";
    public const string ProgramDirective = ";@program";

    private readonly GxWorks3BackendOptions _options;

    public GxWorks3InstructionListWriter(GxWorks3BackendOptions? options = null)
        => _options = options ?? new GxWorks3BackendOptions();

    public GxWorks3InstructionListResult Write(LadderProgram program, GxWorks3DeviceMap map)
    {
        if (program is null) throw new ArgumentNullException(nameof(program));
        if (map is null) throw new ArgumentNullException(nameof(map));

        var compiler = new Compiler(_options, map);
        var rungs = compiler.Compile(program);
        var text = Render(program, rungs);
        return new GxWorks3InstructionListResult(text, rungs, program.Networks.Count, compiler.Diagnostics);
    }

    /// <summary>Renders the final text. Deterministic: no timestamp, no machine name, LF only.</summary>
    public static string Render(LadderProgram program, IReadOnlyList<GxWorks3Rung> rungs)
    {
        var sb = new StringBuilder();
        sb.Append(CommentPrefix).Append(" PLCmcp - MITSUBISHI MELSEC instruction list (mnemonic text) - GENERATED OFFLINE\n");
        sb.Append(CommentPrefix).Append(" Not exported, not imported and not compiled by GX Works3; no device was ever written.\n");
        sb.Append(CommentPrefix).Append(" Honest status: 离线生成，未导入 GX Works3，未编译，未实机验证 (see the manifest for the declared evidence level).\n");
        sb.Append(CommentPrefix).Append(" Rung numbers are sequential rung ids, NOT GX Works3 step counts.\n");
        sb.Append(CommentPrefix).Append(" Elements without a MELSEC mnemonic in this backend are listed as BD-GXW3-010 diagnostics, never emitted.\n");
        sb.Append(ProgramDirective)
            .Append(" id=").Append(Sanitize(program.ProgramId))
            .Append(" schema=").Append(program.SchemaVersion)
            .Append(" networks=").Append(program.Networks.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" rungs=").Append(rungs.Count.ToString(CultureInfo.InvariantCulture))
            .Append('\n');

        foreach (var rung in rungs)
        {
            sb.Append(RungDirective)
                .Append(" index=").Append(rung.Index.ToString(CultureInfo.InvariantCulture))
                .Append(" network=").Append(Sanitize(rung.NetworkId))
                .Append(" terminal=").Append(Sanitize(rung.TerminalElementId));
            if (!string.IsNullOrWhiteSpace(rung.TerminalVariable)) sb.Append(" variable=").Append(Sanitize(rung.TerminalVariable!));
            if (rung.Synthesised) sb.Append(" synthesised=true");
            if (!string.IsNullOrWhiteSpace(rung.NetworkTitle)) sb.Append(" title=").Append(Sanitize(rung.NetworkTitle!));
            sb.Append('\n');

            foreach (var instruction in rung.Instructions) sb.Append(instruction.ToText()).Append('\n');
        }

        sb.Append(GxWorks3Mnemonics.End).Append('\n');
        return sb.ToString();
    }

    /// <summary>Directive values are single-line, have no spaces and no '=' so the reader can parse them unambiguously.</summary>
    internal static string Sanitize(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(char.IsWhiteSpace(ch) || ch == '=' || ch == ';' || char.IsControl(ch) ? '_' : ch);
        }
        var text = sb.ToString();
        return text.Length == 0 ? "_" : text;
    }

    private sealed class GxWorks3EmissionException : Exception
    {
        public GxWorks3EmissionException(LadderDiagnostic diagnostic) : base(diagnostic.Message)
            => Diagnostic = diagnostic;

        public LadderDiagnostic Diagnostic { get; }
    }

    private sealed class RungBuilder
    {
        public List<GxWorks3Instruction> Instructions { get; } = new();

        public List<(string Suffix, List<GxWorks3Instruction> Instructions)> Extra { get; } = new();
    }

    /// <summary>Per-file state of the lowering pass. Never shared between two <see cref="Write"/> calls.</summary>
    private sealed class Compiler
    {
        private readonly GxWorks3BackendOptions _options;
        private readonly GxWorks3DeviceMap _map;
        private string _networkId = string.Empty;

        public Compiler(GxWorks3BackendOptions options, GxWorks3DeviceMap map)
        {
            _options = options;
            _map = map;
        }

        public List<LadderDiagnostic> Diagnostics { get; } = new();

        public List<GxWorks3Rung> Compile(LadderProgram program)
        {
            var rungs = new List<GxWorks3Rung>();
            foreach (var network in program.Networks)
            {
                _networkId = network.Id;
                var reductions = LadderConditionGraph.ReduceAll(network);
                Diagnostics.AddRange(reductions.SelectMany(r => r.Reduction.Diagnostics));

                foreach (var (terminal, reduction) in reductions)
                {
                    var builder = new RungBuilder();
                    try
                    {
                        EmitTerminal(network, terminal, reduction.Condition, builder);
                    }
                    catch (GxWorks3EmissionException ex)
                    {
                        Diagnostics.Add(ex.Diagnostic);
                        continue;
                    }

                    if (builder.Instructions.Count > 0)
                    {
                        rungs.Add(new GxWorks3Rung(rungs.Count, network.Id, network.Title, terminal.Id, terminal.Variable, false, builder.Instructions));
                    }

                    foreach (var extra in builder.Extra)
                    {
                        if (extra.Instructions.Count == 0) continue;
                        rungs.Add(new GxWorks3Rung(rungs.Count, network.Id, network.Title, terminal.Id + "#" + extra.Suffix, null, true, extra.Instructions));
                        Diagnostics.Add(GxWorks3DiagnosticCodes.Info(
                            GxWorks3DiagnosticCodes.SynthesisedRung,
                            $"A rung was synthesised for element '{terminal.Id}' of network '{network.Id}' ({extra.Suffix}); it has no source element in the IR.",
                            network.Id, terminal.Id));
                    }
                }
            }
            return rungs;
        }

        // ---- terminals ---------------------------------------------------------------------------------------------

        private void EmitTerminal(LadderNetwork network, LadderElement element, LadderCondition condition, RungBuilder builder)
        {
            switch (element)
            {
                case OutputCoil coil:
                    EmitCondition(condition, builder.Instructions, element);
                    builder.Instructions.Add(Coil(GxWorks3Mnemonics.Out, coil.Variable, element));
                    return;
                case NegatedCoil negated:
                    EmitCondition(Negate(condition, element), builder.Instructions, element);
                    builder.Instructions.Add(Coil(GxWorks3Mnemonics.Out, negated.Variable, element));
                    return;
                case SetCoil set:
                    EmitCondition(condition, builder.Instructions, element);
                    builder.Instructions.Add(Coil(GxWorks3Mnemonics.Set, set.Variable, element));
                    return;
                case ResetCoil reset:
                    EmitCondition(condition, builder.Instructions, element);
                    builder.Instructions.Add(Coil(GxWorks3Mnemonics.Reset, reset.Variable, element));
                    return;
                case TimerOn timer:
                    EmitTimer(timer, condition, builder, element);
                    return;
                case CounterUp counter:
                    EmitCounter(counter, condition, builder, element);
                    return;
                case Move move:
                    EmitMove(move, condition, builder, element);
                    return;
                case Arithmetic arithmetic:
                    EmitArithmetic(arithmetic, condition, builder, element);
                    return;
                case VendorInstruction vendor:
                    EmitVendorInstruction(vendor, condition, builder, element);
                    return;
                case TimerOff:
                    throw Unmapped(element, "TOF has no single MELSEC mnemonic mapping in this offline backend (no off-delay timer instruction is modelled).");
                case TimerPulse:
                    throw Unmapped(element, "TP has no single MELSEC mnemonic mapping in this offline backend.");
                case CounterDown:
                    throw Unmapped(element, "CTD has no counter instruction modelled by this backend (only CTU maps onto OUT + RST).");
                case CounterUpDown:
                    throw Unmapped(element, "CTUD has no counter instruction modelled by this backend (QU/QD have no single device reference).");
                case FunctionBlockCall call:
                    throw Unmapped(element, $"Function block call '{call.BlockType}' has no MELSEC mnemonic mapping in this offline backend.");
                default:
                    throw Unmapped(element, $"Element kind '{LadderIrSchema.KindOf(element)}' has no MELSEC mnemonic mapping in this offline backend.");
            }
        }

        private void EmitTimer(TimerOn timer, LadderCondition condition, RungBuilder builder, LadderElement element)
        {
            EmitCondition(condition, builder.Instructions, element);
            var device = InstanceDevice(timer.Instance, GxWorks3DeviceClass.T, element, "timer");
            var preset = TimerPreset(timer.Preset, element, timer.Instance);
            builder.Instructions.Add(new GxWorks3Instruction(GxWorks3Mnemonics.Out, [device.Text, preset]));
        }

        private void EmitCounter(CounterUp counter, LadderCondition condition, RungBuilder builder, LadderElement element)
        {
            EmitCondition(condition, builder.Instructions, element);
            var device = InstanceDevice(counter.Instance, GxWorks3DeviceClass.C, element, "counter");
            var preset = CountPreset(counter.Preset, element, counter.Instance);
            builder.Instructions.Add(new GxWorks3Instruction(GxWorks3Mnemonics.Out, [device.Text, preset]));

            if (string.IsNullOrWhiteSpace(counter.Reset)) return;
            var resetRung = new List<GxWorks3Instruction>
            {
                new(GxWorks3Mnemonics.Load, [BitOperand(counter.Reset, element, "counter reset")]),
                new(GxWorks3Mnemonics.Reset, [device.Text])
            };
            builder.Extra.Add(("reset", resetRung));
        }

        private void EmitMove(Move move, LadderCondition condition, RungBuilder builder, LadderElement element)
        {
            if (!_map.TryGetBinding(move.Target, out var target) || !target.HasDevice)
            {
                throw Unmapped(element, $"Move target '{move.Target}' has no MELSEC device assignment; the move was not emitted.");
            }
            if (target.WordLength <= 0 || !target.Device!.Value.HasWordValue)
            {
                throw Unmapped(element, $"Move target '{move.Target}' is a bit value; a BOOL move (write on TRUE, hold on FALSE) has no single MELSEC mnemonic in this backend and was not emitted.");
            }

            EmitCondition(condition, builder.Instructions, element);
            var mnemonic = target.WordLength > 1 ? GxWorks3Mnemonics.DoubleMove : GxWorks3Mnemonics.Move;
            builder.Instructions.Add(new GxWorks3Instruction(mnemonic, [WordOperand(move.Source, element, "move source"), target.Device!.Value.Text]));
        }

        private void EmitArithmetic(Arithmetic arithmetic, LadderCondition condition, RungBuilder builder, LadderElement element)
        {
            if (arithmetic.Operator is not ("ADD" or "SUB" or "MUL" or "DIV"))
            {
                throw Unmapped(element, $"Arithmetic operator '{arithmetic.Operator}' has no MELSEC mnemonic in this offline backend (MOD is not modelled).");
            }
            if (!_map.TryGetBinding(arithmetic.Target, out var target) || !target.HasDevice || !target.Device!.Value.HasWordValue)
            {
                throw Unmapped(element, $"Arithmetic target '{arithmetic.Target}' is not a word device; the operation was not emitted.");
            }

            EmitCondition(condition, builder.Instructions, element);
            var doubleWord = target.WordLength > 1;
            var mnemonic = (doubleWord ? "D" : string.Empty) + arithmetic.Operator;
            builder.Instructions.Add(new GxWorks3Instruction(mnemonic,
            [
                WordOperand(arithmetic.OperandA, element, "operand A"),
                WordOperand(arithmetic.OperandB, element, "operand B"),
                target.Device!.Value.Text
            ]));
        }

        private void EmitVendorInstruction(VendorInstruction vendor, LadderCondition condition, RungBuilder builder, LadderElement element)
        {
            if (!string.Equals(vendor.Vendor, "Mitsubishi", StringComparison.OrdinalIgnoreCase))
            {
                throw new GxWorks3EmissionException(GxWorks3DiagnosticCodes.Error(
                    GxWorks3DiagnosticCodes.ForeignVendorInstruction,
                    $"VendorInstruction '{vendor.InstructionCode}' targets vendor '{vendor.Vendor}', not Mitsubishi; it was rejected.",
                    _networkId, element.Id));
            }
            if (string.IsNullOrWhiteSpace(vendor.InstructionCode))
            {
                throw Unmapped(element, "VendorInstruction has no instruction code and was not emitted.");
            }

            EmitCondition(condition, builder.Instructions, element);
            builder.Instructions.Add(new GxWorks3Instruction(vendor.InstructionCode.Trim().ToUpperInvariant(), vendor.Operands.ToList()));
            Diagnostics.Add(GxWorks3DiagnosticCodes.Info(
                GxWorks3DiagnosticCodes.VendorInstructionPassedThrough,
                $"VendorInstruction '{vendor.InstructionCode}' was emitted verbatim; its existence and operand form were NOT validated against GX Works3.",
                _networkId, element.Id));
        }

        // ---- condition lowering ------------------------------------------------------------------------------------

        private void EmitCondition(LadderCondition condition, List<GxWorks3Instruction> into, LadderElement element)
        {
            switch (condition)
            {
                case ContactCondition contact:
                    into.Add(Contact(GxWorks3Mnemonics.Load, contact, element));
                    return;
                case CompareCondition comparison:
                    into.Add(Comparison(GxWorks3Mnemonics.Load, comparison, element));
                    return;
                case ConstCondition constant:
                    into.Add(AlwaysOn(constant, element));
                    return;
                case NotCondition not:
                    EmitCondition(Negate(not.Inner, element), into, element);
                    return;
                case AndCondition and:
                    EmitAnd(and, into, element);
                    return;
                case OrCondition or:
                    EmitOr(or, into, element);
                    return;
                default:
                    throw Unmapped(element, $"Condition kind '{condition.GetType().Name}' cannot be lowered to MELSEC mnemonics.");
            }
        }

        private void EmitAnd(AndCondition and, List<GxWorks3Instruction> into, LadderElement element)
        {
            EmitCondition(and.Terms[0], into, element);
            for (var i = 1; i < and.Terms.Count; i++)
            {
                var term = and.Terms[i];
                if (TryInline(term, underAnd: true, element, out var inline))
                {
                    into.Add(inline);
                    continue;
                }
                EmitCondition(term, into, element);
                into.Add(new GxWorks3Instruction(GxWorks3Mnemonics.AndBlock, []));
            }
        }

        private void EmitOr(OrCondition or, List<GxWorks3Instruction> into, LadderElement element)
        {
            EmitCondition(or.Alternatives[0], into, element);
            for (var i = 1; i < or.Alternatives.Count; i++)
            {
                var alternative = or.Alternatives[i];
                if (TryInline(alternative, underAnd: false, element, out var inline))
                {
                    into.Add(inline);
                    continue;
                }
                EmitCondition(alternative, into, element);
                into.Add(new GxWorks3Instruction(GxWorks3Mnemonics.OrBlock, []));
            }
        }

        /// <summary>True when the condition is one mnemonic that can be written as an <c>AND…</c>/<c>OR…</c> continuation.</summary>
        private bool TryInline(LadderCondition condition, bool underAnd, LadderElement element, out GxWorks3Instruction instruction)
        {
            switch (condition)
            {
                case ContactCondition contact:
                    instruction = Contact(ContactMnemonic(contact.Form, underAnd), contact, element);
                    return true;
                case CompareCondition comparison:
                    instruction = Comparison(underAnd ? GxWorks3Mnemonics.And : GxWorks3Mnemonics.Or, comparison, element);
                    return true;
                default:
                    instruction = null!;
                    return false;
            }
        }

        private static string ContactMnemonic(ContactForm form, bool underAnd) => form switch
        {
            ContactForm.NormallyOpen => underAnd ? GxWorks3Mnemonics.And : GxWorks3Mnemonics.Or,
            ContactForm.NormallyClosed => underAnd ? GxWorks3Mnemonics.AndInverse : GxWorks3Mnemonics.OrInverse,
            ContactForm.RisingEdge => underAnd ? GxWorks3Mnemonics.AndRising : GxWorks3Mnemonics.OrRising,
            ContactForm.FallingEdge => underAnd ? GxWorks3Mnemonics.AndFalling : GxWorks3Mnemonics.OrFalling,
            _ => underAnd ? GxWorks3Mnemonics.And : GxWorks3Mnemonics.Or
        };

        private GxWorks3Instruction Contact(string mnemonic, ContactCondition contact, LadderElement element)
            => new(mnemonic, [BitOperand(contact.Variable, element, "contact")]);

        private GxWorks3Instruction Comparison(string prefix, CompareCondition comparison, LadderElement element)
        {
            if (!GxWorks3Mnemonics.ComparisonSuffix.TryGetValue(comparison.Operator, out var suffix))
            {
                throw Unmapped(element, $"Comparison operator '{comparison.Operator}' is not one of EQ/NE/GT/GE/LT/LE and cannot be lowered to a MELSEC comparison contact.");
            }
            return new GxWorks3Instruction(prefix + suffix,
            [
                CompareOperand(comparison.OperandA, element),
                CompareOperand(comparison.OperandB, element)
            ]);
        }

        private GxWorks3Instruction AlwaysOn(ConstCondition constant, LadderElement element)
        {
            Diagnostics.Add(GxWorks3DiagnosticCodes.Info(
                GxWorks3DiagnosticCodes.AlwaysOnDeviceUsed,
                $"An unconditional (constant {(constant.Value ? "TRUE" : "FALSE")}) condition was emitted through the always-ON device '{_options.AlwaysOnDevice}'. Its availability on the target CPU is NOT verified offline.",
                _networkId, element.Id));
            return new GxWorks3Instruction(constant.Value ? GxWorks3Mnemonics.Load : GxWorks3Mnemonics.LoadInverse, [_options.AlwaysOnDevice]);
        }

        /// <summary>De Morgan inversion, used to lower a negated coil (there is no "inverted OUT" mnemonic modelled here).</summary>
        private LadderCondition Negate(LadderCondition condition, LadderElement element)
        {
            switch (condition)
            {
                case ContactCondition contact:
                    return contact.Form switch
                    {
                        ContactForm.NormallyOpen => new ContactCondition(contact.Variable, ContactForm.NormallyClosed),
                        ContactForm.NormallyClosed => new ContactCondition(contact.Variable, ContactForm.NormallyOpen),
                        _ => throw new GxWorks3EmissionException(GxWorks3DiagnosticCodes.Error(
                            GxWorks3DiagnosticCodes.UninvertibleCondition,
                            $"Element '{element.Id}': a negated coil over an edge contact ('{contact.Variable}') cannot be expressed by contact inversion; nothing was emitted for this rung.",
                            _networkId, element.Id))
                    };
                case CompareCondition comparison:
                    return new CompareCondition(NegateOperator(comparison.Operator, element), comparison.OperandA, comparison.OperandB);
                case ConstCondition constant:
                    return new ConstCondition(!constant.Value);
                case NotCondition not:
                    return not.Inner;
                case AndCondition and:
                    return LadderConditionSimplify.Or(and.Terms.Select(t => Negate(t, element)).ToList());
                case OrCondition or:
                    return LadderConditionSimplify.AndAll(or.Alternatives.Select(a => Negate(a, element)).ToList());
                default:
                    throw Unmapped(element, $"Condition kind '{condition.GetType().Name}' cannot be inverted.");
            }
        }

        private string NegateOperator(string op, LadderElement element) => op switch
        {
            "EQ" => "NE",
            "NE" => "EQ",
            "GT" => "LE",
            "GE" => "LT",
            "LT" => "GE",
            "LE" => "GT",
            _ => throw Unmapped(element, $"Comparison operator '{op}' cannot be inverted.")
        };

        // ---- operands ----------------------------------------------------------------------------------------------

        private string BitOperand(string? reference, LadderElement element, string role)
        {
            if (_map.TryResolveBit(reference, out var device, out var error)) return device.Text;
            throw Unmapped(element, $"{role} '{reference}' could not be resolved to a MELSEC bit device: {error}");
        }

        private string WordOperand(string? reference, LadderElement element, string role)
        {
            if (TryFormatConstant(reference, out var constant)) return constant;
            if (_map.TryResolveWord(reference, out var device, out var error)) return device.Text;
            if (TryFormatConstantVariable(reference, out var fromVariable)) return fromVariable;
            throw Unmapped(element, $"{role} '{reference}' is neither a numeric constant nor a MELSEC word device: {error}");
        }

        private string CompareOperand(string? reference, LadderElement element)
        {
            if (TryFormatConstant(reference, out var constant)) return constant;
            if (_map.TryResolveWord(reference, out var word, out _)) return word.Text;
            if (_map.TryResolveBit(reference, out var bit, out _)) return bit.Text;
            if (TryFormatConstantVariable(reference, out var fromVariable)) return fromVariable;
            throw Unmapped(element, $"Comparison operand '{reference}' could not be resolved to a MELSEC device or a numeric constant.");
        }

        /// <summary>A CONSTANT variable owns no device; its declared initial value becomes the K/H/E operand.</summary>
        private bool TryFormatConstantVariable(string? reference, out string operand)
        {
            operand = string.Empty;
            return _map.TryResolveConstantLiteral(reference, out var literal)
                   && GxWorks3OperandFormat.TryFormatConstant(literal, out operand);
        }

        private GxWorks3Device InstanceDevice(string instance, GxWorks3DeviceClass expected, LadderElement element, string role)
        {
            if (!_map.TryGetBinding(instance, out var binding) || !binding.HasDevice)
            {
                throw Unmapped(element, $"{role} instance '{instance}' has no MELSEC device assignment; the instruction was not emitted.");
            }
            var device = binding.Device!.Value;
            if (device.DeviceClass != expected)
            {
                throw Unmapped(element, $"{role} instance '{instance}' maps to '{device.Text}', which is not a {expected} device; the instruction was not emitted.");
            }
            return device;
        }

        /// <summary>Timer preset: a TIME literal becomes K in units of <see cref="GxWorks3BackendOptions.TimerBaseMs"/>; a word device preset is passed through.</summary>
        private string TimerPreset(string? preset, LadderElement element, string instance)
        {
            if (LadderValue.TryParseTime(preset, out var time))
            {
                var ticks = (long)Math.Round(time.TotalMilliseconds / Math.Max(1, _options.TimerBaseMs));
                if (ticks < 0)
                {
                    throw Unmapped(element, $"Timer '{instance}' preset '{preset}' is negative and was not emitted.");
                }
                return "K" + ticks.ToString(CultureInfo.InvariantCulture);
            }
            if (_map.TryResolveWord(preset, out var device, out _)) return device.Text;
            throw new GxWorks3EmissionException(GxWorks3DiagnosticCodes.Warning(
                GxWorks3DiagnosticCodes.UnresolvedPreset,
                $"Timer '{instance}' preset '{preset}' is neither a TIME literal nor a word device; the timer instruction was not emitted.",
                _networkId, element.Id));
        }

        private string CountPreset(string? preset, LadderElement element, string instance)
        {
            if (TryFormatConstant(preset, out var constant)) return constant;
            if (_map.TryResolveWord(preset, out var device, out _)) return device.Text;
            throw new GxWorks3EmissionException(GxWorks3DiagnosticCodes.Warning(
                GxWorks3DiagnosticCodes.UnresolvedPreset,
                $"Counter '{instance}' preset '{preset}' is neither a numeric constant nor a word device; the counter instruction was not emitted.",
                _networkId, element.Id));
        }

        private static bool TryFormatConstant(string? text, out string operand)
            => GxWorks3OperandFormat.TryFormatConstant(text, out operand);

        private GxWorks3EmissionException Unmapped(LadderElement element, string message)
            => new(GxWorks3DiagnosticCodes.Warning(
                GxWorks3DiagnosticCodes.UnmappedElement,
                $"Element '{element.Id}' ({LadderIrSchema.KindOf(element)}): {message}",
                _networkId, element.Id));

        private GxWorks3Instruction Coil(string mnemonic, string? variable, LadderElement element)
            => new(mnemonic, [BitOperand(variable, element, "coil")]);
    }
}

/// <summary>
/// Operand text of MELSEC instructions: decimal constants (<c>K</c>), hexadecimal constants (<c>H</c>) and single-precision
/// real constants (<c>E</c>). Text and TIME literals are rejected in data operands because no encoding is modelled.
/// </summary>
public static class GxWorks3OperandFormat
{
    /// <summary>Formats a literal as a MELSEC constant. Device names and non-numeric text return false.</summary>
    public static bool TryFormatConstant(string? text, out string operand)
    {
        operand = string.Empty;
        var value = (text ?? string.Empty).Trim();
        if (value.Length == 0) return false;

        if (value.StartsWith("16#", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(value[3..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex)) return false;
            operand = "H" + hex.ToString("X", CultureInfo.InvariantCulture);
            return true;
        }
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
        {
            operand = "K" + integer.ToString(CultureInfo.InvariantCulture);
            return true;
        }
        if (value.IndexOfAny(['.', 'e', 'E']) >= 0
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var real))
        {
            operand = "E" + real.ToString("0.0###############", CultureInfo.InvariantCulture);
            return true;
        }
        return false;
    }
}
