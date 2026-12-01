using System.Text.RegularExpressions;
using System.Xml.Linq;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Plcopen;

/// <summary>
/// Vendor flavour of the PLCopen XML header. Metadata only (<c>fileHeader</c>); the document body is the same
/// TC6_0201 for every profile. CODESYS and TwinCAT share the CODESYS 3 import engine; Sysmac Studio imports TC6_0201 too.
/// </summary>
public enum PlcopenProfile { Codesys, Sysmac }

/// <summary>
/// Options of <see cref="PlcopenLdWriter.Write"/>. Defaults produce a single-program project that CODESYS V3 imports
/// from a standalone PLCopen XML file. Override <see cref="CreationDateTime"/> to make hashes reproducible.
/// </summary>
public sealed record PlcopenWriteOptions
{
    public PlcopenProfile Profile { get; init; } = PlcopenProfile.Codesys;

    /// <summary>Name of the generated program POU (IEC identifier).</summary>
    public string PouName { get; init; } = "Main";
    public string ConfigurationName { get; init; } = "Config0";
    public string ResourceName { get; init; } = "Res0";
    public string TaskName { get; init; } = "MainTask";
    /// <summary>IEC 61131-3 time literal (TC6_0201 form, e.g. <c>T#20ms</c>). The TC6_0200 xs:duration form (<c>PT0.02S</c>) is NOT used.</summary>
    public string TaskInterval { get; init; } = "T#20ms";
    public int TaskPriority { get; init; } = 0;
    /// <summary><c>contentHeader/@name</c>. Defaults to the program id.</summary>
    public string? ProjectName { get; init; }
    public DateTime CreationDateTime { get; init; } = DateTime.UtcNow;

    /// <summary>Simple grid layout. The importing IDE normally re-routes wires; coordinates only need to be sane.</summary>
    public int ColumnWidth { get; init; } = 80;
    public int RowHeight { get; init; } = 40;
    public int MarginX { get; init; } = 40;
    public int MarginY { get; init; } = 40;
    public bool Indent { get; init; } = true;
    /// <summary>Prefix of the BOOL flags synthesised for <see cref="Compare"/> elements (see class remarks).</summary>
    public string SyntheticComparePrefix { get; init; } = "PLCmcp_Cmp_";
}

/// <summary>Result of one <see cref="PlcopenLdWriter.Write"/> call. <see cref="Xml"/> is UTF-8 text with LF line endings.</summary>
public sealed record PlcopenWriteResult(
    string Xml,
    string Sha256,
    IReadOnlyList<LadderDiagnostic> Diagnostics,
    IReadOnlyList<VariableDefinition> InterfaceVariables)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
    public XDocument LoadXml() => XDocument.Parse(Xml, LoadOptions.None);
}

