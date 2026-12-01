using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Builder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using PlcMcp.Engineering.Projects.Validation;
using Xunit;

namespace PlcMcp.Engineering.Tests.Projects;

public sealed class LadderProjectValidatorTests
{
    private static EngineeringProject LatchProject(string startType = "BOOL", VariableKind runKind = VariableKind.Output) => new()
    {
        ProjectId = "Latch",
        Variables = [new() { Name = "Start", DataType = startType, Kind = VariableKind.Input },
            new() { Name = "Stop", DataType = "BOOL", Kind = VariableKind.Input },
            new() { Name = "Run", DataType = "BOOL", Kind = runKind }]
    };
    private static IReadOnlyList<LadderDiagnostic> Check(EngineeringProject project, LadderProgram? program = null)
        => new LadderProjectValidator().Validate(project, program ?? LadderTemplates.StartStopLatch());

    [Fact] public void DeclaredLatch_Passes() => Assert.DoesNotContain(Check(LatchProject()), d => d.Severity == DiagnosticSeverity.Error);
    [Fact] public void MissingContact_IsRejected() => Assert.Contains(Check(LatchProject() with { Variables = LatchProject().Variables.Skip(1).ToArray() }), d => d.Code == "ENG-101");
    [Fact] public void IntegerContact_IsRejected() => Assert.Contains(Check(LatchProject("INT")), d => d.Code == "ENG-102");
    [Theory] [InlineData(VariableKind.Input)] [InlineData(VariableKind.Constant)]
    public void ReadOnlyCoil_IsRejected(VariableKind kind) => Assert.Contains(Check(LatchProject(runKind: kind)), d => d.Code == "ENG-103");

    [Fact] public void TimerPresetAndMember_AreTyped()
    {
        var project = new EngineeringProject { ProjectId = "Delay", Variables = [
            new() { Name = "Enable", DataType = "BOOL", Kind = VariableKind.Input },
            new() { Name = "Ton1", DataType = "TON", Kind = VariableKind.Instance },
            new() { Name = "DelayedOut", DataType = "BOOL", Kind = VariableKind.Output }] };
        Assert.DoesNotContain(Check(project, LadderTemplates.TimerDelayOn()), d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(Check(project, LadderTemplates.TimerDelayOn(preset: "42")), d => d.Code == "ENG-102");
        Assert.Contains(Check(project, LadderTemplates.TimerDelayOn(outputVariable: "Ton1.Q")), d => d.Code == "ENG-103");
    }

    [Fact] public void InstanceTypeMismatch_IsRejected()
    {
        var project = new EngineeringProject { ProjectId = "Mismatch", Variables = [
            new() { Name = "Enable", DataType = "BOOL", Kind = VariableKind.Input },
            new() { Name = "Ton1", DataType = "CTU", Kind = VariableKind.Instance },
            new() { Name = "DelayedOut", DataType = "BOOL", Kind = VariableKind.Output }] };
        Assert.Contains(Check(project, LadderTemplates.TimerDelayOn()), d => d.Code == "ENG-104");
    }

    [Fact] public void CounterPresetReference_IsChecked()
    {
        var project = new EngineeringProject { ProjectId = "Batch", Variables = [
            new() { Name = "PartSensor", DataType = "BOOL", Kind = VariableKind.Input },
            new() { Name = "ResetBatch", DataType = "BOOL", Kind = VariableKind.Input },
            new() { Name = "Cnt1", DataType = "CTU", Kind = VariableKind.Instance },
            new() { Name = "BatchDone", DataType = "BOOL", Kind = VariableKind.Output }] };
        Assert.Contains(Check(project, LadderTemplates.CounterBatch(preset: "MissingPreset")), d => d.Code == "ENG-101");
    }
    [Fact] public void InstanceRootCannotBeUsedAsBooleanContact()
    {
        var project = LatchProject();
        project = project with { Variables = project.Variables.Select(v => v.Name == "Start"
            ? v with { DataType = "TON", Kind = VariableKind.Instance } : v).ToArray() };
        Assert.Contains(Check(project), d => d.Code == "ENG-102");
    }
}
