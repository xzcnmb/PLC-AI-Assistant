using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;

namespace PlcMcp.Engineering.Plcopen;

/// <summary>
/// Converts the documented, checked BOOL/terminal-TON Ladder IR subset to vendor-neutral
/// PLCopen TC6 v2.01 LD. Does not invoke an IDE, compile, import, download or operate a PLC.
/// </summary>
public sealed class PlcopenLdExporter
{
    private static readonly XNamespace Ns = PlcopenTc6Schema.Namespace;
    private static readonly XNamespace Xhtml = "http://www.w3.org/1999/xhtml";

    /// <summary>
    /// Fails closed: any invalid input, unsupported semantic or schema error returns diagnostics
    /// with null XML/SHA. Networks retain IR order; topological ties retain IR node order.
    /// The caller must not mutate the input graph or variable table during export.
    /// </summary>
    public PlcopenLdExportResult Export(LadderProgram? program, IReadOnlyList<EngineeringVariable>? variables, PlcopenLdExportOptions? options = null)
    {
        options ??= new();
        var validation = new PlcopenLdValidation();
        validation.Validate(program, variables, options);
        if (validation.HasErrors) return Failed(validation.Diagnostics);
        try
        {
            var document = Build(program!, validation, options);
            using var bytes = new MemoryStream();
            using (var writer = XmlWriter.Create(bytes, new XmlWriterSettings
            {
                Encoding = new UTF8Encoding(false), Indent = true, IndentChars = "  ",
                NewLineChars = "\n", NewLineHandling = NewLineHandling.Entitize, CloseOutput = false
            })) document.Save(writer);
            if (bytes.Length > PlcopenLdExportLimits.MaxXmlLength)
                return Failed(new[] { new EngineeringDiagnostic("E_PLCOPEN_LIMIT", "Serialized XML exceeds the UTF-8 output limit.", "xml") });
            string xml = Encoding.UTF8.GetString(bytes.ToArray());
            var diagnostics = PlcopenTc6Schema.Validate(xml);
            if (diagnostics.Count != 0) return Failed(diagnostics);
            string sha = Convert.ToHexString(SHA256.HashData(bytes.ToArray())).ToLowerInvariant();
            return new(true, xml, sha, true, Array.Empty<EngineeringDiagnostic>());
        }
        catch (Exception e) when (e is XmlException or ArgumentException)
        {
            return Failed(new[] { new EngineeringDiagnostic("E_PLCOPEN_XML", "Unable to serialize checked IR: " + e.Message, "xml") });
        }
    }

    private static PlcopenLdExportResult Failed(IReadOnlyList<EngineeringDiagnostic> diagnostics) => new(false, null, null, false, diagnostics.ToArray());