/// <summary>
/// Writes a vendor-neutral <see cref="LadderProgram"/> as a PLCopen XML (TC6_0201) LD document. Offline only: it never
/// launches an IDE, and nothing here claims the file was imported or compiled (see <see cref="VerificationEvidence"/>).
/// <para>
/// <b>Evidence base</b> (files read from real tools, stored under the research folder): a TwinCAT-layout LD body with
/// TON/CTU/contacts/coils, and a Beremiz (tc6_0201) export. Rules locked by that evidence:
/// </para>
/// <list type="bullet">
/// <item>Namespace <c>http://www.plcopen.org/xml/tc6_0201</c>; POUs live under <c>types/pous</c>; the xhtml namespace is
/// declared on the root and <c>&lt;xhtml:p&gt;</c> carries documentation/comment text.</item>
/// <item>Child order of contact/coil: <c>position, connectionPointIn, connectionPointOut, variable</c>; the variable
/// name is the TEXT of <c>&lt;variable&gt;</c>.</item>
/// <item>Default attributes are omitted; only non-defaults are written (<c>negated="true"</c>, <c>edge="rising|falling"</c>,
/// <c>storage="set|reset"</c>).</item>
/// <item>Connections are UNILATERAL like the real exports: the target's <c>connectionPointIn</c> lists its sources;
/// every <c>connectionPointOut</c> is empty. Joins (several sources → one In) are several <c>connection</c> children
/// = implicit OR.</item>
/// <item>Block child order: <c>position, inputVariables, inOutVariables, outputVariables</c>; a block input pin fed by an
/// expression is a <c>connection</c> pointing at a standalone <c>inVariable</c> element (TwinCAT export form).</item>
/// <item>The LD body is a FLAT list — networks are only visual groups (their comment boxes and Y offsets). Therefore
/// localIds are unique across the WHOLE POU: <c>0</c> = the shared left power rail, <c>2147483647</c> = the shared right
/// power rail appended at the end. All IR networks share those two rails (rails are always-TRUE source/sink, so this is
/// electrically identical to per-network rails). Whether the importing IDE reconstructs separate networks is NOT
/// verified offline — connectivity, which drives compilation, is.</item>
/// <item>Blocks have NO EN pin for timers/counters: the IR In port drives the natural BOOL input (<c>TON.IN</c>,
/// <c>CTU.CU</c>, <c>CTD.CD</c>, <c>CTUD.CU</c>); other inputs are <c>inVariable</c> expressions (<c>PT</c>, <c>PV</c>,
/// <c>RESET</c>, <c>LOAD</c>, <c>CD</c>); outputs are plain pins (Q+ET / Q+CV / QU+QD+CV) read via composite variables.</item>
/// <item>Blocks the IR defines as "execute when In is TRUE" (<see cref="Move"/>, <see cref="Arithmetic"/>,
/// <see cref="FunctionBlockCall"/>) get an explicit EN/ENO pair so the "when In" semantics survives; results go through
/// <c>outVariable</c> pins (MOVE IN/OUT, arithmetic IN1/IN2/OUT). <see cref="FunctionBlockCall"/> arguments are emitted
/// as inputs; outputs of the FB are read in later rungs via <c>{Instance}.{member}</c> composite variables.</item>
/// <item><see cref="Compare"/> has no PLCopen LD element. It is emitted exactly as <c>Out := In AND (A op B)</c>: a
/// comparison block (typeName EQ/NE/GT/GE/LT/LE) writing a synthesised BOOL flag (<c>PLCmcp_Cmp_*</c>, added to the
/// interface) plus a contact on that flag in the power flow. Readers must reverse this pattern.</item>
/// <item><see cref="VendorInstruction"/> has no PLCopen representation and is rejected with an Error diagnostic, never
/// dropped silently.</item>
/// <item>Timer/counter instances missing from the variable table are synthesised for standard FB types (TON, TOF, TP,
/// CTU, CTD, CTUD, RS, SR, R_TRIG, F_TRIG, SEMA, CTR); instances of unknown FB types are reported as warnings.</item>
/// </list>
/// Diagnostic codes: <c>BD-PLCOPEN-001</c> element without PLCopen representation (error), <c>-002</c> contact/coil
/// without variable (error), <c>-003</c> connection not a valid power-flow edge (warning), <c>-004</c> unknown comparison
/// operator (warning), <c>-005</c> synthetic flag introduced for Compare (info), <c>-006</c> IR rail synthesised (info),
/// <c>-007</c> IR schema version mismatch (warning), <c>-008</c> instance variable synthesised (info), <c>-009</c>
/// instance of a non-standard FB type not declared (warning).
/// </summary>
public sealed class PlcopenLdWriter
{
    public const string TargetNamespace = "http://www.plcopen.org/xml/tc6_0201";
    public const string XhtmlNamespace = "http://www.w3.org/1999/xhtml";
    public const string DefaultFileName = "PLCmcpExport.xml";
    public const string ArtifactKind = "plcopen-xml";
    public const string DiagnosticPrefix = "BD-PLCOPEN-";

    /// <summary>TwinCAT/CODESYS use localId 0 for the (single, shared) left power rail of the LD body.</summary>
    public const long LeftRailLocalId = 0;
    /// <summary>TwinCAT/CODESYS use this sentinel id for the (single, shared) right power rail, appended at the end.</summary>
    public const long RightRailLocalId = 2147483647;

    private static readonly XNamespace Ns = XNamespace.Get(TargetNamespace);
    private static readonly XNamespace Xh = XNamespace.Get(XhtmlNamespace);

