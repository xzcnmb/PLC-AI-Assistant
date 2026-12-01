namespace PlcMcp.Engineering.Ladder;

/// <summary>
/// Geometry contract between the layout engine (producer) and the SVG renderer (consumer).
/// All coordinates are in pixels. A grid column is <see cref="ColumnWidth"/> and a grid row is <see cref="RowHeight"/>;
/// elements snap to grid cells, wires are orthogonal polylines through cell centres or rail lines.
/// <see cref="Width"/>/<see cref="Height"/> of a network define the viewBox; renderers must not assume a specific scale beyond these numbers.
/// </summary>
public sealed record LadderRenderModel(
    string ProgramId,
    string? Title,
    IReadOnlyList<RenderedNetwork> Networks)
{
    public const double ColumnWidth = 80;
    public const double RowHeight = 40;
    public const double LeftMargin = 8;
    public const double TopMargin = 8;
}

public sealed record RenderedNetwork(
    string NetworkId,
    string? Title,
    string? Comment,
    int RowCount,
    int ColumnCount,
    double Width,
    double Height,
    IReadOnlyList<RenderedElement> Elements,
    IReadOnlyList<RenderedWire> Wires,
    IReadOnlyList<string> SourceRequirementIds);

/// <summary>An element placed on the grid. <see cref="Kind"/> is the IR discriminator (<see cref="LadderIrSchema.KindOf"/>).</summary>
public sealed record RenderedElement(
    string Id,
    string Kind,
    double X,
    double Y,
    double Width,
    double Height,
    string Label,
    string? SubLabel,
    IReadOnlyList<string> SourceRequirementIds);

/// <summary>An orthogonal polyline wire. <see cref="Label"/> is optional (for example a block pin name).</summary>
public sealed record RenderedWire(IReadOnlyList<RenderPoint> Points, string? Label);

public readonly record struct RenderPoint(double X, double Y);
