using System.Globalization;
using System.Text;

namespace PlcMcp.Engineering.Ladder.Rendering;

/// <summary>
/// How the IR element kinds map onto drawing primitives. Shared by <see cref="LadderSvgSimplifiedLayout"/>
/// (which needs a box size per kind) and <see cref="LadderSvgRenderer"/> (which needs a shape per kind).
/// All members work on the IR discriminator string (<see cref="LadderIrSchema.KindOf"/>) so that a renderer
/// fed a <see cref="LadderRenderModel"/> from any layout engine needs no IR objects at all.
/// </summary>
public static class LadderSvgKinds
{
    public static bool IsRail(string? kind) => kind is nameof(PowerRailLeft) or nameof(PowerRailRight);

    public static bool IsLeftRail(string? kind) => kind == nameof(PowerRailLeft);

    public static bool IsRightRail(string? kind) => kind == nameof(PowerRailRight);

    /// <summary>In -> Out elements drawn as a contact symbol (the <see cref="Compare"/> element is drawn as a box).</summary>
    public static bool IsContact(string? kind) => kind is
        nameof(NormallyOpenContact) or nameof(NormallyClosedContact) or nameof(PositiveEdgeContact) or nameof(NegativeEdgeContact);

    /// <summary>In-only elements drawn as a coil symbol.</summary>
    public static bool IsCoil(string? kind) => kind is
        nameof(OutputCoil) or nameof(SetCoil) or nameof(ResetCoil) or nameof(NegatedCoil);

    /// <summary>Elements drawn as a rectangular function-block box.</summary>
    public static bool IsBlock(string? kind) => kind is
        nameof(Compare) or nameof(Move) or nameof(Arithmetic) or nameof(FunctionBlockCall) or nameof(VendorInstruction) or
        nameof(TimerOn) or nameof(TimerOff) or nameof(TimerPulse) or
        nameof(CounterUp) or nameof(CounterDown) or nameof(CounterUpDown);

    /// <summary>In-only non-coil elements: the rung path ends here, so the drawing adds a stub to the right rail.</summary>
    public static bool IsTerminal(string? kind) => IsCoil(kind) || (IsBlock(kind) && kind != nameof(Compare));

    public static bool IsComment(string? kind) => kind == nameof(RungComment);

    /// <summary>Coil qualifier drawn inside the coil symbol: <c>S</c>, <c>R</c>, or <c>null</c> for a plain / negated coil.</summary>
    public static string? CoilQualifier(string? kind) => kind switch
    {
        nameof(SetCoil) => "S",
        nameof(ResetCoil) => "R",
        _ => null
    };
}

/// <summary>
/// Styling and id options of <see cref="LadderSvgRenderer"/>. Every value has a fixed default; nothing is read from the
/// clock, the environment, a random generator or a Guid, so rendering the same model twice produces the same bytes.
/// </summary>
public sealed record LadderSvgOptions
{
    public static LadderSvgOptions Default { get; } = new();

    /// <summary>Prefix of every generated SVG element id (<c>{prefix}-{networkId}-{elementId}</c>).</summary>
    public string IdPrefix { get; init; } = "ld";

    public string FontFamily { get; init; } = "Segoe UI, Arial, Helvetica, sans-serif";

    public double FontSize { get; init; } = 12;

    public double SmallFontSize { get; init; } = 9;

    public string StrokeColor { get; init; } = "#1f2933";

    public string TextColor { get; init; } = "#1f2933";

    /// <summary>Colour of the two power rails (drawn thicker than wires).</summary>
    public string RailColor { get; init; } = "#0f172a";

    public string BlockFillColor { get; init; } = "#f8fafc";

    public string BackgroundColor { get; init; } = "#ffffff";

    public bool IncludeBackground { get; init; } = true;

    public double StrokeWidth { get; init; } = 1.5;

    /// <summary>Vertical gap between two stacked networks in the document.</summary>
    public double NetworkGap { get; init; } = 12;
}

