using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using Xunit;

namespace PlcMcp.Engineering.Tests;

public sealed class DeterministicGeneratorTests
{
    [Fact]
    public void GenerateLadder_ProducesDeterministicSeriesAndParallelIrWithTrace()
    {
        EngineeringProject project = CreateProject();
        DeterministicGenerationRequest request = CreateRequest("Start AND (Guard OR NOT Stop)");

        LadderGenerationResult first = DeterministicLogicGenerator.GenerateLadder(project, request);
        LadderGenerationResult second = DeterministicLogicGenerator.GenerateLadder(project, request);

        Assert.True(first.Success, string.Join(Environment.NewLine, first.Diagnostics.Select(d => d.Message)));
        LadderProgram program = Assert.IsType<LadderProgram>(first.Program);
        LadderNetwork network = Assert.Single(program.Networks);
        Assert.Equal("N001", network.Id);
        Assert.Contains(network.Nodes, n => n.Kind == LadderElementKind.Branch);
        Assert.Contains(network.Nodes, n => n.Kind == LadderElementKind.BranchJoin);
        Assert.Contains(network.Nodes, n => n.Kind == LadderElementKind.NormallyClosedContact && n.Variable == "Stop");
        Assert.All(network.Nodes, n => Assert.Equal(new[] { "REQ-001" }, n.SourceRequirementIds));
        Assert.Equal(EngineeringJson.Serialize(first.Program), EngineeringJson.Serialize(second.Program));
        Assert.True(LadderValidator.Validate(program, project.Variables).Passed);
    }

