using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Plcopen;

/// <summary>Options of <see cref="PlcopenLdReader.Read"/>.</summary>
public sealed record PlcopenReadOptions
{
    /// <summary><c>contentHeader/@name</c> is used when null.</summary>
    public string? ProgramId { get; init; }

    /// <summary>Name of the POU to read. When null the first POU that has an <c>LD</c> body is read.</summary>
    public string? PouName { get; init; }

    /// <summary>
    /// Prefix of the BOOL flags <see cref="PlcopenLdWriter"/> synthesises for <see cref="Compare"/>. A contact on a
    /// variable with this prefix that is written by a standard comparison block is folded back into a
    /// <see cref="Compare"/> element (the writer's lowering, read in reverse).
    /// </summary>
    public string SyntheticComparePrefix { get; init; } = "PLCmcp_Cmp_";
}

/// <summary>
/// Result of one <see cref="PlcopenLdReader.Read"/> call. <see cref="ElementIdByLocalId"/> maps the <c>localId</c> of the
/// source document to the IR element id the reader assigned (<c>X{localId}</c>, and <c>RAIL_L</c>/<c>RAIL_R</c> for the
/// power rails); PLCopen XML carries no element ids of its own, so ids cannot survive a write.
/// </summary>
public sealed record PlcopenReadResult(
    LadderProgram Program,
    string? PouName,
    IReadOnlyList<VariableDefinition> InterfaceVariables,
    IReadOnlyList<LadderDiagnostic> Diagnostics,
    IReadOnlyDictionary<long, string> ElementIdByLocalId)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Reads a PLCopen XML (TC6_0201) Ladder Diagram body back into a vendor-neutral <see cref="LadderProgram"/>: the
/// inverse of <see cref="PlcopenLdWriter"/>. Offline only; nothing here claims the document was produced by, or would be
/// accepted by, a vendor IDE.
/// <para>
/// <b>What is read</b> (every feature the Wave-0 writer emits):
/// </para>
/// <list type="bullet">
/// <item>The project envelope: <c>contentHeader/@name</c> becomes <see cref="LadderProgram.ProgramId"/>, the
/// <c>interface</c> variable groups become <see cref="VariableDefinition"/>s (inputVars → Input, outputVars → Output,
/// localVars → Instance for standard FB types else Internal, a <c>constant="true"</c> group → Constant; type elements
/// <c>&lt;BOOL/&gt;</c>, <c>&lt;string length="n"/&gt;</c> and <c>&lt;derived name="X"/&gt;</c> are inverted;
/// <c>initialValue/simpleValue/@value</c> and <c>documentation/xhtml:p</c> are read back).</item>
/// <item>The FLAT LD body: <c>leftPowerRail</c>/<c>rightPowerRail</c> are the POU-wide shared rails and are re-materialised
/// as <see cref="PowerRailLeft"/>/<see cref="PowerRailRight"/> in EVERY IR network (they are always-TRUE source/sink, so
/// this is electrically identical).</item>
/// <item><c>contact</c>/<c>coil</c> with the omitted-default convention inverted: no attribute → normally open /
/// plain coil, <c>negated="true"</c> → normally closed shelf / negated coil, <c>edge="rising|falling"</c> → positive /
/// negative edge contact, <c>storage="set|reset"</c> → set / reset coil.</item>
/// <item><c>block</c> classified by <c>typeName</c> + pin set: TON/TOF/TP (IN, PT), CTU (CU, PV, RESET), CTD (CD, PV,
/// LOAD), CTUD (CU, PV, CD, RESET, LOAD), MOVE (EN, IN → OUT), ADD/SUB/MUL/DIV/MOD (EN, IN1, IN2 → OUT), anything else
/// with an <c>instanceName</c> → <see cref="FunctionBlockCall"/>. Pin sources are resolved through standalone
/// <c>inVariable</c> elements (expression) and <c>outVariable</c> elements (<c>connectionPointIn → @formalParameter</c>),
/// exactly the forms the writer emits.</item>
/// <item>The <c>Compare</c> lowering: a standard comparison block (EQ/NE/GT/GE/LT/LE, no EN) whose OUT outVariable writes a
/// <c>PLCmcp_Cmp_*</c> flag plus a contact on that same flag are folded back into ONE <see cref="Compare"/> element; the
/// synthesised flag variable is dropped from the returned interface list.</item>
/// <item>Comment boxes (<c>comment/content/xhtml:p</c>): the box directly above a network is that network's
/// <see cref="LadderNetwork.Title"/>/<see cref="LadderNetwork.Comment"/> (the writer joins them with <c>" — "</c>, so the
/// first occurrence of that separator is split again); further boxes of the same network become
/// <see cref="RungComment"/> elements.</item>
/// </list>
/// <para>
/// <b>Network reconstruction.</b> PLCopen XML has no network element: the LD body is one flat drawing. The reader cuts it
/// into IR networks along the power-flow graph — one network per weakly connected group of contacts/coils/blocks, ordered
/// by the smallest <c>localId</c> of the group. That is exact for a rung (a fork is one Out feeding several Ins, a join is
/// several Ins fed into one element) but SPLITS a writer network that contains several independent branches wired straight
/// off the left rail into several IR networks. The split is electrically identical (every branch is still fed by the shared
/// rail) but not structurally identical; see the class remarks of <see cref="PlcopenLdWriter"/> for why the flat body
/// cannot express the grouping.
/// </para>
/// <para>
/// <b>Diagnostic codes</b> (all <c>BD-PLCOPEN-1xx</c>, so they never collide with the writer's <c>001..009</c>):
/// <c>101</c> not a usable PLCopen document (malformed XML, root not <c>project</c>, no <c>types/pous</c>) [error];
/// <c>102</c> POU has no LD body (or no POU has one) [error];
/// <c>103</c> unrecognised LD body element ignored [warning];
/// <c>104</c> connection with an unreadable/unknown <c>refLocalId</c>, edge dropped [warning];
/// <c>105</c> element that owns an In port has no incoming power-flow edge [warning];
/// <c>106</c> cycle in the power-flow graph (rung feedback); edges are kept [warning];
/// <c>107</c> comment box that cannot be attached to a network, dropped [warning];
/// <c>108</c> comparison block without a matching flag contact, block ignored [warning];
/// <c>109</c> block missing a required pin/expression/instance, element skipped [error];
/// <c>110</c> duplicate <c>localId</c>, later element ignored [warning];
/// <c>111</c> contact/coil without <c>variable</c>, element skipped [error];
/// <c>112</c> shared rails folded into every IR network [info];
/// <c>113</c> Compare flag folded back into a <see cref="Compare"/> and removed from the interface list [info];
/// <c>114</c> several POUs have LD bodies, only one was read [warning];
/// <c>115</c> LD body element without a usable <c>localId</c>, skipped [error];
/// <c>116</c> block whose <c>typeName</c>/pin set is not representable, skipped [warning];
/// <c>117</c> <c>inVariable</c>/<c>outVariable</c> not referenced by any read element, ignored [info];
/// <c>118</c> root namespace is not TC6_0201, parsed by local name inside it [warning];
/// <c>119</c> requested POU not found [error];
/// <c>120</c> connection dropped because one end is not representable in the IR (e.g. it sources from the right rail)
/// [warning];
/// <c>121</c> <c>inOutVars</c> has no IR equivalent, read as Input [warning];
/// <c>122</c> interface variable without a name, skipped [warning].
/// </para>
/// </summary>
public sealed class PlcopenLdReader
{
    public const string DiagnosticPrefix = PlcopenLdWriter.DiagnosticPrefix;

