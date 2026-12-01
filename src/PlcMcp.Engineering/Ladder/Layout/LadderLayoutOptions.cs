namespace PlcMcp.Engineering.Ladder.Layout;

/// <summary>
/// Options of <see cref="LadderGridLayout"/>. Defaults reproduce the grid declared by the render contract
/// (<see cref="LadderRenderModel.ColumnWidth"/>, <see cref="LadderRenderModel.RowHeight"/>,
/// <see cref="LadderRenderModel.LeftMargin"/>, <see cref="LadderRenderModel.TopMargin"/>), so a default layout is
/// grid-aligned with <see cref="LadderRenderModel"/>. All values are plain numbers: the layout never reads the clock,
/// process state or any random source, therefore two calls with equal options and equal IR always produce equal geometry.
/// </summary>
public sealed record LadderLayoutOptions
{
    /// <summary>Width of one grid column in pixels. Elements never span more than one column.</summary>
    public double CellWidth { get; init; } = LadderRenderModel.ColumnWidth;

    /// <summary>Height of one grid row in pixels. Parallel branches are stacked on separate rows.</summary>
    public double CellHeight { get; init; } = LadderRenderModel.RowHeight;

    /// <summary>Space left of the left power rail and right of the right power rail.</summary>
    public double MarginX { get; init; } = LadderRenderModel.LeftMargin;

    /// <summary>Space above the first row and below the last row.</summary>
    public double MarginY { get; init; } = LadderRenderModel.TopMargin;

    /// <summary>Width of an element rectangle (contact, coil, block). Clamped to <see cref="CellWidth"/>.</summary>
    public double ElementWidth { get; init; } = 64;

    /// <summary>Height of an element rectangle. Clamped to <see cref="CellHeight"/>, so rows never overlap.</summary>
    public double ElementHeight { get; init; } = 28;

    /// <summary>Width of the power-rail rectangles.</summary>
    public double RailWidth { get; init; } = 8;

    /// <summary>
    /// Emit <see cref="PowerRailLeft"/>/<see cref="PowerRailRight"/> as <see cref="RenderedElement"/>s. The rail
    /// columns are reserved either way, so hiding the rails never moves any other element.
    /// </summary>
    public bool IncludeRails { get; init; } = true;

    /// <summary>
    /// Hard cap on series depth. It bounds the column count for graphs the IR validator should have rejected
    /// (cycles, runaway forks) instead of letting the layout loop; elements past the cap keep the last column.
    /// </summary>
    public int MaxColumns { get; init; } = 64;

    /// <summary>
    /// Throws <see cref="ArgumentOutOfRangeException"/> for values that cannot describe a grid. Layout options are
    /// validated eagerly: <see cref="LadderGridLayout"/> never silently reinterprets them.
    /// </summary>
    public void Validate()
    {
        RequirePositive(CellWidth, nameof(CellWidth));
        RequirePositive(CellHeight, nameof(CellHeight));
        RequirePositive(ElementWidth, nameof(ElementWidth));
        RequirePositive(ElementHeight, nameof(ElementHeight));
        RequirePositive(RailWidth, nameof(RailWidth));
        if (!double.IsFinite(MarginX) || MarginX < 0)
            throw new ArgumentOutOfRangeException(nameof(MarginX), MarginX, "MarginX must be a finite, non-negative number.");
        if (!double.IsFinite(MarginY) || MarginY < 0)
            throw new ArgumentOutOfRangeException(nameof(MarginY), MarginY, "MarginY must be a finite, non-negative number.");
        if (MaxColumns < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxColumns), MaxColumns, "MaxColumns must be at least 1.");

        static void RequirePositive(double value, string name)
        {
            if (!double.IsFinite(value) || value <= 0)
                throw new ArgumentOutOfRangeException(name, value, $"{name} must be a finite, positive number.");
        }
    }
}
