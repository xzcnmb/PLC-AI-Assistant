using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using PlcMcp.Engineering.Projects.Validation;
using Xunit;

namespace PlcMcp.Engineering.Tests.Projects;

/// <summary>
/// Locks the REQ-* rule set of <see cref="RequirementGate"/>: the clean project is fully satisfied, an orphan
/// requirement is a traceability warning, a requirement that expects a variable but has none is reported per category
/// severity, and traced-but-wrong variables are a kind mismatch.
/// </summary>
public class RequirementGateTests
{
    private static RequirementGateResult Evaluate(EngineeringProject project)
        => RequirementGate.Default.Evaluate(project);

    private static EngineeringProject WithRequirements(EngineeringProject project, params RequirementDefinition[] extra)
        => project with { Requirements = [.. project.Requirements, .. extra] };

    private static EngineeringProject WithVariables(EngineeringProject project, params VariableDefinition[] extra)
        => project with { Variables = [.. project.Variables, .. extra] };

    [Fact]
    public void CleanProject_HasNoDiagnosticsAndIsSatisfied()
    {
        var result = Evaluate(ProjectTestProjects.Clean());

        Assert.Empty(result.Diagnostics);
        Assert.True(result.IsSatisfied);
        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(0, result.WarningCount);
        Assert.Equal(9, result.Entries.Count);

        // Every functional/safety/timing/... requirement is backed by a variable of the right shape.
        Assert.Equal(RequirementGateStatus.Satisfied, result.FindEntry("R-IO-IN")!.Status);
        Assert.Equal(RequirementGateStatus.Satisfied, result.FindEntry("R-SAFE")!.Status);
        Assert.Equal(RequirementGateStatus.Satisfied, result.FindEntry("R-TIME")!.Status);
        Assert.Equal(RequirementGateStatus.Satisfied, result.FindEntry("R-SEQ")!.Status);
        Assert.Equal(RequirementGateStatus.Satisfied, result.FindEntry("R-HMI")!.Status);
        Assert.Equal(RequirementGateStatus.Satisfied, result.FindEntry("R-FUNC")!.Status);

        var timing = result.FindEntry("R-TIME")!;
        Assert.Equal(new[] { "Ton1" }, timing.MatchedVariables);
        Assert.Contains("timer instance", timing.Expectation, StringComparison.Ordinal);

        Assert.Contains("9 requirement(s)", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void DocumentationRequirement_IsNotApplicable()
    {
        var entry = Evaluate(ProjectTestProjects.Clean()).FindEntry("R-DOC");

        Assert.NotNull(entry);
        Assert.Equal(RequirementGateStatus.NotApplicable, entry!.Status);
        Assert.Empty(entry.TracedVariables);
        Assert.Equal(new[] { "scenario 'SC1'" }, entry.CitedElsewhere);
        Assert.False(RequirementGateProfiles.HasVariableExpectation(RequirementCategory.Documentation));
    }

    [Fact]
    public void RequirementCitedByNothing_ReportsReq001AsWarning()
    {
        var project = WithRequirements(ProjectTestProjects.Clean(),
            ProjectTestProjects.Requirement("R-ORPHAN", RequirementCategory.Functional, "Nobody cites me"));

        var result = Evaluate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.RequirementNotReferenced));
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("R-ORPHAN", diagnostic.RequirementId);
        Assert.Equal("requirement:R-ORPHAN", diagnostic.ElementId);
        Assert.Contains("not referenced by any variable", diagnostic.Message, StringComparison.Ordinal);

        Assert.Equal(RequirementGateStatus.Missing, result.FindEntry("R-ORPHAN")!.Status);
        Assert.Empty(result.OfCode(ProjectDiagnosticCodes.RequirementNotInVariableTable));
        Assert.True(result.IsSatisfied); // warnings only
    }