/// <summary>
/// Deterministic, dependency-free Ladder Diagram to SVG renderer.
/// <list type="bullet">
/// <item>Accepts either the IR (<see cref="Render(LadderProgram, LadderSvgOptions?)"/>, which first runs the built-in
/// <see cref="LadderSvgSimplifiedLayout"/>) or an already laid out <see cref="LadderRenderModel"/> produced by another
/// layout engine (for example the shared one that owns <see cref="LadderRenderModel"/>).</item>
/// <item>Draws both power rails, contacts (NO / NC / rising / falling edge), coils (plain / set / reset / negated),
/// function-block boxes (timers, counters, MOVE, arithmetic, FB calls, vendor instructions, comparisons), the connecting
/// orthogonal polylines and every element's text label.</item>
/// <item>A network's title is painted at the network-local baseline y = <see cref="NetworkTitleBaseline"/> and its
/// comment at <see cref="NetworkCommentBaseline"/>. A layout engine must therefore keep rung content below them — the
/// shared one reserves <see cref="PlcMcp.Engineering.Ladder.Layout.LadderGridLayout.HeaderHeight"/> pixels for it, and
/// <see cref="LadderSvgSimplifiedLayout"/> bakes the same room into its model.</item>
/// <item>No randomness, no clock, no Guid, no environment lookup, invariant-culture number formatting and no dependence on
/// hash order: identical input always yields an identical string.</item>
/// <item>Non-finite geometry (NaN / Infinity) coming from a third-party model is coerced to 0 so the output is always
/// parseable XML.</item>
/// </list>
/// </summary>
public static class LadderSvgRenderer
{
    public const string SvgNamespace = "http://www.w3.org/2000/svg";

    /// <summary>Network-local y of the title baseline. Layout engines must keep rung content below it.</summary>
    public const double NetworkTitleBaseline = 18;

    /// <summary>Network-local y of the comment baseline. Layout engines must keep rung content below it.</summary>
    public const double NetworkCommentBaseline = 34;

    /// <summary>Minimum canvas size so that an empty program still produces a usable image.</summary>
    private const double MinCanvasWidth = 160;

    private const double MinCanvasHeight = 64;

    /// <summary>Renders a ladder program with the built-in simplified layout.</summary>
    public static string Render(LadderProgram program, LadderSvgOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        return Render(LadderSvgSimplifiedLayout.Layout(program), options);
    }

    /// <summary>Renders an already laid out model. This is the entry point the shared layout engine should call.</summary>
    public static string Render(LadderRenderModel model, LadderSvgOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var svg = options ?? LadderSvgOptions.Default;
        var networks = model.Networks ?? [];

        var width = 0d;
        var height = 0d;
        for (var i = 0; i < networks.Count; i++)
        {
            var network = networks[i];
            if (network is null) continue;
            width = Math.Max(width, Finite(network.Width));
            height += Finite(network.Height);
            if (i < networks.Count - 1) height += Finite(svg.NetworkGap);
        }

        width = Math.Max(width, MinCanvasWidth);
        height = Math.Max(height, MinCanvasHeight);

        var sb = new StringBuilder(4096);
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
        sb.Append("<svg xmlns=\"").Append(SvgNamespace)
            .Append("\" version=\"1.1\" width=\"").Append(Fmt(width))
            .Append("\" height=\"").Append(Fmt(height))
            .Append("\" viewBox=\"0 0 ").Append(Fmt(width)).Append(' ').Append(Fmt(height))
            .Append("\" role=\"img\" aria-label=\"").Append(Esc(AriaLabel(model))).Append("\">\n");
        sb.Append("  <title>").Append(Esc(model.Title ?? model.ProgramId ?? string.Empty)).Append("</title>\n");
        sb.Append("  <desc>Generated by LadderSvgRenderer from ladder IR ")
            .Append(Esc(LadderIrSchema.Version)).Append("; deterministic output.</desc>\n");

        if (svg.IncludeBackground)
        {
            sb.Append("  <rect class=\"ladder-background\" x=\"0\" y=\"0\" width=\"").Append(Fmt(width))
                .Append("\" height=\"").Append(Fmt(height)).Append("\" fill=\"").Append(Esc(svg.BackgroundColor))
                .Append("\" stroke=\"none\" />\n");
        }

        var offsetY = 0d;
        for (var i = 0; i < networks.Count; i++)
        {
            var network = networks[i];
            if (network is null) continue;
            AppendNetwork(sb, network, svg, offsetY);
            offsetY += Finite(network.Height) + Finite(svg.NetworkGap);
        }

        sb.Append("</svg>\n");
        return sb.ToString();
    }

    private static string AriaLabel(LadderRenderModel model)
    {
        var name = model.Title ?? model.ProgramId;
        return string.IsNullOrWhiteSpace(name) ? "Ladder diagram" : "Ladder diagram " + name;
    }