    public const string CodeMalformedDocument = DiagnosticPrefix + "101";
    public const string CodePouWithoutLdBody = DiagnosticPrefix + "102";
    public const string CodeUnknownElement = DiagnosticPrefix + "103";
    public const string CodeUnknownReference = DiagnosticPrefix + "104";
    public const string CodeUnfedElement = DiagnosticPrefix + "105";
    public const string CodePowerFlowCycle = DiagnosticPrefix + "106";
    public const string CodeOrphanComment = DiagnosticPrefix + "107";
    public const string CodeCompareFlagMissing = DiagnosticPrefix + "108";
    public const string CodeBlockIncomplete = DiagnosticPrefix + "109";
    public const string CodeDuplicateLocalId = DiagnosticPrefix + "110";
    public const string CodeVariableMissing = DiagnosticPrefix + "111";
    public const string CodeSharedRails = DiagnosticPrefix + "112";
    public const string CodeCompareFolded = DiagnosticPrefix + "113";
    public const string CodeMultipleLdPous = DiagnosticPrefix + "114";
    public const string CodeMissingLocalId = DiagnosticPrefix + "115";
    public const string CodeBlockNotRepresentable = DiagnosticPrefix + "116";
    public const string CodeUnusedAuxiliary = DiagnosticPrefix + "117";
    public const string CodeUnexpectedNamespace = DiagnosticPrefix + "118";
    public const string CodePouNotFound = DiagnosticPrefix + "119";
    public const string CodeEdgeNotRepresentable = DiagnosticPrefix + "120";
    public const string CodeInOutVariables = DiagnosticPrefix + "121";
    public const string CodeUnnamedVariable = DiagnosticPrefix + "122";

    public const string DefaultProgramId = "PLCmcpImport";

    /// <summary>Separator <see cref="PlcopenLdWriter"/> uses to join a network title and comment into one comment box.</summary>
    public const string HeaderSeparator = " — ";

    /// <summary>LD body children this reader consumes. Everything else is reported with <see cref="CodeUnknownElement"/>.</summary>
    private static readonly HashSet<string> KnownElements = new(StringComparer.Ordinal)
    {
        "contact", "coil", "block", "inVariable", "outVariable", "comment", "leftPowerRail", "rightPowerRail"
    };