    [Fact]
    public void GenerateStructuredText_EmitsBoundedBooleanSubsetAndStableDeclarations()
    {
        StructuredTextGenerationResult result = DeterministicLogicGenerator.GenerateStructuredText(
            CreateProject(),
            CreateRequest("Start AND (Guard OR NOT Stop)"));

        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics.Select(d => d.Message)));
        Assert.Equal(
            """
PROGRAM MAIN
VAR_INPUT
    Start : BOOL;
    Stop : BOOL;
END_VAR
VAR_OUTPUT
    Run : BOOL;
END_VAR
VAR
    Guard : BOOL;
END_VAR

(* N001: Start Conveyor *)
Run := Start AND (Guard OR NOT Stop);
END_PROGRAM
""".ReplaceLineEndings("\n") + "\n",
            result.Source);
    }

    [Fact]
    public void GenerateStructuredText_PreservesSetAndResetScanSemantics()
    {
        EngineeringProject project = CreateProject(
            new EngineeringVariable { Symbol = "SetFlag", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output },
            new EngineeringVariable { Symbol = "ResetFlag", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output });
        var request = new DeterministicGenerationRequest("MAIN", new[]
        {
            new LogicRungSpecification("set", "Set flag", "Start", "SetFlag", LadderElementKind.SetCoil, new[] { "REQ-001" }),
            new LogicRungSpecification("reset", "Reset flag", "Stop", "ResetFlag", LadderElementKind.ResetCoil, new[] { "REQ-001" })
        });

        StructuredTextGenerationResult result = DeterministicLogicGenerator.GenerateStructuredText(project, request);

        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics.Select(d => d.Message)));
        Assert.Contains("IF Start THEN\n    SetFlag := TRUE;\nEND_IF;", result.Source, StringComparison.Ordinal);
        Assert.Contains("IF Stop THEN\n    ResetFlag := FALSE;\nEND_IF;", result.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateLadder_PushesNegationThroughGroupedBooleanExpressions()
    {
        var request = new DeterministicGenerationRequest("MAIN", new[]
        {
            new LogicRungSpecification("rung-1", "Stop condition", "NOT (Start OR Stop)", "Run", LadderElementKind.OutputCoil, new[] { "REQ-001" })
        });

        LadderGenerationResult ladder = DeterministicLogicGenerator.GenerateLadder(CreateProject(), request);
        StructuredTextGenerationResult st = DeterministicLogicGenerator.GenerateStructuredText(CreateProject(), request);

        Assert.True(ladder.Success, string.Join(Environment.NewLine, ladder.Diagnostics.Select(d => d.Message)));
        Assert.Equal(2, ladder.Program!.Networks[0].Nodes.Count(n => n.Kind == LadderElementKind.NormallyClosedContact));
        Assert.DoesNotContain(ladder.Program.Networks[0].Nodes, n => n.Kind == LadderElementKind.Branch);
        Assert.True(st.Success, string.Join(Environment.NewLine, st.Diagnostics.Select(d => d.Message)));
        Assert.Contains("Run := NOT Start AND NOT Stop;", st.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateLadder_SortsNetworksAndRejectsNodeBudgetOverflow()
    {
        var reordered = new DeterministicGenerationRequest("MAIN", new[]
        {
            new LogicRungSpecification("rung-b", "Second", "Stop", "Run", LadderElementKind.OutputCoil, new[] { "REQ-001" }),
            new LogicRungSpecification("rung-a", "First", "Start", "Guard", LadderElementKind.OutputCoil, new[] { "REQ-001" })
        });
        LadderGenerationResult ordered = DeterministicLogicGenerator.GenerateLadder(CreateProject(), reordered);
        EngineeringProject budgetProject = CreateProject(
            new EngineeringVariable { Symbol = "A", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "B", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input });
        string largeOr = string.Join(" AND ", Enumerable.Repeat("(A OR B)", 125));

        LadderGenerationResult overBudget = DeterministicLogicGenerator.GenerateLadder(budgetProject, CreateRequest(largeOr));

        Assert.True(ordered.Success, string.Join(Environment.NewLine, ordered.Diagnostics.Select(d => d.Message)));
        Assert.Equal(new[] { "First", "Second" }, ordered.Program!.Networks.Select(n => n.Title));
        Assert.False(overBudget.Success);
        Assert.Null(overBudget.Program);
        Assert.Contains(overBudget.Diagnostics, d => d.Code == "GEN_NODE_BUDGET");
    }

    [Theory]
    [InlineData("MissingInput", "GEN_VARIABLE_UNKNOWN")]
    [InlineData("Start + 1", "GEN_EXPRESSION_UNSUPPORTED")]
    public void GenerateLadder_RejectsUnknownVariablesAndUnsupportedSyntax(string condition, string expectedCode)
    {
        LadderGenerationResult result = DeterministicLogicGenerator.GenerateLadder(CreateProject(), CreateRequest(condition));

        Assert.False(result.Success);
        Assert.Null(result.Program);
        Assert.Contains(result.Diagnostics, d => d.Code == expectedCode);
    }

    [Fact]
    public void GenerateLadder_RejectsNonBooleanAndUntracedLogic()
    {
        EngineeringProject project = CreateProject(
            new EngineeringVariable { Symbol = "Speed", DataType = PlcDataType.Int16, Direction = EngineeringVariableDirection.Input });
        DeterministicGenerationRequest nonBoolean = CreateRequest("Speed");
        DeterministicGenerationRequest untraced = new("MAIN", new[]
        {
            new LogicRungSpecification("rung-1", "Start Conveyor", "Start", "Run", LadderElementKind.OutputCoil, Array.Empty<string>())
        });

        LadderGenerationResult badType = DeterministicLogicGenerator.GenerateLadder(project, nonBoolean);
        LadderGenerationResult noTrace = DeterministicLogicGenerator.GenerateLadder(CreateProject(), untraced);

        Assert.Contains(badType.Diagnostics, d => d.Code == "GEN_VARIABLE_TYPE");
        Assert.Contains(noTrace.Diagnostics, d => d.Code == "GEN_TRACE_REQUIRED");
        Assert.Null(badType.Program);
        Assert.Null(noTrace.Program);
    }

    [Fact]
    public void GenerateLadder_RejectsMultipleWritersForOneOutput()
    {
        var request = new DeterministicGenerationRequest("MAIN", new[]
        {
            new LogicRungSpecification("rung-a", "First", "Start", "Run", LadderElementKind.OutputCoil, new[] { "REQ-001" }),
            new LogicRungSpecification("rung-b", "Second", "Stop", "Run", LadderElementKind.ResetCoil, new[] { "REQ-001" })
        });

        LadderGenerationResult result = DeterministicLogicGenerator.GenerateLadder(CreateProject(), request);

        Assert.False(result.Success);
        Assert.Null(result.Program);
        Assert.Contains(result.Diagnostics, d => d.Code == "GEN_MULTIPLE_WRITERS");
    }

    [Fact]
    public void GenerateLadder_DoesNotAssignPhysicalAddresses()
    {
        EngineeringProject project = CreateProject();

        LadderGenerationResult result = DeterministicLogicGenerator.GenerateLadder(project, CreateRequest("Start"));

        Assert.True(result.Success);
        Assert.All(project.Variables, variable => Assert.Null(variable.Address));
    }

    private static DeterministicGenerationRequest CreateRequest(string condition)
        => new("MAIN", new[]
        {
            new LogicRungSpecification(
                "rung-1",
                "Start Conveyor",
                condition,
                "Run",
                LadderElementKind.OutputCoil,
                new[] { "REQ-001" })
        });

    private static EngineeringProject CreateProject(params EngineeringVariable[] additionalVariables)
        => new()
        {
            SchemaVersion = "1.0",
            ProjectId = "conveyor",
            Name = "Conveyor",
            Requirements = new[]
            {
                new EngineeringRequirement
                {
                    Id = "REQ-001",
                    Title = "Run conveyor",
                    Description = "Run while the start condition is met.",
                    SourceText = "Run conveyor with start and guard conditions.",
                    Category = RequirementCategory.Sequence,
                    ExpectedBehavior = "Run is energized when the condition is true."
                }
            },
            Variables = new EngineeringVariable[]
            {
                new EngineeringVariable { Symbol = "Start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
                new EngineeringVariable { Symbol = "Stop", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
                new EngineeringVariable { Symbol = "Guard", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Internal },
                new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output }
            }.Concat(additionalVariables).ToArray()
        };
}
