using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Ladder.Simulation;

/// <summary>
/// Creates <see cref="LadderSimulator"/> instances. Stateless, so a single shared instance is enough;
/// the interface is implemented so callers can depend on <see cref="ILadderSimulatorFactory"/> instead of the class.
/// </summary>
public sealed class LadderSimulatorFactory : ILadderSimulatorFactory
{
    /// <summary>Shared stateless instance.</summary>
    public static LadderSimulatorFactory Instance { get; } = new();

    /// <inheritdoc />
    public ILadderSimulator Create(LadderProgram program, IReadOnlyList<VariableDefinition> variables, int scanCycleMs)
        => new LadderSimulator(program, variables, scanCycleMs);
}