    private static readonly XmlReaderSettings SafeSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersFromEntities = 0
    };

    /// <summary>Parses <paramref name="xml"/> into a <see cref="LadderProgram"/>. Never throws for malformed input: every problem is reported as a <c>BD-PLCOPEN-1xx</c> diagnostic.</summary>
    public PlcopenReadResult Read(string xml, PlcopenReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(xml);
        return new ReadContext(options ?? new PlcopenReadOptions()).Execute(xml);
    }

    /// <summary>Reads a UTF-8 PLCopen XML file. Throws only when the file cannot be read at all.</summary>
    public PlcopenReadResult ReadFile(string filePath, PlcopenReadOptions? options = null)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"File not found: {filePath}", filePath);

        return Read(File.ReadAllText(filePath), options);
    }

    // ---- implementation ------------------------------------------------------------------------------------------

    private sealed record OutVariable(string Expression, long? SourceId, string? FormalParameter);

    private sealed record CommentBox(long LocalId, int? Y, string Text);

    private sealed record FoldedCompare(string Operator, string OperandA, string OperandB, string Flag);

    private sealed class Node
    {
        public long LocalId { get; init; }
        public required string IrId { get; init; }
        public required LadderElement Element { get; init; }
        public List<long> Sources { get; init; } = new();
        public int? Y { get; init; }
    }

    private sealed class Draft
    {
        public required string Id { get; init; }
        public required List<LadderElement> Elements { get; init; }
        public required List<LadderConnection> Connections { get; init; }
        public int? MinY { get; init; }
        public string? Title { get; set; }
        public string? Comment { get; set; }
    }

    private sealed class ReadContext
    {
        private readonly PlcopenReadOptions _o;
        private readonly List<LadderDiagnostic> _diagnostics = new();
        private readonly List<VariableDefinition> _variables = new();
        private readonly Dictionary<long, string> _map = new();

        private readonly Dictionary<long, XElement> _body = new();
        private readonly List<long> _order = new();
        private readonly Dictionary<long, string> _inVariables = new();
        private readonly Dictionary<long, OutVariable> _outVariables = new();
        private readonly List<CommentBox> _comments = new();
        private readonly HashSet<long> _leftRailIds = new();
        private readonly HashSet<long> _rightRailIds = new();
        private readonly Dictionary<string, long> _flagContactByVariable = new(StringComparer.Ordinal);
        private readonly Dictionary<long, FoldedCompare> _compareByContact = new();
        private readonly HashSet<long> _foldedBlocks = new();
        private readonly List<Node> _nodes = new();

        private XNamespace _ns = PlcopenLdWriter.TargetNamespace;
        private string _programId = PlcopenLdReader.DefaultProgramId;
        private string? _pouName;

        public ReadContext(PlcopenReadOptions options) => _o = options;

        public PlcopenReadResult Execute(string xml)
        {
            XDocument document;
            try
            {
                using var text = new StringReader(xml);
                using var reader = XmlReader.Create(text, SafeSettings);
                document = XDocument.Load(reader);
            }
            catch (XmlException ex)
            {
                return Fail(PlcopenLdReader.CodeMalformedDocument,
                    $"PLCopen XML is not well formed (line {ex.LineNumber}, position {ex.LinePosition}): {ex.Message}");
            }

            var root = document.Root;
            if (root is null || root.Name.LocalName != "project")
                return Fail(PlcopenLdReader.CodeMalformedDocument, "Root element is not a PLCopen <project> element.");

            _ns = root.GetDefaultNamespace();
            if (!_ns.Equals(XNamespace.Get(PlcopenLdWriter.TargetNamespace)))
                Warn(PlcopenLdReader.CodeUnexpectedNamespace,
                    $"Root namespace '{_ns}' is not '{PlcopenLdWriter.TargetNamespace}'; elements were matched by local name inside it.");

            _programId = _o.ProgramId
                         ?? root.Element(_ns + "contentHeader")?.Attribute("name")?.Value
                         ?? PlcopenLdReader.DefaultProgramId;

            var pou = SelectPou(root, out var failure);
            if (pou is null) return Fail(failure!.Value.Code, failure.Value.Message);

            ReadInterface(pou);
            IndexBody(pou);
            FoldCompares();
            BuildNodes();
            var networks = BuildNetworks();
            ReportUnusedAuxiliaries();

            return new PlcopenReadResult(
                new LadderProgram(_programId, null, networks),
                _pouName,
                _variables,
                _diagnostics,
                _map);
        }

        // ---- project ---------------------------------------------------------------------------------------------

        private XElement? SelectPou(XElement root, out (string Code, string Message)? failure)
        {
            failure = null;

            var pous = root.Element(_ns + "types")?.Element(_ns + "pous");
            if (pous is null)
            {
                failure = (PlcopenLdReader.CodeMalformedDocument, "Document has no <types><pous> section, so there is no POU to read.");
                return null;
            }

            var all = pous.Elements(_ns + "pou").ToList();
            var withLd = all.Where(p => p.Element(_ns + "body")?.Element(_ns + "LD") is not null).ToList();

            if (_o.PouName is { } requested)
            {
                var match = all.FirstOrDefault(p => string.Equals((string?)p.Attribute("name"), requested, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    failure = (PlcopenLdReader.CodePouNotFound, $"POU '{requested}' was not found in the document.");
                    return null;
                }

                if (match.Element(_ns + "body")?.Element(_ns + "LD") is null)
                {
                    failure = (PlcopenLdReader.CodePouWithoutLdBody, $"POU '{requested}' has no <LD> body; only Ladder Diagram bodies can be read.");
                    return null;
                }

                _pouName = (string?)match.Attribute("name") ?? requested;
                return match;
            }

            if (withLd.Count == 0)
            {
                failure = (PlcopenLdReader.CodePouWithoutLdBody, "No POU in the document has an <LD> body.");
                return null;
            }

            var chosen = withLd[0];
            _pouName = (string?)chosen.Attribute("name");
            if (withLd.Count > 1)
                Warn(PlcopenLdReader.CodeMultipleLdPous,
                    $"{withLd.Count} POUs have <LD> bodies ({string.Join(", ", withLd.Take(5).Select(p => (string?)p.Attribute("name") ?? "<unnamed>"))}); only '{_pouName}' was read. Set PlcopenReadOptions.PouName to pick another one.");

            return chosen;
        }

        private void ReadInterface(XElement pou)
        {
            var interfaceElement = pou.Element(_ns + "interface");
            if (interfaceElement is null) return;

            foreach (var group in interfaceElement.Elements())
            {
                VariableKind kind;
                switch (group.Name.LocalName)
                {
                    case "inputVars":
                        kind = VariableKind.Input;
                        break;
                    case "outputVars":
                        kind = VariableKind.Output;
                        break;
                    case "inOutVars":
                        kind = VariableKind.Input;
                        Warn(PlcopenLdReader.CodeInOutVariables,
                            "<inOutVars> has no equivalent in the IR variable model and was read as Input variables.");
                        break;
                    case "localVars":
                        kind = VariableKind.Internal;
                        break;
                    default:
                        continue; // tempVars/externalVars/globalVars are outside the IR variable model
                }

                var constant = string.Equals((string?)group.Attribute("constant"), "true", StringComparison.OrdinalIgnoreCase);
                foreach (var variable in group.Elements(_ns + "variable"))
                {
                    var name = ((string?)variable.Attribute("name"))?.Trim();
                    if (string.IsNullOrEmpty(name))
                    {
                        Warn(PlcopenLdReader.CodeUnnamedVariable, $"<{group.Name.LocalName}> contains a <variable> without a name; it was skipped.");
                        continue;
                    }

                    var dataType = ReadDataType(variable);
                    var effectiveKind = constant ? VariableKind.Constant
                        : kind == VariableKind.Internal && VariableDefinition.StandardInstanceTypes.Contains(dataType) ? VariableKind.Instance
                        : kind;

                    _variables.Add(new VariableDefinition
                    {
                        Name = name,
                        DataType = dataType,
                        Kind = effectiveKind,
                        InitialValue = ReadInitialValue(variable),
                        Comment = ReadDocumentation(variable)
                    });
                }
            }
        }

        /// <summary>
        /// Inverts <see cref="PlcopenLdWriter.BuildType"/>: <c>&lt;BOOL/&gt;</c>, <c>&lt;string length="n"/&gt;</c>,
        /// <c>&lt;derived name="X"/&gt;</c>. The type element is either wrapped in a TC6 <c>&lt;type&gt;</c> or a direct child of
        /// <c>&lt;variable&gt;</c> (the writer's form), so both layouts are accepted.
        /// </summary>
        private static string ReadDataType(XElement variable)
        {
            var wrapper = variable.Element(variable.Name.Namespace + "type");
            var type = wrapper is not null
                ? wrapper.Elements().FirstOrDefault()
                : variable.Elements().FirstOrDefault(e => e.Name.LocalName is not ("initialValue" or "documentation"));

            if (type is null) return "BOOL";
            var localName = type.Name.LocalName;
            if (localName.Equals("derived", StringComparison.OrdinalIgnoreCase))
                return ((string?)type.Attribute("name"))?.Trim() ?? "BOOL";

            if (localName.Equals("string", StringComparison.OrdinalIgnoreCase) || localName.Equals("wstring", StringComparison.OrdinalIgnoreCase))
            {
                var length = ((string?)type.Attribute("length"))?.Trim();
                return string.IsNullOrEmpty(length) ? localName.ToUpperInvariant() : $"{localName.ToUpperInvariant()}[{length}]";
            }

            return localName.ToUpperInvariant();
        }

        private static string? ReadInitialValue(XElement variable)
        {
            var ns = variable.Name.Namespace;
            var text = ((string?)variable.Element(ns + "initialValue")?.Element(ns + "simpleValue")?.Attribute("value"))?.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }

        private string? ReadDocumentation(XElement variable)
        {
            var documentation = variable.Element(_ns + "documentation");
            if (documentation is null) return null;
            var paragraph = documentation.Descendants().FirstOrDefault(e => e.Name.LocalName == "p");
            var text = (paragraph?.Value ?? documentation.Value)?.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }

        // ---- body indexing ---------------------------------------------------------------------------------------

        private void IndexBody(XElement pou)
        {
            var ld = pou.Element(_ns + "body")?.Element(_ns + "LD");
            if (ld is null) return;

            foreach (var child in ld.Elements())
            {
                var name = child.Name.LocalName;
                if (!KnownElements.Contains(name))
                {
                    Warn(PlcopenLdReader.CodeUnknownElement,
                        $"LD body element <{name}> is not handled by this reader (PLCopen LD syntax outside the writer's output) and was ignored.");
                    continue;
                }

                if (child.Attribute("localId") is not { } attribute
                    || !long.TryParse(attribute.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var localId))
                {
                    Error(PlcopenLdReader.CodeMissingLocalId, $"LD body element <{name}> has no readable localId; it was skipped.");
                    continue;
                }

                if (!_body.TryAdd(localId, child))
                {
                    Warn(PlcopenLdReader.CodeDuplicateLocalId,
                        $"localId {localId} appears more than once in the LD body; the later <{name}> was ignored. Connection targets keep resolving to the first one.");
                    continue;
                }

                _order.Add(localId);

                switch (name)
                {
                    case "inVariable":
                        _inVariables[localId] = Expression(child) ?? string.Empty;
                        break;
                    case "outVariable":
                        var source = child.Element(_ns + "connectionPointIn")?.Elements(_ns + "connection").FirstOrDefault();
                        long? sourceId = null;
                        if (source is not null
                            && long.TryParse((string?)source.Attribute("refLocalId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                            sourceId = parsed;
                        _outVariables[localId] = new OutVariable(
                            Expression(child) ?? string.Empty,
                            sourceId,
                            ((string?)source?.Attribute("formalParameter"))?.Trim());
                        break;
                    case "comment":
                        _comments.Add(new CommentBox(localId, Position(child)?.Y, CommentText(child)));
                        break;
                    case "leftPowerRail":
                        _leftRailIds.Add(localId);
                        _map[localId] = LadderNetwork.LeftRailId;
                        break;
                    case "rightPowerRail":
                        _rightRailIds.Add(localId);
                        _map[localId] = LadderNetwork.RightRailId;
                        break;
                }
            }
        }

        private string CommentText(XElement comment)
        {
            var content = comment.Element(_ns + "content");
            if (content is null) return string.Empty;
            var paragraphs = content.Descendants().Where(e => e.Name.LocalName == "p").Select(p => p.Value.Trim()).ToList();
            var text = paragraphs.Count > 0 ? string.Join("\n", paragraphs) : content.Value.Trim();
            return text.Trim();
        }

        // ---- Compare folding -------------------------------------------------------------------------------------

        /// <summary>
        /// Reverses the writer's <see cref="Compare"/> lowering: a comparison block with no EN pin whose OUT
        /// <c>outVariable</c> writes a synthesised flag, plus the contact reading that flag.
        /// </summary>
        private void FoldCompares()
        {
            foreach (var localId in _order)
            {
                var element = _body[localId];
                if (!string.Equals(element.Name.LocalName, "contact", StringComparison.Ordinal)) continue;

                var variable = VariableOf(element);
                if (string.IsNullOrEmpty(variable)) continue;
                if (!variable.StartsWith(_o.SyntheticComparePrefix, StringComparison.Ordinal)) continue;

                _flagContactByVariable.TryAdd(variable, localId);
            }

            foreach (var localId in _order)
            {
                var element = _body[localId];
                if (!string.Equals(element.Name.LocalName, "block", StringComparison.Ordinal)) continue;

                var typeName = ((string?)element.Attribute("typeName"))?.Trim();
                if (string.IsNullOrEmpty(typeName) || !IsComparisonOperator(typeName)) continue;

                var pins = BlockPins(element, localId);
                if (pins.ContainsKey("EN")) continue; // EN-style block, not the Compare lowering

                var flag = OutTarget(localId, "OUT");
                if (string.IsNullOrEmpty(flag)) continue;

                if (!_flagContactByVariable.TryGetValue(flag!, out var contactLocalId))
                {
                    Warn(PlcopenLdReader.CodeCompareFlagMissing,
                        $"Comparison block '{typeName}' (localId {localId}) writes '{flag}' but no contact reads that variable; the block was ignored because a Compare element cannot be reconstructed.");
                    _foldedBlocks.Add(localId);
                    continue;
                }

                var operandA = FirstExpression(pins, "IN1");
                var operandB = FirstExpression(pins, "IN2");
                if (operandA is null || operandB is null)
                {
                    Error(PlcopenLdReader.CodeBlockIncomplete,
                        $"Comparison block '{typeName}' (localId {localId}) is missing the {(operandA is null ? "IN1" : "IN2")} operand expression; the Compare element was not reconstructed.");
                    _foldedBlocks.Add(localId);
                    continue;
                }

                _foldedBlocks.Add(localId);
                if (!_compareByContact.TryAdd(contactLocalId, new FoldedCompare(typeName.ToUpperInvariant(), operandA, operandB, flag!)))
                {
                    Warn(PlcopenLdReader.CodeCompareFlagMissing,
                        $"Flag '{flag}' is written by more than one comparison block; only the first one was folded into Compare.");
                    continue;
                }

                Info(PlcopenLdReader.CodeCompareFolded,
                    $"Compare flag '{flag}' was folded back into a Compare element (operator {typeName.ToUpperInvariant()}, operands '{operandA}' and '{operandB}') and removed from the interface variable list.",
                    null, IrId(contactLocalId));

                _variables.RemoveAll(v => string.Equals(v.Name, flag, StringComparison.Ordinal));
            }
        }

        // ---- element classification ------------------------------------------------------------------------------

        private void BuildNodes()
        {
            foreach (var localId in _order)
            {
                if (_leftRailIds.Contains(localId) || _rightRailIds.Contains(localId) || _foldedBlocks.Contains(localId)) continue;

                var element = _body[localId];
                switch (element.Name.LocalName)
                {
                    case "contact":
                        AddContact(localId, element);
                        break;
                    case "coil":
                        AddCoil(localId, element);
                        break;
                    case "block":
                        AddBlock(localId, element);
                        break;
                }
            }
        }

        private void AddContact(long localId, XElement element)
        {
            var variable = VariableOf(element);
            if (string.IsNullOrEmpty(variable))
            {
                Error(PlcopenLdReader.CodeVariableMissing,
                    $"Contact (localId {localId}) has no <variable> and was skipped.");
                return;
            }

            if (_compareByContact.TryGetValue(localId, out var compare))
            {
                AddNode(localId, new Compare
                {
                    Id = IrId(localId),
                    Operator = compare.Operator,
                    OperandA = compare.OperandA,
                    OperandB = compare.OperandB
                }, PowerSources(element, localId), element);
                return;
            }

            var negated = IsTrue((string?)element.Attribute("negated"));
            LadderElement node = (((string?)element.Attribute("edge"))?.Trim().ToLowerInvariant()) switch
            {
                "rising" => new PositiveEdgeContact { Id = IrId(localId), Variable = variable },
                "falling" => new NegativeEdgeContact { Id = IrId(localId), Variable = variable },
                _ when negated => new NormallyClosedContact { Id = IrId(localId), Variable = variable },
                _ => new NormallyOpenContact { Id = IrId(localId), Variable = variable }
            };

            AddNode(localId, node, PowerSources(element, localId), element);
        }

        private void AddCoil(long localId, XElement element)
        {
            var variable = VariableOf(element);
            if (string.IsNullOrEmpty(variable))
            {
                Error(PlcopenLdReader.CodeVariableMissing,
                    $"Coil (localId {localId}) has no <variable> and was skipped.");
                return;
            }

            var storage = ((string?)element.Attribute("storage"))?.Trim().ToLowerInvariant();
            var negated = IsTrue((string?)element.Attribute("negated"));

            LadderElement node = storage switch
            {
                "set" => new SetCoil { Id = IrId(localId), Variable = variable },
                "reset" => new ResetCoil { Id = IrId(localId), Variable = variable },
                _ when negated => new NegatedCoil { Id = IrId(localId), Variable = variable },
                _ => new OutputCoil { Id = IrId(localId), Variable = variable }
            };

            AddNode(localId, node, PowerSources(element, localId), element);
        }

        private void AddBlock(long localId, XElement element)
        {
            var typeName = ((string?)element.Attribute("typeName"))?.Trim();
            var instance = ((string?)element.Attribute("instanceName"))?.Trim();

            if (string.IsNullOrEmpty(typeName))
            {
                Warn(PlcopenLdReader.CodeBlockNotRepresentable, $"Block with localId {localId} has no typeName; it was skipped.");
                return;
            }

            var type = typeName!.ToUpperInvariant();
            var pins = BlockPins(element, localId);

            switch (type)
            {
                case "TON":
                case "TOF":
                case "TP":
                    AddTimer(localId, type, instance, pins, element);
                    return;
                case "CTU":
                case "CTD":
                case "CTUD":
                    AddCounter(localId, type, instance, pins, element);
                    return;
                case "MOVE":
                    AddMove(localId, pins, element);
                    return;
                case "ADD":
                case "SUB":
                case "MUL":
                case "DIV":
                case "MOD":
                    AddArithmetic(localId, type, pins, element);
                    return;
            }

            if (IsComparisonOperator(type))
            {
                Warn(PlcopenLdReader.CodeCompareFlagMissing,
                    $"Comparison block '{typeName}' (localId {localId}) was not lowered to a flag contact and cannot be read back as a Compare; it was skipped.");
                return;
            }

            if (!string.IsNullOrEmpty(instance))
            {
                var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (formal, refs) in pins)
                {
                    if (string.Equals(formal, "EN", StringComparison.OrdinalIgnoreCase)) continue;
                    if (FirstExpression(refs) is { } value) arguments[formal] = value;
                }

                AddNode(localId, new FunctionBlockCall
                {
                    Id = IrId(localId),
                    BlockType = typeName!,
                    Instance = instance!,
                    Arguments = arguments
                }, PowerSources(pins, "EN"), element);
                return;
            }

            Warn(PlcopenLdReader.CodeBlockNotRepresentable,
                $"Block '{typeName}' (localId {localId}) has an unrecognised pin set and no instanceName, so it maps to no IR element kind; it was skipped.");
        }

        private void AddTimer(long localId, string type, string? instance, Dictionary<string, List<long>> pins, XElement element)
        {
            if (string.IsNullOrEmpty(instance))
            {
                Error(PlcopenLdReader.CodeBlockIncomplete, $"{type} block (localId {localId}) has no instanceName; it was skipped.");
                return;
            }

            if (FirstExpression(pins, "PT") is not { } preset)
            {
                Error(PlcopenLdReader.CodeBlockIncomplete, $"{type} block '{instance}' (localId {localId}) has no PT preset expression; it was skipped.");
                return;
            }

            LadderElement node = type switch
            {
                "TOF" => new TimerOff { Id = IrId(localId), Instance = instance, Preset = preset },
                "TP" => new TimerPulse { Id = IrId(localId), Instance = instance, Preset = preset },
                _ => new TimerOn { Id = IrId(localId), Instance = instance, Preset = preset }
            };

            AddNode(localId, node, PowerSources(pins, "IN"), element);
        }

        private void AddCounter(long localId, string type, string? instance, Dictionary<string, List<long>> pins, XElement element)
        {
            if (string.IsNullOrEmpty(instance))
            {
                Error(PlcopenLdReader.CodeBlockIncomplete, $"{type} block (localId {localId}) has no instanceName; it was skipped.");
                return;
            }

            if (FirstExpression(pins, "PV") is not { } preset)
            {
                Error(PlcopenLdReader.CodeBlockIncomplete, $"{type} block '{instance}' (localId {localId}) has no PV preset expression; it was skipped.");
                return;
            }

            LadderElement node = type switch
            {
                "CTD" => new CounterDown
                {
                    Id = IrId(localId), Instance = instance, Preset = preset, Load = FirstExpression(pins, "LOAD")
                },
                "CTUD" => new CounterUpDown
                {
                    Id = IrId(localId), Instance = instance, Preset = preset,
                    CountDown = FirstExpression(pins, "CD"),
                    Reset = FirstExpression(pins, "RESET"),
                    Load = FirstExpression(pins, "LOAD")
                },
                _ => new CounterUp
                {
                    Id = IrId(localId), Instance = instance, Preset = preset, Reset = FirstExpression(pins, "RESET")
                }
            };

            var entry = type == "CTD" ? "CD" : "CU";
            AddNode(localId, node, PowerSources(pins, entry), element);
        }

        private void AddMove(long localId, Dictionary<string, List<long>> pins, XElement element)
        {
            var source = FirstExpression(pins, "IN");
            var target = OutTarget(localId, "OUT");
            if (source is null || target is null)
            {
                Error(PlcopenLdReader.CodeBlockIncomplete,
                    $"MOVE block (localId {localId}) is missing the {(source is null ? "IN" : "OUT")} expression; it was skipped.");
                return;
            }

            AddNode(localId, new Move { Id = IrId(localId), Source = source, Target = target }, PowerSources(pins, "EN"), element);
        }

        private void AddArithmetic(long localId, string type, Dictionary<string, List<long>> pins, XElement element)
        {
            var operandA = FirstExpression(pins, "IN1");
            var operandB = FirstExpression(pins, "IN2");
            var target = OutTarget(localId, "OUT");
            if (operandA is null || operandB is null || target is null)
            {
                Error(PlcopenLdReader.CodeBlockIncomplete,
                    $"Arithmetic block '{type}' (localId {localId}) is missing an IN1/IN2/OUT expression; it was skipped.");
                return;
            }

            AddNode(localId, new Arithmetic
            {
                Id = IrId(localId),
                Operator = type,
                OperandA = operandA,
                OperandB = operandB,
                Target = target
            }, PowerSources(pins, "EN"), element);
        }

        private void AddNode(long localId, LadderElement element, List<long> sources, XElement sourceElement)
        {
            _nodes.Add(new Node
            {
                LocalId = localId,
                IrId = element.Id,
                Element = element,
                Sources = sources,
                Y = Position(sourceElement)?.Y
            });
            _map[localId] = element.Id;
        }

        // ---- networks --------------------------------------------------------------------------------------------

        private List<LadderNetwork> BuildNetworks()
        {
            var nodeByLocalId = _nodes.ToDictionary(n => n.LocalId);
            var drafts = new List<Draft>();

            if (_nodes.Count == 0)
            {
                AttachComments(drafts);
                return new List<LadderNetwork>();
            }

            var parent = _nodes.ToDictionary(n => n.LocalId, n => n.LocalId);

            long Find(long id)
            {
                while (parent[id] != id)
                {
                    parent[id] = parent[parent[id]];
                    id = parent[id];
                }
                return id;
            }

            foreach (var node in _nodes)
                foreach (var source in node.Sources)
                    if (parent.ContainsKey(source))
                    {
                        var a = Find(node.LocalId);
                        var b = Find(source);
                        if (a != b) parent[b] = a;
                    }

            var groups = _nodes
                .GroupBy(n => Find(n.LocalId))
                .Select(g => g.OrderBy(n => n.LocalId).ToList())
                .OrderBy(g => g[0].LocalId)
                .ToList();

            if (_leftRailIds.Count > 0)
                Info(PlcopenLdReader.CodeSharedRails,
                    $"The POU-wide shared power rail(s) (localId {string.Join(", ", _leftRailIds.OrderBy(id => id))}) were re-materialised as one left/right rail pair inside each of the {groups.Count} IR network(s).");

            for (var index = 0; index < groups.Count; index++)
            {
                var group = groups[index];
                var networkId = "NET_" + (index + 1).ToString(CultureInfo.InvariantCulture);
                var elements = new List<LadderElement> { PowerRailLeft.Create(), PowerRailRight.Create() };
                var connections = new List<LadderConnection>();

                foreach (var node in group)
                {
                    elements.Add(node.Element);

                    var seen = new HashSet<long>();
                    foreach (var source in node.Sources)
                    {
                        if (!seen.Add(source)) continue;

                        if (nodeByLocalId.TryGetValue(source, out var upstream))
                        {
                            connections.Add(new LadderConnection(upstream.IrId, LadderElement.OutPort, node.IrId, LadderElement.InPort));
                        }
                        else if (_leftRailIds.Contains(source))
                        {
                            connections.Add(new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, node.IrId, LadderElement.InPort));
                        }
                        else
                        {
                            Warn(PlcopenLdReader.CodeEdgeNotRepresentable,
                                $"Connection {source} → {node.IrId} was dropped: the source is not a contact, coil or block read into the IR.",
                                networkId, node.IrId);
                        }
                    }

                    if (node.Sources.Count == 0)
                        Warn(PlcopenLdReader.CodeUnfedElement,
                            $"Element {node.IrId} ({LadderIrSchema.KindOf(node.Element)}) has no incoming connection, so nothing feeds its In port.",
                            networkId, node.IrId);
                }

                if (HasCycle(group, nodeByLocalId))
                    Warn(PlcopenLdReader.CodePowerFlowCycle,
                        $"Network '{networkId}' contains a cycle in the power flow (rung feedback). The edges were kept, but a PLCopen importer or compiler will normally reject them.",
                        networkId);

                drafts.Add(new Draft
                {
                    Id = networkId,
                    Elements = elements,
                    Connections = connections,
                    MinY = group.Select(n => n.Y).Min()
                });
            }

            AttachComments(drafts);
            return drafts
                .Select(d => new LadderNetwork(d.Id, d.Title, d.Comment, d.Elements, d.Connections, []))
                .ToList();
        }

        private static bool HasCycle(List<Node> group, Dictionary<long, Node> nodeByLocalId)
        {
            var indegree = group.ToDictionary(n => n.LocalId, _ => 0);
            var outgoing = group.ToDictionary(n => n.LocalId, _ => new List<long>());

            foreach (var node in group)
                foreach (var source in node.Sources.Distinct())
                    if (nodeByLocalId.ContainsKey(source))
                    {
                        indegree[node.LocalId]++;
                        outgoing[source].Add(node.LocalId);
                    }

            var queue = new Queue<long>(indegree.Where(pair => pair.Value == 0).Select(pair => pair.Key));
            var visited = 0;
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                visited++;
                foreach (var next in outgoing[current])
                    if (--indegree[next] == 0) queue.Enqueue(next);
            }

            return visited < group.Count;
        }

        /// <summary>
        /// Attaches comment boxes to networks by Y position: the writer places a network's header box above the network's
        /// elements, so a box belongs to the first network whose topmost element is below it.
        /// </summary>
        private void AttachComments(List<Draft> drafts)
        {
            if (_comments.Count == 0) return;

            if (drafts.Count == 0)
            {
                Warn(PlcopenLdReader.CodeOrphanComment,
                    $"{_comments.Count} comment box(es) could not be attached to a network: the LD body contains no contacts, coils or blocks. They were dropped.");
                return;
            }

            var ordered = drafts.Where(d => d.MinY is not null).OrderBy(d => d.MinY).ThenBy(d => d.Id, StringComparer.Ordinal).ToList();
            var fallback = ordered.Count > 0 ? ordered : drafts;

            var attached = new Dictionary<Draft, List<CommentBox>>();
            foreach (var box in _comments)
            {
                var target = fallback[0];
                if (box.Y is { } y)
                    target = ordered.FirstOrDefault(d => d.MinY > y) ?? fallback[^1];

                if (!attached.TryGetValue(target, out var list)) attached[target] = list = new List<CommentBox>();
                list.Add(box);
            }

            foreach (var (draft, boxes) in attached)
            {
                var sorted = boxes.OrderBy(b => b.Y ?? int.MaxValue).ThenBy(b => b.LocalId).ToList();
                SplitHeader(sorted[0].Text, out var title, out var comment);
                draft.Title = title;
                draft.Comment = comment;

                for (var index = 1; index < sorted.Count; index++)
                {
                    var box = sorted[index];
                    var id = IrId(box.LocalId);
                    _map[box.LocalId] = id;
                    draft.Elements.Add(new RungComment { Id = id, Text = box.Text });
                }
            }
        }

        private static void SplitHeader(string text, out string? title, out string? comment)
        {
            var at = text.IndexOf(PlcopenLdReader.HeaderSeparator, StringComparison.Ordinal);
            if (at > 0 && at + PlcopenLdReader.HeaderSeparator.Length < text.Length)
            {
                title = text[..at].Trim();
                comment = text[(at + PlcopenLdReader.HeaderSeparator.Length)..].Trim();
                return;
            }

            title = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            comment = null;
        }

        private void ReportUnusedAuxiliaries()
        {
            var referenced = new HashSet<long>();
            foreach (var element in _body.Values)
                foreach (var connection in element.Descendants(_ns + "connection"))
                    if (long.TryParse((string?)connection.Attribute("refLocalId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                        referenced.Add(id);

            var unused = new List<long>();
            unused.AddRange(_inVariables.Keys.Where(id => !referenced.Contains(id)));

            foreach (var (localId, variable) in _outVariables)
            {
                if (variable.SourceId is { } source && (IsPowerNode(source) || _foldedBlocks.Contains(source))) continue;
                unused.Add(localId);
            }

            if (unused.Count == 0) return;

            var listed = string.Join(", ", unused.OrderBy(id => id).Take(8).Select(id => id.ToString(CultureInfo.InvariantCulture)));
            Info(PlcopenLdReader.CodeUnusedAuxiliary,
                $"{unused.Count} inVariable/outVariable element(s) are not read by any element that mapped to the IR and were ignored (localId {listed}{(unused.Count > 8 ? ", …" : string.Empty)}).");
        }

        // ---- helpers ---------------------------------------------------------------------------------------------

        private string IrId(long localId) => "X" + localId.ToString(CultureInfo.InvariantCulture);

        private bool IsPowerNode(long localId) =>
            _body.TryGetValue(localId, out var element)
            && element.Name.LocalName is "contact" or "coil" or "block"
            && !_foldedBlocks.Contains(localId);

        private static bool IsTrue(string? value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

        private static bool IsComparisonOperator(string value) => Compare.Operators.Contains(value, StringComparer.OrdinalIgnoreCase);

        private static string? Expression(XElement element) =>
            element.Element(element.Name.Namespace + "expression")?.Value;

        private static (int X, int Y)? Position(XElement element)
        {
            var position = element.Element(element.Name.Namespace + "position");
            if (position is null) return null;
            if (!int.TryParse((string?)position.Attribute("y"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var y)) return null;
            _ = int.TryParse((string?)position.Attribute("x"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var x);
            return (x, y);
        }

        /// <summary>Name inside the element's own namespace, so a non-TC6_0201 document still resolves its children.</summary>
        private static string? VariableOf(XElement element)
        {
            var variable = element.Element(element.Name.Namespace + "variable")?.Value?.Trim();
            return string.IsNullOrEmpty(variable) ? null : variable;
        }

        private Dictionary<string, List<long>> BlockPins(XElement block, long localId)
        {
            var pins = new Dictionary<string, List<long>>(StringComparer.Ordinal);
            var inputs = block.Element(_ns + "inputVariables");
            if (inputs is null) return pins;

            foreach (var variable in inputs.Elements(_ns + "variable"))
            {
                var formal = ((string?)variable.Attribute("formalParameter"))?.Trim();
                if (string.IsNullOrEmpty(formal)) continue;
                pins.TryAdd(formal!, RefIds(variable.Element(_ns + "connectionPointIn"), localId));
            }

            return pins;
        }

        /// <summary>
        /// Inbound references of a contact/coil. They are NOT filtered here: anything that is not a power-flow element is
        /// reported by the network builder (BD-PLCOPEN-120) instead of disappearing silently.
        /// </summary>
        private List<long> PowerSources(XElement element, long owner) => RefIds(element.Element(_ns + "connectionPointIn"), owner);

        /// <summary>References of one block pin; only the EN/IN/CU/CD entry pins are ever asked for.</summary>
        private List<long> PowerSources(IReadOnlyDictionary<string, List<long>> pins, string formal) =>
            pins.TryGetValue(formal, out var refs) ? refs.ToList() : new List<long>();

        /// <summary>Reads <c>connectionPointIn/connection/@refLocalId</c>; unreadable or unknown targets are reported and dropped.</summary>
        private List<long> RefIds(XElement? connectionPointIn, long owner)
        {
            var result = new List<long>();
            if (connectionPointIn is null) return result;

            foreach (var connection in connectionPointIn.Elements(_ns + "connection"))
            {
                var raw = (string?)connection.Attribute("refLocalId");
                if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                {
                    Warn(PlcopenLdReader.CodeUnknownReference,
                        $"A <connection> of LD body element {owner} has no readable refLocalId ('{raw}'); the edge was dropped.");
                    continue;
                }

                if (!_body.ContainsKey(id))
                {
                    Warn(PlcopenLdReader.CodeUnknownReference,
                        $"A <connection> of LD body element {owner} references localId {id}, which is not in the LD body; the edge was dropped.");
                    continue;
                }

                result.Add(id);
            }

            return result;
        }

        private string? FirstExpression(Dictionary<string, List<long>> pins, string formal)
        {
            if (!pins.TryGetValue(formal, out var refs)) return null;
            return FirstExpression(refs);
        }

        private string? FirstExpression(List<long> refs)
        {
            foreach (var id in refs)
                if (_inVariables.TryGetValue(id, out var expression) && expression.Length > 0)
                    return expression;
            return null;
        }

        private string? OutTarget(long blockLocalId, string formalParameter)
        {
            foreach (var variable in _outVariables.Values)
            {
                if (variable.SourceId != blockLocalId) continue;
                if (!string.Equals(variable.FormalParameter, formalParameter, StringComparison.OrdinalIgnoreCase)) continue;
                if (variable.Expression.Length == 0) continue;
                return variable.Expression;
            }

            return null;
        }

        // ---- diagnostics -----------------------------------------------------------------------------------------

        private PlcopenReadResult Fail(string code, string message)
        {
            Error(code, message);
            return new PlcopenReadResult(
                new LadderProgram(_programId, null, []),
                _pouName,
                _variables,
                _diagnostics,
                _map);
        }

        private void Info(string code, string message, string? networkId = null, string? elementId = null) =>
            _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, code, message, networkId, elementId));

        private void Warn(string code, string message, string? networkId = null, string? elementId = null) =>
            _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, code, message, networkId, elementId));

        private void Error(string code, string message, string? networkId = null, string? elementId = null) =>
            _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, code, message, networkId, elementId));
    }
}