    [Fact]
    public void IoRequirementWithoutVariable_ReportsReq002AsError()
    {
        var clean = ProjectTestProjects.Clean();
        var panel = clean.Devices[0] with { SourceRequirementIds = ["R-IO-IN", "R-IO-NEW"] };
        var project = WithRequirements(clean, ProjectTestProjects.Requirement("R-IO-NEW", RequirementCategory.Io))
            with
        { Devices = [panel, clean.Devices[1]] };

        var result = Evaluate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.RequirementNotInVariableTable));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("R-IO-NEW", diagnostic.RequirementId);
        Assert.Contains("device 'D_In'", diagnostic.Message, StringComparison.Ordinal);

        var entry = result.FindEntry("R-IO-NEW")!;
        Assert.Equal(RequirementGateStatus.Missing, entry.Status);
        Assert.Equal(new[] { "device 'D_In'" }, entry.CitedElsewhere);
        Assert.False(result.IsSatisfied);
    }

    [Fact]
    public void FunctionalRequirementCitedOnlyByStateMachine_ReportsReq002AsWarning()
    {
        var clean = ProjectTestProjects.Clean();
        var machine = clean.StateMachines[0] with { SourceRequirementIds = ["R-SEQ", "R-FUNC-NEW"] };
        var project = WithRequirements(clean,
            ProjectTestProjects.Requirement("R-FUNC-NEW", RequirementCategory.Functional));

        var result = Evaluate(project with { StateMachines = [machine] });

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.RequirementNotInVariableTable));
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("state machine 'SM1'", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(RequirementGateStatus.Missing, result.FindEntry("R-FUNC-NEW")!.Status);
    }

    [Fact]
    public void IoRequirementTracedToInternalVariable_ReportsReq003()
    {
        var project = WithVariables(
            WithRequirements(ProjectTestProjects.Clean(),
                ProjectTestProjects.Requirement("R-IO-BAD", RequirementCategory.Io)),
            ProjectTestProjects.Variable("Internal_Flag", "BOOL", VariableKind.Internal, requirementIds: ["R-IO-BAD"]));

        var result = Evaluate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.RequirementKindMismatch));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("R-IO-BAD", diagnostic.RequirementId);
        Assert.Contains("Input or Output variable", diagnostic.Message, StringComparison.Ordinal);

        var entry = result.FindEntry("R-IO-BAD")!;
        Assert.Equal(RequirementGateStatus.KindMismatch, entry.Status);
        Assert.Equal(new[] { "Internal_Flag" }, entry.TracedVariables);
        Assert.Empty(entry.MatchedVariables);
        Assert.False(result.IsSatisfied);
    }

    [Fact]
    public void TimingRequirementTracedToBooleanVariable_ReportsReq003()
    {
        var project = WithVariables(
            WithRequirements(ProjectTestProjects.Clean(),
                ProjectTestProjects.Requirement("R-TIME-BAD", RequirementCategory.Timing)),
            ProjectTestProjects.Variable("Timer_Flag", "BOOL", VariableKind.Internal, requirementIds: ["R-TIME-BAD"]));

        var result = Evaluate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.RequirementKindMismatch));
        Assert.Contains("timer instance", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(RequirementGateStatus.KindMismatch, result.FindEntry("R-TIME-BAD")!.Status);
    }

    [Fact]
    public void InterlockRequirementNeedsBooleanVariable()
    {
        // An instance/counter tag cannot carry a BOOL interlock requirement.
        var project = WithVariables(
            WithRequirements(ProjectTestProjects.Clean(),
                ProjectTestProjects.Requirement("R-INTLK-BAD", RequirementCategory.Interlock)),
            ProjectTestProjects.Variable("Cnt1", "CTU", VariableKind.Instance, requirementIds: ["R-INTLK-BAD"]));

        var result = Evaluate(project);

        Assert.Single(result.OfCode(ProjectDiagnosticCodes.RequirementKindMismatch));
        Assert.Equal(RequirementGateStatus.KindMismatch, result.FindEntry("R-INTLK-BAD")!.Status);
    }

    [Fact]
    public void Profiles_DescribeTheExpectedVariableShape()
    {
        Assert.True(RequirementGateProfiles.Matches(RequirementCategory.Io,
            ProjectTestProjects.Variable("In_X", "BOOL", VariableKind.Input)));
        Assert.False(RequirementGateProfiles.Matches(RequirementCategory.Io,
            ProjectTestProjects.Variable("In_X", "BOOL", VariableKind.Internal)));
        Assert.True(RequirementGateProfiles.Matches(RequirementCategory.Timing,
            ProjectTestProjects.Variable("Ton_X", "TON", VariableKind.Instance)));
        Assert.False(RequirementGateProfiles.Matches(RequirementCategory.Timing,
            ProjectTestProjects.Variable("Ton_X", "RS", VariableKind.Instance)));
        Assert.True(RequirementGateProfiles.Matches(RequirementCategory.Sequencing,
            ProjectTestProjects.Variable("Step", "DINT", VariableKind.Internal)));
        Assert.True(RequirementGateProfiles.Matches(RequirementCategory.Hmi,
            ProjectTestProjects.Variable("Hmi_Real", "REAL", VariableKind.Internal)));
        Assert.False(RequirementGateProfiles.HasVariableExpectation(RequirementCategory.Other));
    }

    [Fact]
    public void EveryDocumentedCode_IsStable()
    {
        Assert.Equal("REQ-001", ProjectDiagnosticCodes.RequirementNotReferenced);
        Assert.Equal("REQ-002", ProjectDiagnosticCodes.RequirementNotInVariableTable);
        Assert.Equal("REQ-003", ProjectDiagnosticCodes.RequirementKindMismatch);
    }

    [Fact]
    public void Evaluate_RejectsNullProject()
    {
        Assert.Throws<ArgumentNullException>(() => Evaluate(null!));
    }
}
