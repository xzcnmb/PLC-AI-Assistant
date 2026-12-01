using PlcMcp.Engineering.Ladder.Builder;
using PlcMcp.Engineering.Ladder.Simulation;
using Xunit;

namespace PlcMcp.Engineering.Tests.Ladder;

public sealed class StartStopTemplateRegressionTests
{
    [Fact]
    public void Stop_DominatesBothStartAndSealIn()
    {
        var sim = new LadderSimulatorFactory().Create(LadderTemplates.StartStopLatch(), [], 20);
        Assert.True(sim.TrySetInput("Start", "true"));
        sim.StepScan();
        Assert.True(sim.Read("Run").BoolValue);
        Assert.True(sim.TrySetInput("Start", "false"));
        sim.StepScan();
        Assert.True(sim.Read("Run").BoolValue);
        Assert.True(sim.TrySetInput("Stop", "true"));
        sim.StepScan();
        Assert.False(sim.Read("Run").BoolValue);
        Assert.True(sim.TrySetInput("Start", "true"));
        sim.StepScan();
        Assert.False(sim.Read("Run").BoolValue);
    }
}