    private static XDocument Build(LadderProgram program, PlcopenLdValidation validation, PlcopenLdExportOptions options)
    {
        int localId = 0, timerNumber = 0;
        var takenNames = validation.Variables.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        takenNames.Add(options.PouName);
        var ld = E("LD");
        var timers = new List<PlcopenNode>();
        int networkY = 40, executionOrder = 0;
        foreach (var graph in validation.Graphs)
        {
            int headerId = ++localId;
            int rightX = 40 + (graph.Order.Where(n => n.Kind != LadderElementKind.PowerRailRight).Max(n => n.Depth) + 1) * 180;
            int commentY = networkY + 72 + graph.LaneCount * 104;
            foreach (var n in graph.Order)
            {
                if (PlcopenLdValidation.IsConductor(n.Kind)) continue;
                n.X = n.Kind == LadderElementKind.PowerRailRight ? rightX : 40 + n.Depth * 180;
                n.Y = networkY + 72 + n.Lane * 104;
                if (n.Kind == LadderElementKind.PowerRailLeft) n.X = 40;
                if (n.Kind == LadderElementKind.RungComment) { n.X = 40; n.Y = commentY; commentY += 80; }
                if (n.Kind == LadderElementKind.TimerOn)
                {
                    n.X -= 180;
                    n.LiteralId = ++localId;
                    n.Id = ++localId;
                    n.OutputId = ++localId;
                    do { n.InstanceName = "PlcMcpTon" + (++timerNumber).ToString("D4", CultureInfo.InvariantCulture); } while (!takenNames.Add(n.InstanceName));
                    timers.Add(n);
                }
                else n.Id = ++localId;
            }
            ld.Add(Comment(headerId, 40, networkY, rightX, 48,
                Join("Network: " + graph.Network.Id, graph.Network.Title, graph.Network.Comment)));
            foreach (var n in graph.Order)
            {
                if (PlcopenLdValidation.IsConductor(n.Kind)) continue;
                string description = NodeDescription(graph.Network.Id, n.Node);
                if (n.Kind == LadderElementKind.RungComment)
                { ld.Add(Comment(n.Id, n.X, n.Y, rightX, 64, description)); continue; }
                if (n.Kind == LadderElementKind.TimerOn)
                { AddTon(ld, n, description, ref executionOrder); continue; }
                string name = n.Kind switch
                {
                    LadderElementKind.PowerRailLeft => "leftPowerRail",
                    LadderElementKind.PowerRailRight => "rightPowerRail",
                    LadderElementKind.NormallyOpenContact or LadderElementKind.NormallyClosedContact => "contact",
                    _ => "coil"
                };
                var element = E(name, A("localId", n.Id), A("executionOrderId", ++executionOrder),
                    A("width", name is "leftPowerRail" or "rightPowerRail" ? 0 : 56),
                    A("height", name is "leftPowerRail" or "rightPowerRail" ? graph.LaneCount * 104 : 28), Position("position", n.X, n.Y));
                if (n.Kind == LadderElementKind.PowerRailLeft)
                    element.Add(E("connectionPointOut", A("formalParameter", "out"), Position("relPosition", 0, 14)));
                else if (n.Kind == LadderElementKind.PowerRailRight)
                {
                    foreach (var source in n.InputSources)
                        element.Add(InputPoint(0, source.OutputY - n.Y, n.X, source.OutputY, new[] { source }));
                }
                else
                {
                    element.Add(InputPoint(0, 14, n.X, n.Y + 14, n.InputSources), OutputPoint(56, 14), E("variable", n.Variable));
                    element.Add(A("negated", n.Kind == LadderElementKind.NormallyClosedContact ? "true" : "false"));
                    if (name == "coil")
                        element.Add(A("storage", n.Kind switch { LadderElementKind.SetCoil => "set", LadderElementKind.ResetCoil => "reset", _ => "none" }));
                }
                element.Add(Formatted("documentation", description));
                ld.Add(element);
            }
            networkY = commentY + 80;
        }
        var pouInterface = E("interface");
        foreach (var group in validation.Variables.Values.OrderBy(v => v.Direction).ThenBy(v => v.Retain).ThenBy(v => v.Symbol, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(v => v.Symbol, StringComparer.Ordinal).GroupBy(v => (v.Direction, v.Retain)))
        {
            string listName = group.Key.Direction switch
            {
                EngineeringVariableDirection.Input => "inputVars",
                EngineeringVariableDirection.Output => "outputVars",
                EngineeringVariableDirection.InOut => "inOutVars",
                _ => "localVars"
            };
            var list = E(listName, A("retain", group.Key.Retain ? "true" : "false"));
            foreach (var v in group)
            {
                var variable = E("variable", A("name", v.Symbol), E("type", E("BOOL")));
                if (v.InitialValue is { } initial)
                    variable.Add(E("initialValue", E("simpleValue", A("value", initial.GetBoolean() ? "true" : "false"))));
                variable.Add(Formatted("documentation", Join("Variable: " + v.Symbol, v.DisplayName, v.Description, v.Comment,
                    v.DeviceId is null ? null : "Device: " + v.DeviceId, "Safety classification (annotation): " + v.SafetyClassification, Trace(v.SourceRequirementIds))));
                list.Add(variable);
            }
            pouInterface.Add(list);
        }
        if (timers.Count != 0)
            pouInterface.Add(E("localVars", A("retain", "false"), A("nonretain", "true"), timers.Select(t =>
                E("variable", A("name", t.InstanceName!), E("type", E("derived", A("name", "TON"))),
                    Formatted("documentation", "Generated non-retained IEC TON instance for IR node " + t.Node.Id + ". Called each scan; no EN/ENO gating.")))));
        var body = E("body", ld, Formatted("documentation", BodyDescription(program, validation.Graphs)));
        string date = (options.CreationDateTime ?? DateTimeOffset.UnixEpoch).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
        // Preserve the readable epoch while retaining fractional precision for explicit timestamps.
        if (date.EndsWith(".0000000Z", StringComparison.Ordinal)) date = date[..^9] + "Z";
        return new XDocument(new XDeclaration("1.0", "utf-8", null),
            E("project", new XAttribute(XNamespace.Xmlns + "xhtml", Xhtml.NamespaceName),
                E("fileHeader", A("companyName", "PlcMcp"), A("productName", "PlcMcp offline LD exporter"), A("productVersion", "1.0"), A("creationDateTime", date),
                    A("contentDescription", "Vendor-neutral PLCopen LD; isVendorNative=false; vendorCompile=not_run")),
                E("contentHeader", A("name", program.ProgramId), E("coordinateInfo", new[] { "fbd", "ld", "sfc" }.Select(name => E(name, E("scaling", A("x", 1), A("y", 1)))))),
                E("types", E("dataTypes"), E("pous", E("pou", A("name", options.PouName), A("pouType", "program"), pouInterface, body))),
                E("instances", E("configurations"))));
    }

    private static void AddTon(XElement ld, PlcopenNode n, string description, ref int executionOrder)
    {
        // Standard IEC TON.IN is evaluated even when false. Adding an EN input here would
        // freeze the instance on a false rung and would be a semantic bug.
        ld.Add(E("inVariable", A("localId", n.LiteralId), A("executionOrderId", ++executionOrder), A("width", 112), A("height", 28),
            Position("position", n.X - 132, n.Y + 46), OutputPoint(112, 14),
            E("expression", "T#" + n.PresetMs.ToString(CultureInfo.InvariantCulture) + "ms")));
        ld.Add(E("block", A("localId", n.Id), A("executionOrderId", ++executionOrder), A("typeName", "TON"), A("instanceName", n.InstanceName!), A("width", 100), A("height", 80),
            Position("position", n.X, n.Y),
            E("inputVariables",
                E("variable", A("formalParameter", "IN"), InputPoint(0, 20, n.X, n.Y + 20, n.InputSources)),
                E("variable", A("formalParameter", "PT"), E("connectionPointIn", Position("relPosition", 0, 60), E("connection", A("refLocalId", n.LiteralId))))),
            E("inOutVariables"),
            E("outputVariables", E("variable", A("formalParameter", "Q"), OutputPoint(100, 20)), E("variable", A("formalParameter", "ET"), OutputPoint(100, 60))),
            Formatted("documentation", description + "\nNon-retentive IEC TON; Q written to " + n.Variable + " each scan. ET is intentionally unconnected.")));
        // The IR variable is a BOOL Q image, not a function-block instance. Write it explicitly;
        // downstream terminal-rail references resolve to this synthetic normal coil.
        ld.Add(E("coil", A("localId", n.OutputId), A("executionOrderId", ++executionOrder), A("width", 56), A("height", 28), A("negated", "false"), A("storage", "none"),
            Position("position", n.X + 160, n.Y + 6),
            E("connectionPointIn", Position("relPosition", 0, 14), E("connection", A("refLocalId", n.Id), A("formalParameter", "Q"))),
            OutputPoint(56, 14), E("variable", n.Variable), Formatted("documentation", "Q image writeback for " + n.Node.Id + ". " + Trace(n.Node.SourceRequirementIds))));
    }

    private static XElement InputPoint(int relativeX, int relativeY, int targetX, int targetY, IEnumerable<PlcopenNode> sources)
    {
        var input = E("connectionPointIn", Position("relPosition", relativeX, relativeY));
        int index = 0;
        foreach (var source in sources)
        {
            int turnX = targetX - 24 - 6 * index++;
            input.Add(E("connection", A("refLocalId", source.OutputLocalId),
                Position("position", targetX, targetY), Position("position", turnX, targetY),
                Position("position", turnX, source.OutputY), Position("position", source.OutputX, source.OutputY)));
        }
        return input;
    }

    private static string NodeDescription(string networkId, LadderNode node) => Join(
        "IR network: " + networkId + "; node: " + node.Id + "; kind: " + node.Kind, node.Comment, Trace(node.SourceRequirementIds));
    private static string BodyDescription(LadderProgram program, IEnumerable<PlcopenNetworkGraph> graphs)
    {
        var text = new StringBuilder("Program: ").Append(program.ProgramId).Append("\nisVendorNative=false; vendorCompile=not_run. No runtime configuration or physical mapping is generated.\n");
        foreach (var graph in graphs)
        {
            foreach (var n in graph.Order.Where(n => PlcopenLdValidation.IsConductor(n.Kind))) text.Append(NodeDescription(graph.Network.Id, n.Node)).Append('\n');
            foreach (var wire in graph.Network.Connections.OrderBy(w => w.Id, StringComparer.Ordinal))
                text.Append("IR wire: ").Append(graph.Network.Id).Append('/').Append(wire.Id).Append(' ').Append(wire.SourceNodeId).Append('.').Append(wire.SourcePortId)
                    .Append(" -> ").Append(wire.TargetNodeId).Append('.').Append(wire.TargetPortId).Append('\n');
        }
        return text.ToString();
    }
    private static string Trace(IReadOnlyList<string> ids) => ids.Count == 0 ? "" : "Requirements: " + string.Join(", ", ids.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal));
    private static string Join(params string?[] values) => string.Join("\n", values.Where(value => !string.IsNullOrEmpty(value)));
    private static XElement Comment(int id, int x, int y, int width, int height, string text) => E("comment", A("localId", id), A("width", width), A("height", height), Position("position", x, y), Formatted("content", text));
    private static XElement Formatted(string name, string text) => E(name, new XElement(Xhtml + "p", text));
    private static XElement OutputPoint(int x, int y) => E("connectionPointOut", Position("relPosition", x, y));
    private static XElement Position(string name, int x, int y) => E(name, A("x", x), A("y", y));
    private static XElement E(string name, params object?[] content) => new(Ns + name, content);
    private static XAttribute A(string name, object value) => new(name, value);
}