    private static readonly HashSet<string> ElementaryTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "BOOL", "BYTE", "WORD", "DWORD", "LWORD", "SINT", "INT", "DINT", "LINT", "USINT", "UINT", "UDINT", "ULINT",
        "REAL", "LREAL", "TIME", "DATE", "TIME_OF_DAY", "DATE_AND_TIME", "STRING", "WSTRING"
    };

    private static readonly Regex StringSized = new(@"^(STRING|WSTRING)\s*\[\s*(\d+)\s*\]$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex IdentifierChars = new(@"[^A-Za-z0-9_]", RegexOptions.Compiled);

    public PlcopenWriteResult Write(
        LadderProgram program,
        IReadOnlyList<VariableDefinition>? variables = null,
        PlcopenWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        options ??= new PlcopenWriteOptions();

        var diagnostics = new List<LadderDiagnostic>();
        var interfaceVariables = new List<VariableDefinition>(variables ?? []);

        if (!string.Equals(program.SchemaVersion, LadderIrSchema.Version, StringComparison.Ordinal))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, DiagnosticPrefix + "007",
                $"IR schema version '{program.SchemaVersion}' differs from '{LadderIrSchema.Version}' the writer was built against; emitted anyway."));

        var syntheticNames = new HashSet<string>(StringComparer.Ordinal);
        var builder = new BodyBuilder(options, interfaceVariables, syntheticNames, diagnostics);
        var body = builder.Build(program);

        var timestamp = options.CreationDateTime.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var (company, product, version) = options.Profile switch
        {
            PlcopenProfile.Sysmac => ("Omron", "Sysmac Studio", "1.x"),
            _ => ("CODESYS", "CODESYS", "3.5")
        };

        var pouInstance = new XElement(Ns + "pouInstance",
            new XAttribute("name", options.PouName + "_Instance"),
            new XAttribute("typeName", options.PouName));
        var task = new XElement(Ns + "task",
            new XAttribute("name", options.TaskName),
            new XAttribute("interval", options.TaskInterval),
            new XAttribute("priority", options.TaskPriority),
            pouInstance);
        var resource = new XElement(Ns + "resource", new XAttribute("name", options.ResourceName), task);
        var configuration = new XElement(Ns + "configuration", new XAttribute("name", options.ConfigurationName), resource);
        var configurations = new XElement(Ns + "configurations", configuration);
        var instances = new XElement(Ns + "instances", configurations);

        var pou = new XElement(Ns + "pou",
            new XAttribute("name", options.PouName),
            new XAttribute("pouType", "program"),
            BuildInterface(interfaceVariables),
            new XElement(Ns + "body", new XElement(Ns + "LD", body)));
        var pous = new XElement(Ns + "pous", pou);
        var types = new XElement(Ns + "types", new XElement(Ns + "dataTypes"), pous);

        var coordinateInfo = new XElement(Ns + "coordinateInfo", Scaling("fbd"), Scaling("ld"), Scaling("sfc"));
        var contentHeader = new XElement(Ns + "contentHeader",
            new XAttribute("name", options.ProjectName ?? program.ProgramId),
            new XAttribute("modificationDateTime", timestamp),
            coordinateInfo);
        var fileHeader = new XElement(Ns + "fileHeader",
            new XAttribute("companyName", company),
            new XAttribute("productName", product),
            new XAttribute("productVersion", version),
            new XAttribute("creationDateTime", timestamp));

        var project = new XElement(Ns + "project",
            new XAttribute(XNamespace.Xmlns + "xhtml", XhtmlNamespace),
            fileHeader, contentHeader, types, instances);

        var doc = new XDocument(project);
        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"
                  + doc.ToString(options.Indent ? SaveOptions.None : SaveOptions.DisableFormatting);
        xml = LadderArtifactWriter.NormalizeLineEndings(xml);

        return new PlcopenWriteResult(xml, LadderArtifactWriter.Sha256Hex(xml), diagnostics, interfaceVariables);
    }

    /// <summary>Writes <see cref="Write"/> output with the shared UTF-8-no-BOM/LF writer so every backend produces traceable artifacts.</summary>
    public ArtifactResult WriteFile(
        LadderProgram program,
        IReadOnlyList<VariableDefinition>? variables,
        string outputDirectory,
        string? relativePath = null,
        PlcopenWriteOptions? options = null)
    {
        var result = Write(program, variables, options);
        return LadderArtifactWriter.WriteUtf8(outputDirectory, relativePath ?? DefaultFileName, result.Xml, ArtifactKind);
    }

    // ---- interface -----------------------------------------------------------------------------------------------

    private static XElement Scaling(string language) =>
        new(Ns + language, new XElement(Ns + "scaling", new XAttribute("x", 1), new XAttribute("y", 1)));

    /// <summary>Interface child order follows TC6: returnType?, inputVars, inOutVars, outputVars, localVars, tempVars, …</summary>
    private static XElement BuildInterface(IReadOnlyList<VariableDefinition> variables)
    {
        var interfaceElement = new XElement(Ns + "interface");
        AddGroup("inputVars", variables.Where(v => v.Kind == VariableKind.Input));
        AddGroup("outputVars", variables.Where(v => v.Kind == VariableKind.Output));
        AddGroup("localVars", variables.Where(v => v.Kind is VariableKind.Internal or VariableKind.Instance));
        AddGroup("localVars", variables.Where(v => v.Kind == VariableKind.Constant), constant: true);
        return interfaceElement;

        void AddGroup(string name, IEnumerable<VariableDefinition> members, bool constant = false)
        {
            var group = new XElement(Ns + name);
            if (constant) group.Add(new XAttribute("constant", "true"));
            foreach (var variable in members) group.Add(BuildVariable(variable));
            if (!group.HasElements) return;
            interfaceElement.Add(group);
        }
    }

    /// <summary>Child order: type, initialValue?, documentation?. Address hints are not part of PLCopen and are skipped.</summary>
    private static XElement BuildVariable(VariableDefinition variable)
    {
        var element = new XElement(Ns + "variable", new XAttribute("name", variable.Name), BuildType(variable.DataType));
        if (!string.IsNullOrWhiteSpace(variable.InitialValue))
            element.Add(new XElement(Ns + "initialValue", new XElement(Ns + "simpleValue", new XAttribute("value", variable.InitialValue))));
        if (!string.IsNullOrWhiteSpace(variable.Comment))
            element.Add(new XElement(Ns + "documentation", new XElement(Xh + "p", variable.Comment)));
        return element;
    }

    /// <summary>IEC 61131-3 name → <c>&lt;BOOL/&gt;</c>, <c>&lt;string length="n"/&gt;</c>, otherwise <c>&lt;derived name="X"/&gt;</c>.</summary>
    public static XElement BuildType(string dataType)
    {
        var text = dataType.Trim();
        var sized = StringSized.Match(text);
        if (sized.Success)
            return new XElement(Ns + sized.Groups[1].Value.ToLowerInvariant(), new XAttribute("length", sized.Groups[2].Value));
        if (text.Equals("TOD", StringComparison.OrdinalIgnoreCase)) text = "TIME_OF_DAY";
        if (text.Equals("DT", StringComparison.OrdinalIgnoreCase)) text = "DATE_AND_TIME";
        if (text.Equals("BIT", StringComparison.OrdinalIgnoreCase)) text = "BOOL";
        if (ElementaryTypes.Contains(text)) return new XElement(Ns + text.ToUpperInvariant());
        return new XElement(Ns + "derived", new XAttribute("name", text));
    }

    // ---- helpers -------------------------------------------------------------------------------------------------

    private static string? JoinNonEmpty(string separator, params string?[] parts)
    {
        var present = parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()).ToList();
        return present.Count == 0 ? null : string.Join(separator, present);
    }

    private static string Sanitize(string text)
    {
        var clean = IdentifierChars.Replace(text, "_");
        return clean.Length == 0 || char.IsDigit(clean[0]) ? "_" + clean : clean;
    }

    /// <summary>
    /// Builds the flat LD body of the whole POU. Keeps ONE shared left power rail (localId 0, like the reference
    /// TwinCAT-layout body) and ONE right power rail (localId 2147483647, appended last), guarantees POU-unique
    /// localIds, and places networks top-down separated by their comment boxes.
    /// </summary>
    private sealed class BodyBuilder
    {
        private readonly PlcopenWriteOptions _o;
        private readonly List<VariableDefinition> _vars;
        private readonly HashSet<string> _synthetic;
        private readonly List<LadderDiagnostic> _diag;
        private readonly List<XElement> _result = new();
        private long _nextId = 1;
        private int _cursorY;
        private int _maxDepth;

        // Per-network state.
        private LadderNetwork _net = null!;
        private List<LadderElement> _elements = new();
        private readonly HashSet<string> _rejected = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _ids = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (int X, int Y)> _pos = new(StringComparer.Ordinal);
        private List<LadderConnection> _edges = new();
        private ILookup<string, LadderConnection> _inbound = null!;
        private int _rungTop;
        private int _rowsUsed;
        private int _auxY;

        public BodyBuilder(PlcopenWriteOptions options, List<VariableDefinition> variables, HashSet<string> synthetic, List<LadderDiagnostic> diagnostics)
        {
            _o = options;
            _vars = variables;
            _synthetic = synthetic;
            _diag = diagnostics;
        }

        public List<XElement> Build(LadderProgram program)
        {
            _result.Add(new XElement(Ns + "leftPowerRail",
                new XAttribute("localId", LeftRailLocalId),
                Position(_o.MarginX, _o.MarginY),
                new XElement(Ns + "connectionPointOut")));
            foreach (var network in program.Networks) Append(network);
            _result.Add(new XElement(Ns + "rightPowerRail",
                new XAttribute("localId", RightRailLocalId),
                Position(_o.MarginX + (_maxDepth + 1) * _o.ColumnWidth, _o.MarginY),
                new XElement(Ns + "connectionPointIn")));
            return _result.OrderBy(e => (long)e.Attribute("localId")!).ToList();
        }

        private void Append(LadderNetwork network)
        {
            _net = network;
            _rejected.Clear();
            _ids.Clear();
            _pos.Clear();
            _elements = network.Elements.ToList();

            var railMissing = false;
            if (!_elements.OfType<PowerRailLeft>().Any()) { _elements.Add(PowerRailLeft.Create()); railMissing = true; }
            if (!_elements.OfType<PowerRailRight>().Any()) { _elements.Add(PowerRailRight.Create()); railMissing = true; }
            if (railMissing)
                Info("006", "Power rail(s) missing from the IR network; the LD body carries one shared left/right rail for the whole POU.", null);

            RejectUnsupported();
            AssignIds();
            Wire();
            Layout();

            if (JoinNonEmpty(" — ", network.Title, network.Comment) is { } header)
                _result.Add(Comment(header, _cursorY));
            // Reader attaches comment boxes above their rung. Keep header first, notes next, then logic.
            var commentRow = 1;
            foreach (var rungComment in _elements.OfType<RungComment>())
                _result.Add(Comment(rungComment.Text, _cursorY + (commentRow++) * _o.RowHeight));
            _auxY = _rungTop + (_rowsUsed + 1) * _o.RowHeight;

            EmitElements();
            _cursorY = _auxY + _o.RowHeight;
        }

        private void RejectUnsupported()
        {
            foreach (var element in _elements)
            {
                switch (element)
                {
                    case VendorInstruction vendor:
                        _rejected.Add(element.Id);
                        Error("001", $"VendorInstruction '{vendor.InstructionCode}' (vendor '{vendor.Vendor}') has no PLCopen representation and was not emitted.", element.Id);
                        break;
                    case { Variable: null or "" } when element is NormallyOpenContact or NormallyClosedContact or PositiveEdgeContact
                                                     or NegativeEdgeContact or OutputCoil or SetCoil or ResetCoil or NegatedCoil:
                        _rejected.Add(element.Id);
                        Error("002", $"{LadderIrSchema.KindOf(element)} '{element.Id}' has no variable and was not emitted.", element.Id);
                        break;
                }
            }
        }

        private void AssignIds()
        {
            foreach (var element in _elements)
            {
                if (_rejected.Contains(element.Id) || element is RungComment) continue;
                _ids[element.Id] = element switch
                {
                    PowerRailLeft => LeftRailLocalId,
                    PowerRailRight => RightRailLocalId,
                    _ => _nextId++
                };
            }
        }

        private void Wire()
        {
            var valid = new List<LadderConnection>();
            foreach (var connection in _net.Connections)
            {
                var from = _elements.FirstOrDefault(e => e.Id == connection.FromElementId);
                var to = _elements.FirstOrDefault(e => e.Id == connection.ToElementId);
                var ok = from is not null && to is not null && to is not PowerRailRight
                         && _ids.ContainsKey(from.Id) && _ids.ContainsKey(to.Id)
                         && connection.FromPort == LadderElement.OutPort && connection.ToPort == LadderElement.InPort
                         && LadderIrSchema.HasOutPort(from) && LadderIrSchema.HasInPort(to);
                if (ok)
                {
                    valid.Add(connection);
                }
                else
                {
                    var reason = to is PowerRailRight
                        ? "the right power rail never takes connections"
                        : "it is not a valid power-flow edge (Out of a conductive element → In of an emitted element)";
                    Warn("003", $"Connection {connection.FromElementId}.{connection.FromPort} → {connection.ToElementId}.{connection.ToPort} was dropped: {reason}.", connection.FromElementId);
                }
            }
            _edges = valid;
            _inbound = valid.ToLookup(c => c.ToElementId, StringComparer.Ordinal);
        }

        private void Layout()
        {
            var targets = _edges.ToLookup(c => c.FromElementId, StringComparer.Ordinal);
            var depth = new Dictionary<string, int>(StringComparer.Ordinal) { [LadderNetwork.LeftRailId] = 0 };
            var queue = new Queue<string>();
            queue.Enqueue(LadderNetwork.LeftRailId);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                foreach (var connection in targets[current])
                {
                    if (!_ids.ContainsKey(connection.ToElementId)) continue;
                    var candidate = depth[current] + 1;
                    if (depth.TryGetValue(connection.ToElementId, out var known) && known <= candidate) continue;
                    depth[connection.ToElementId] = candidate;
                    if (LadderIrSchema.HasOutPort(_elements.First(e => e.Id == connection.ToElementId)))
                        queue.Enqueue(connection.ToElementId);
                }
            }

            _rungTop = _cursorY + (1 + _elements.OfType<RungComment>().Count()) * _o.RowHeight;
            var rowByDepth = new Dictionary<int, int>();
            foreach (var element in _elements)
            {
                if (!_ids.ContainsKey(element.Id) || element is PowerRailLeft or PowerRailRight) continue;
                var d = depth.GetValueOrDefault(element.Id, 1);
                var row = rowByDepth.GetValueOrDefault(d);
                rowByDepth[d] = row + 1;
                _pos[element.Id] = (_o.MarginX + d * _o.ColumnWidth, _rungTop + row * _o.RowHeight);
            }
            var netDepth = rowByDepth.Count == 0 ? 0 : rowByDepth.Keys.Max();
            _maxDepth = Math.Max(_maxDepth, netDepth);
            _rowsUsed = rowByDepth.Count == 0 ? 0 : rowByDepth.Values.Max();
        }

        private void EmitElements()
        {
            foreach (var element in _elements)
            {
                if (!_ids.ContainsKey(element.Id)) continue;
                switch (element)
                {
                    case PowerRailLeft or PowerRailRight:
                        break; // shared rails are emitted once by Build()
                    case NormallyOpenContact c:
                        _result.Add(ContactLike("contact", c.Id, c.Variable!));
                        break;
                    case NormallyClosedContact c:
                        _result.Add(ContactLike("contact", c.Id, c.Variable!, negated: true));
                        break;
                    case PositiveEdgeContact c:
                        _result.Add(ContactLike("contact", c.Id, c.Variable!, edge: "rising"));
                        break;
                    case NegativeEdgeContact c:
                        _result.Add(ContactLike("contact", c.Id, c.Variable!, edge: "falling"));
                        break;
                    case OutputCoil c:
                        _result.Add(ContactLike("coil", c.Id, c.Variable!));
                        break;
                    case SetCoil c:
                        _result.Add(ContactLike("coil", c.Id, c.Variable!, storage: "set"));
                        break;
                    case ResetCoil c:
                        _result.Add(ContactLike("coil", c.Id, c.Variable!, storage: "reset"));
                        break;
                    case NegatedCoil c:
                        _result.Add(ContactLike("coil", c.Id, c.Variable!, negated: true));
                        break;
                    case TimerOn t:
                        EmitTimer(t.Id, "TON", t.Instance, t.Preset);
                        break;
                    case TimerOff t:
                        EmitTimer(t.Id, "TOF", t.Instance, t.Preset);
                        break;
                    case TimerPulse t:
                        EmitTimer(t.Id, "TP", t.Instance, t.Preset);
                        break;
                    case CounterUp c:
                        EmitCounter(c.Id, "CTU", "CU", c.Instance, c.Preset, Only("RESET", c.Reset), new List<string> { "Q", "CV" });
                        break;
                    case CounterDown c:
                        EmitCounter(c.Id, "CTD", "CD", c.Instance, c.Preset, Only("LOAD", c.Load), new List<string> { "Q", "CV" });
                        break;
                    case CounterUpDown c:
                        EmitCounter(c.Id, "CTUD", "CU", c.Instance, c.Preset, Extras(c.CountDown, c.Reset, c.Load), new List<string> { "QU", "QD", "CV" });
                        break;
                    case Compare compare:
                        EmitCompare(compare);
                        break;
                    case Move move:
                        EmitEnBlock(move.Id, "MOVE", null, Pairs(("IN", move.Source)), Pairs(("OUT", move.Target)));
                        break;
                    case Arithmetic arithmetic:
                        EmitEnBlock(arithmetic.Id, arithmetic.Operator.ToUpperInvariant(), null,
                            Pairs(("IN1", arithmetic.OperandA), ("IN2", arithmetic.OperandB)), Pairs(("OUT", arithmetic.Target)));
                        break;
                    case FunctionBlockCall call:
                        EmitEnBlock(call.Id, call.BlockType, call.Instance,
                            call.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => (a.Key, a.Value)).ToList(),
                            new List<(string Formal, string Expr)>());
                        break;
                    default:
                        Error("001", $"Element kind '{LadderIrSchema.KindOf(element)}' has no PLCopen LD representation and was not emitted.", element.Id);
                        break;
                }
            }
        }

        // ---- element builders ------------------------------------------------------------------------------------

        private XElement ContactLike(string name, string elementId, string variable, bool negated = false, string? edge = null, string? storage = null)
        {
            var (x, y) = _pos[elementId];
            var element = new XElement(Ns + name, new XAttribute("localId", _ids[elementId]));
            if (negated) element.Add(new XAttribute("negated", "true"));
            if (edge is not null) element.Add(new XAttribute("edge", edge));
            if (storage is not null) element.Add(new XAttribute("storage", storage));
            element.Add(Position(x, y));
            element.Add(new XElement(Ns + "connectionPointIn", Inbound(elementId).Select(id => Ref(id))));
            element.Add(new XElement(Ns + "connectionPointOut"));
            element.Add(new XElement(Ns + "variable", variable));
            return element;
        }

        private void EmitTimer(string elementId, string typeName, string instance, string preset)
        {
            EnsureInstance(instance, typeName, elementId);
            var (x, y) = _pos[elementId];
            var pins = new List<(string Formal, List<long> Sources)>
            {
                ("IN", Inbound(elementId)),
                ("PT", new List<long> { InVariable(preset) })
            };
            _result.Add(Block(_ids[elementId], typeName, instance, x, y, 100, pins, new List<string> { "Q", "ET" }));
        }

        private void EmitCounter(string elementId, string typeName, string primaryInput, string instance, string preset,
            List<(string Formal, string Expr)> extras, List<string> outputs)
        {
            EnsureInstance(instance, typeName, elementId);
            var (x, y) = _pos[elementId];
            var pins = new List<(string Formal, List<long> Sources)> { (primaryInput, Inbound(elementId)) };
            pins.Add(("PV", new List<long> { InVariable(preset) }));
            foreach (var (formal, expr) in extras) pins.Add((formal, new List<long> { InVariable(expr) }));
            _result.Add(Block(_ids[elementId], typeName, instance, x, y, 100, pins, outputs));
        }

        private void EmitCompare(Compare compare)
        {
            var flag = UniqueSyntheticName(_o.SyntheticComparePrefix + Sanitize(_net.Id) + "_" + Sanitize(compare.Id));
            _vars.Add(new VariableDefinition
            {
                Name = flag,
                DataType = "BOOL",
                Kind = VariableKind.Internal,
                Comment = $"Synthesised by PlcopenLdWriter for Compare '{compare.Id}'."
            });
            Info("005", $"Compare '{compare.Id}' emitted as {flag} := {compare.OperandA} {compare.Operator} {compare.OperandB} plus a contact on '{flag}'.", compare.Id);
            var typeName = compare.Operator.ToUpperInvariant();
            if (!Compare.Operators.Contains(compare.Operator, StringComparer.OrdinalIgnoreCase))
                Warn("004", $"Comparison operator '{compare.Operator}' is not a standard IEC comparison function; emitted as block typeName '{typeName}' anyway.", compare.Id);
            var blockId = _nextId++;
            var blockY = NextAuxY();
            var operandA = InVariable(compare.OperandA);
            var operandB = InVariable(compare.OperandB);
            var pins = new List<(string Formal, List<long> Sources)>
            {
                ("IN1", new List<long> { operandA }),
                ("IN2", new List<long> { operandB })
            };
            _result.Add(Block(blockId, typeName, null, _o.MarginX + 2 * _o.ColumnWidth, blockY, 80, pins, new List<string> { "OUT" }));
            OutVariable(flag, blockId, "OUT");
            _result.Add(ContactLike("contact", compare.Id, flag));
        }

        /// <summary>MOVE / arithmetic / FB call: EN wired from the rung, ENO left open, results through outVariable pins.</summary>
        private void EmitEnBlock(string elementId, string typeName, string? instance,
            List<(string Formal, string Expr)> inputs, List<(string Formal, string Expr)> outputs)
        {
            if (instance is not null) EnsureInstance(instance, typeName, elementId);
            var (x, y) = _pos[elementId];
            var pins = new List<(string Formal, List<long> Sources)> { ("EN", Inbound(elementId)) };
            foreach (var (formal, expr) in inputs) pins.Add((formal, new List<long> { InVariable(expr) }));
            var outPins = new List<string> { "ENO" };
            foreach (var (formal, _) in outputs) outPins.Add(formal);
            _result.Add(Block(_ids[elementId], typeName, instance, x, y, 100, pins, outPins));
            foreach (var (formal, expr) in outputs) OutVariable(expr, _ids[elementId], formal);
        }

        private XElement Block(long localId, string typeName, string? instance, int x, int y, int width,
            List<(string Formal, List<long> Sources)> inputs, List<string> outputs)
        {
            var block = new XElement(Ns + "block",
                new XAttribute("localId", localId),
                new XAttribute("typeName", typeName),
                new XAttribute("instanceName", instance ?? Sanitize(typeName)),
                new XAttribute("height", Math.Max(40, (inputs.Count + outputs.Count + 1) * 20)),
                new XAttribute("width", width),
                Position(x, y));
            if (instance is null) block.Attribute("instanceName")!.Remove();
            block.Add(new XElement(Ns + "inputVariables", inputs.Select(p => new XElement(Ns + "variable",
                new XAttribute("formalParameter", p.Formal),
                new XElement(Ns + "connectionPointIn", p.Sources.Distinct().Select(id => Ref(id)))))));
            block.Add(new XElement(Ns + "inOutVariables"));
            block.Add(new XElement(Ns + "outputVariables", outputs.Select(f => new XElement(Ns + "variable",
                new XAttribute("formalParameter", f),
                new XElement(Ns + "connectionPointOut")))));
            return block;
        }

        private long InVariable(string expression)
        {
            var id = _nextId++;
            _result.Add(new XElement(Ns + "inVariable",
                new XAttribute("localId", id),
                Position(_o.MarginX + _o.ColumnWidth, NextAuxY()),
                new XElement(Ns + "connectionPointOut"),
                new XElement(Ns + "expression", expression)));
            return id;
        }

        private void OutVariable(string expression, long blockId, string formalParameter)
        {
            _result.Add(new XElement(Ns + "outVariable",
                new XAttribute("localId", _nextId++),
                Position(_o.MarginX + 3 * _o.ColumnWidth, NextAuxY()),
                new XElement(Ns + "connectionPointIn", Ref(blockId, formalParameter)),
                new XElement(Ns + "expression", expression)));
        }

        private XElement Comment(string text, int y) => new(Ns + "comment",
            new XAttribute("localId", _nextId++),
            new XAttribute("height", 0),
            new XAttribute("width", 0),
            Position(_o.MarginX, y),
            new XElement(Ns + "content", new XElement(Xh + "p", text)));

        // ---- helpers ----------------------------------------------------------------------------------------------

        private static XElement Position(int x, int y) =>
            new(Ns + "position", new XAttribute("x", x), new XAttribute("y", y));

        private static XElement Ref(long localId, string? formalParameter = null)
        {
            var connection = new XElement(Ns + "connection", new XAttribute("refLocalId", localId));
            if (formalParameter is not null) connection.Add(new XAttribute("formalParameter", formalParameter));
            return connection;
        }

        private List<long> Inbound(string elementId) =>
            _inbound[elementId].Select(c => _ids[c.FromElementId]).Distinct().ToList();

        private int NextAuxY()
        {
            var y = _auxY;
            _auxY += _o.RowHeight;
            return y;
        }

        private static List<(string Formal, string Expr)> Pairs(params (string Formal, string Expr)[] pairs) => pairs.ToList();

        private static List<(string Formal, string Expr)> Only(string formal, string? expression)
        {
            var list = new List<(string Formal, string Expr)>();
            if (expression is not null) list.Add((formal, expression));
            return list;
        }

        private static List<(string Formal, string Expr)> Extras(string? countDown, string? reset, string? load)
        {
            var list = new List<(string Formal, string Expr)>();
            if (countDown is not null) list.Add(("CD", countDown));
            if (reset is not null) list.Add(("RESET", reset));
            if (load is not null) list.Add(("LOAD", load));
            return list;
        }

        private void EnsureInstance(string instance, string blockType, string elementId)
        {
            if (_vars.Any(v => v.Name == instance)) return;
            if (!VariableDefinition.StandardInstanceTypes.Contains(blockType))
            {
                Warn("009", $"Instance '{instance}' of block '{blockType}' is not declared in the project variable table and '{blockType}' is not a standard function-block type; declare it explicitly.", elementId);
                return;
            }
            _vars.Add(new VariableDefinition
            {
                Name = instance,
                DataType = blockType,
                Kind = VariableKind.Instance,
                Comment = $"Synthesised by PlcopenLdWriter for element '{elementId}'."
            });
            _synthetic.Add(instance);
            Info("008", $"Instance variable '{instance}' ({blockType}) was missing from the variable table and was added to the interface.", elementId);
        }

        private string UniqueSyntheticName(string baseName)
        {
            var existing = _vars.Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
            var name = baseName;
            var n = 2;
            while (existing.Contains(name) || _synthetic.Contains(name)) name = baseName + "_" + n++;
            existing.Add(name);
            _synthetic.Add(name);
            return name;
        }

        private void Info(string suffix, string message, string? elementId) =>
            _diag.Add(new LadderDiagnostic(DiagnosticSeverity.Info, DiagnosticPrefix + suffix, message, _net.Id, elementId));

        private void Warn(string suffix, string message, string? elementId) =>
            _diag.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, DiagnosticPrefix + suffix, message, _net.Id, elementId));

        private void Error(string suffix, string message, string? elementId) =>
            _diag.Add(new LadderDiagnostic(DiagnosticSeverity.Error, DiagnosticPrefix + suffix, message, _net.Id, elementId));
    }
}