    // ---- Networks ---------------------------------------------------------------------------

    private static void AppendNetwork(StringBuilder sb, RenderedNetwork network, LadderSvgOptions options, double offsetY)
    {
        var networkId = network.NetworkId ?? string.Empty;
        sb.Append("  <g class=\"ladder-network\" id=\"").Append(options.IdPrefix).Append('-').Append(SafeIdPart(networkId))
            .Append("\" data-network-id=\"").Append(Esc(networkId))
            .Append("\" transform=\"translate(0,").Append(Fmt(offsetY)).Append(")\">\n");

        if (!string.IsNullOrWhiteSpace(network.Title))
        {
            AppendText(sb, LadderRenderModel.LeftMargin, NetworkTitleBaseline, network.Title, "start", options.FontSize,
                "ladder-network-title", options);
        }

        if (!string.IsNullOrWhiteSpace(network.Comment))
        {
            AppendText(sb, LadderRenderModel.LeftMargin, NetworkCommentBaseline, network.Comment, "start", options.SmallFontSize + 1,
                "ladder-network-comment", options, italic: true);
        }

        sb.Append("    <g class=\"ladder-wires\">\n");
        foreach (var wire in network.Wires ?? [])
        {
            if (wire is null) continue;
            AppendWire(sb, wire, options);
        }
        sb.Append("    </g>\n");

        sb.Append("    <g class=\"ladder-elements\">\n");
        var usedIds = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var element in network.Elements ?? [])
        {
            if (element is null) continue;
            var elementId = element.Id ?? string.Empty;
            var groupId = options.IdPrefix + "-" + SafeIdPart(networkId) + "-" + SafeIdPart(elementId);

            // Duplicate IR ids would produce duplicate SVG ids; disambiguate deterministically in document order.
            if (usedIds.TryGetValue(groupId, out var seen))
            {
                usedIds[groupId] = seen + 1;
                groupId = groupId + "-" + (seen + 1).ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                usedIds[groupId] = 0;
            }

            AppendElement(sb, element, options, groupId);
        }
        sb.Append("    </g>\n");

        sb.Append("  </g>\n");
    }

    // ---- Wires ------------------------------------------------------------------------------

    private static void AppendWire(StringBuilder sb, RenderedWire wire, LadderSvgOptions options)
    {
        var points = wire.Points ?? [];
        if (points.Count == 0) return;

        sb.Append("      <polyline class=\"ladder-wire\" points=\"");
        for (var i = 0; i < points.Count; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(Fmt(points[i].X)).Append(',').Append(Fmt(points[i].Y));
        }
        sb.Append("\" fill=\"none\" stroke=\"").Append(Esc(options.StrokeColor))
            .Append("\" stroke-width=\"").Append(Fmt(options.StrokeWidth))
            .Append("\" stroke-linecap=\"round\" stroke-linejoin=\"round\"");

        var label = wire.Label;
        if (!string.IsNullOrEmpty(label))
        {
            sb.Append(" data-label=\"").Append(Esc(label)).Append("\" />\n");
            AppendText(sb, points[0].X, points[0].Y - 4, label, "middle", options.SmallFontSize, "ladder-wire-label",
                options);
            return;
        }

        sb.Append(" />\n");
    }

    // ---- Elements ---------------------------------------------------------------------------

    private static void AppendElement(StringBuilder sb, RenderedElement element, LadderSvgOptions options, string groupId)
    {
        var kind = element.Kind ?? string.Empty;
        sb.Append("      <g class=\"ladder-element kind-").Append(SafeIdPart(kind)).Append("\" id=\"").Append(groupId)
            .Append('"');
        sb.Append(" data-element-id=\"").Append(Esc(element.Id ?? string.Empty)).Append('"');
        sb.Append(" data-kind=\"").Append(Esc(kind)).Append('"');
        if (element.SourceRequirementIds is { Count: > 0 })
        {
            sb.Append(" data-requirements=\"").Append(Esc(string.Join(" ", element.SourceRequirementIds))).Append('"');
        }
        sb.Append(">\n");

        var x = Finite(element.X);
        var y = Finite(element.Y);
        var width = Finite(element.Width);
        var height = Finite(element.Height);

        if (LadderSvgKinds.IsRail(kind))
        {
            AppendRail(sb, x, y, width, height, element, options);
        }
        else if (LadderSvgKinds.IsContact(kind))
        {
            AppendContact(sb, kind, x, y, width, height, element, options);
        }
        else if (LadderSvgKinds.IsCoil(kind))
        {
            AppendCoil(sb, kind, x, y, width, height, element, options);
        }
        else if (LadderSvgKinds.IsComment(kind))
        {
            var cy = y + height / 2;
            AppendText(sb, x, cy + options.FontSize * 0.35, element.Label, "start", options.FontSize,
                "ladder-comment", options, italic: true);
        }
        else
        {
            AppendBlock(sb, x, y, width, height, element, options);
        }

        sb.Append("      </g>\n");
    }

    private static void AppendRail(StringBuilder sb, double x, double y, double width, double height,
        RenderedElement element, LadderSvgOptions options)
    {
        var lineX = x + width / 2;
        AppendLine(sb, lineX, y, lineX, y + height, "ladder-rail", options, options.RailColor,
            options.StrokeWidth * 1.5);
        if (!string.IsNullOrEmpty(element.Label))
        {
            AppendText(sb, lineX, y - 6, element.Label, "middle", options.SmallFontSize, "ladder-rail-label", options);
        }
    }

    private static void AppendContact(StringBuilder sb, string kind, double x, double y, double width, double height,
        RenderedElement element, LadderSvgOptions options)
    {
        var cy = y + height / 2;
        var leftBar = x + width * 0.3;
        var rightBar = x + width * 0.7;
        var barTop = cy - height * 0.4;
        var barBottom = cy + height * 0.4;

        AppendLine(sb, x, cy, leftBar, cy, "ladder-lead", options);
        AppendLine(sb, leftBar, barTop, leftBar, barBottom, "ladder-contact-bar", options);
        AppendLine(sb, rightBar, barTop, rightBar, barBottom, "ladder-contact-bar", options);
        AppendLine(sb, rightBar, cy, x + width, cy, "ladder-lead", options);

        if (kind == nameof(NormallyClosedContact))
        {
            AppendLine(sb, leftBar - 2, barBottom + 2, rightBar + 2, barTop - 2, "ladder-contact-slash", options);
        }
        else if (kind is nameof(PositiveEdgeContact) or nameof(NegativeEdgeContact))
        {
            var marker = kind == nameof(PositiveEdgeContact) ? "P" : "N";
            AppendText(sb, x + width / 2, cy + options.SmallFontSize * 0.35, marker, "middle", options.SmallFontSize,
                "ladder-contact-edge", options);
        }

        AppendElementLabels(sb, x, y, width, height, element, options);
    }

    private static void AppendCoil(StringBuilder sb, string kind, double x, double y, double width, double height,
        RenderedElement element, LadderSvgOptions options)
    {
        var cx = x + width / 2;
        var cy = y + height / 2;
        var radius = Math.Max(3, Math.Min(width, height) * 0.3);

        AppendLine(sb, x, cy, cx - radius, cy, "ladder-lead", options);
        AppendLine(sb, cx + radius, cy, x + width, cy, "ladder-lead", options);
        sb.Append("        <circle class=\"ladder-coil\" cx=\"").Append(Fmt(cx)).Append("\" cy=\"").Append(Fmt(cy))
            .Append("\" r=\"").Append(Fmt(radius)).Append("\" fill=\"none\" stroke=\"")
            .Append(Esc(options.StrokeColor))
            .Append("\" stroke-width=\"").Append(Fmt(options.StrokeWidth)).Append("\" />\n");

        var qualifier = LadderSvgKinds.CoilQualifier(kind);
        if (qualifier is not null)
        {
            AppendText(sb, cx, cy + options.SmallFontSize * 0.35, qualifier, "middle", options.SmallFontSize,
                "ladder-coil-qualifier", options);
        }
        else if (kind == nameof(NegatedCoil))
        {
            AppendLine(sb, cx - radius * 1.2, cy + radius * 1.2, cx + radius * 1.2, cy - radius * 1.2,
                "ladder-coil-negation", options);
        }

        AppendElementLabels(sb, x, y, width, height, element, options);
    }

    private static void AppendBlock(StringBuilder sb, double x, double y, double width, double height,
        RenderedElement element, LadderSvgOptions options)
    {
        sb.Append("        <rect class=\"ladder-block\" x=\"").Append(Fmt(x)).Append("\" y=\"").Append(Fmt(y))
            .Append("\" width=\"").Append(Fmt(width)).Append("\" height=\"").Append(Fmt(height))
            .Append("\" rx=\"3\" ry=\"3\" fill=\"").Append(Esc(options.BlockFillColor))
            .Append("\" stroke=\"").Append(Esc(options.StrokeColor))
            .Append("\" stroke-width=\"").Append(Fmt(options.StrokeWidth)).Append("\" />\n");

        AppendText(sb, x + width / 2, y + height * 0.45, element.Label, "middle", Math.Max(6, options.FontSize - 1),
            "ladder-block-label", options);
        if (!string.IsNullOrEmpty(element.SubLabel))
        {
            AppendText(sb, x + width / 2, y + height * 0.85, element.SubLabel, "middle", options.SmallFontSize,
                "ladder-block-sublabel", options);
        }
    }

    private static void AppendElementLabels(StringBuilder sb, double x, double y, double width, double height,
        RenderedElement element, LadderSvgOptions options)
    {
        if (!string.IsNullOrEmpty(element.Label))
        {
            AppendText(sb, x + width / 2, y - 6, element.Label, "middle", options.FontSize, "ladder-label", options);
        }

        if (!string.IsNullOrEmpty(element.SubLabel))
        {
            AppendText(sb, x + width / 2, y + height + options.SmallFontSize + 3, element.SubLabel, "middle",
                options.SmallFontSize, "ladder-sublabel", options, italic: true);
        }
    }

    // ---- Primitives -------------------------------------------------------------------------

    private static void AppendLine(StringBuilder sb, double x1, double y1, double x2, double y2, string cssClass,
        LadderSvgOptions options, string? stroke = null, double? strokeWidth = null)
    {
        sb.Append("        <line class=\"").Append(cssClass).Append("\" x1=\"").Append(Fmt(x1))
            .Append("\" y1=\"").Append(Fmt(y1)).Append("\" x2=\"").Append(Fmt(x2)).Append("\" y2=\"").Append(Fmt(y2))
            .Append("\" stroke=\"").Append(Esc(stroke ?? options.StrokeColor))
            .Append("\" stroke-width=\"").Append(Fmt(strokeWidth ?? options.StrokeWidth))
            .Append("\" stroke-linecap=\"round\" />\n");
    }

    private static void AppendText(StringBuilder sb, double x, double y, string? text, string anchor, double fontSize,
        string cssClass, LadderSvgOptions options, bool italic = false, string? color = null)
    {
        sb.Append("        <text class=\"").Append(cssClass).Append("\" x=\"").Append(Fmt(x))
            .Append("\" y=\"").Append(Fmt(y))
            .Append("\" font-family=\"").Append(Esc(options.FontFamily))
            .Append("\" font-size=\"").Append(Fmt(fontSize))
            .Append("\" fill=\"").Append(Esc(color ?? options.TextColor))
            .Append("\" text-anchor=\"").Append(Esc(anchor)).Append('"');
        if (italic) sb.Append(" font-style=\"italic\"");
        sb.Append('>').Append(Esc(text ?? string.Empty)).Append("</text>\n");
    }

    // ---- Formatting / escaping --------------------------------------------------------------

    /// <summary>Coerces NaN and Infinity to 0 so that a broken model can never emit an invalid SVG number.</summary>
    private static double Finite(double value) => double.IsFinite(value) ? value : 0d;

    /// <summary>Invariant-culture, rounded, never <c>NaN</c> / <c>Infinity</c> / <c>-0</c>.</summary>
    private static string Fmt(double value)
    {
        var rounded = Math.Round(Finite(value), 2, MidpointRounding.AwayFromZero);
        if (rounded == 0d) rounded = 0d; // normalise -0
        return rounded.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static string Esc(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var sb = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                default:
                    // Control characters are illegal in XML 1.0; drop them instead of producing unparseable output.
                    if (c < 0x20 && c != '\t' && c != '\n' && c != '\r') break;
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Turns an arbitrary IR id into a legal XML/HTML id fragment (letters, digits, '-', '_', '.').</summary>
    private static string SafeIdPart(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "_";
        var sb = new StringBuilder(value.Length + 1);
        foreach (var c in value)
        {
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-');
        }
        if (!(char.IsLetter(sb[0]) || sb[0] is '_' or '-')) sb.Insert(0, 'n');
        return sb.ToString();
    }
}
