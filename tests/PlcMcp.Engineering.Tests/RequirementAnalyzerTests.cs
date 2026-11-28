using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Requirements;

namespace PlcMcp.Engineering.Tests;

public sealed class RequirementAnalyzerTests
{
    [Fact]
    public async Task Analyzer_preserves_order_and_repeated_state_and_transition_assignments()
    {
        string[] assignments = ["Alarm := TRUE;", "Alarm := FALSE;", "Alarm := TRUE;"];
        var analyzer = new RequirementAnalyzer(new StubRequirementProvider(Proposal(
            variables: [new EngineeringVariable { Symbol = "Alarm", DataType = PlcDataType.Bool }],
            stateMachines: [new StateMachine
            {
                Id = "machine", Name = "Machine", InitialStateId = "Idle",
                States = [new StateDefinition { Id = "Idle", Name = "Idle", EntryActions = assignments, DuringActions = assignments, ExitActions = assignments }],
                Transitions = [new StateTransition { Id = "again", FromStateId = "Idle", ToStateId = "Idle", Condition = "TRUE", Actions = assignments }]
            }])));

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Latch the final alarm assignment."));
        var machine = Assert.Single(result.Project.StateMachines);
        var state = Assert.Single(machine.States);
        Assert.Equal(assignments, state.EntryActions);
        Assert.Equal(assignments, state.DuringActions);
        Assert.Equal(assignments, state.ExitActions);
        Assert.Equal(assignments, Assert.Single(machine.Transitions).Actions);
    }

    [Fact]
    public async Task Analyzer_removes_unconfirmed_hardware_identity_and_addresses()
    {
        var provider = new StubRequirementProvider(Proposal(
            requirements: new[]
            {
                new EngineeringRequirement
                {
                    Id = "provider-id",
                    Title = "Start motor",
                    SourceText = "Press Start to run the motor.",
                    Category = RequirementCategory.Sequence,
                    ExpectedBehavior = "Run the motor."
                }
            },
            variables: new[]
            {
                new EngineeringVariable
                {
                    Symbol = "StartButton",
                    DataType = PlcDataType.Bool,
                    Direction = EngineeringVariableDirection.Input,
                    Address = "X0",
                    SourceRequirementIds = new[] { "provider-id" },
                    VendorMapping = new Dictionary<string, string> { ["fake"] = "X0" }
                }
            }));
        var analyzer = new RequirementAnalyzer(provider);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest(
            "Press Start to run the motor.",
            Vendor: PlcVendor.Keyence,
            ProductLine: "KV"));

        Assert.Equal(PlcVendor.Keyence, result.Project.Vendor);
        Assert.Equal("KV", result.Project.ProductLine);
        Assert.Null(result.Project.CpuModel);
        Assert.Null(result.Project.EngineeringSoftware);
        Assert.Null(result.Project.Variables.Single().Address);
        Assert.Empty(result.Project.Variables.Single().VendorMapping);
        Assert.Equal(new[] { "REQ-001" }, result.Project.Variables.Single().SourceRequirementIds);
        Assert.Contains(result.ClarificationQuestions, x => x.Contains("CPU model", StringComparison.Ordinal));
        Assert.Contains(result.ClarificationQuestions, x => x.Contains("IDE name and version", StringComparison.Ordinal));
        Assert.Contains(result.ClarificationQuestions, x => x.Contains("physical addresses", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, x => x.Code == "REQ_UNCONFIRMED_ADDRESS");
        Assert.Contains(result.Diagnostics, x => x.Code == "REQ_VENDOR_MAPPING_REMOVED");
        Assert.True(result.RequiresEngineerReview);
        Assert.False(result.NativeVendorArtifactGenerated);
    }

    [Fact]
    public async Task Analyzer_preserves_confirmed_address_and_adds_stable_trace_ids()
    {
        var provider = new StubRequirementProvider(Proposal(
            requirements: new[]
            {
                new EngineeringRequirement
                {
                    Title = "Start motor",
                    SourceText = "Press Start to run the motor.",
                    Category = RequirementCategory.Sequence,
                    ExpectedBehavior = "Run the motor."
                }
            },
            variables: new[]
            {
                new EngineeringVariable
                {
                    Symbol = "StartButton",
                    DataType = PlcDataType.Bool,
                    Direction = EngineeringVariableDirection.Input,
                    Address = "X99"
                }
            }));
        var analyzer = new RequirementAnalyzer(provider);
        var request = new RequirementAnalysisRequest(
            "Press Start to run the motor.",
            ConfirmedAddresses: new Dictionary<string, string> { ["StartButton"] = "X12" });

        var first = await analyzer.AnalyzeAsync(request);
        var second = await analyzer.AnalyzeAsync(request);

        Assert.Equal("X12", first.Project.Variables.Single().Address);
        Assert.Equal("REQ-001", first.Project.Requirements.Single().Id);
        Assert.Equal("Press Start to run the motor.", first.SourceText);
        Assert.Contains(first.Project.Requirements.Single().TraceLinks, x => x.StartsWith("request:sha256:", StringComparison.Ordinal));
        Assert.Contains(first.Project.Requirements.Single().TraceLinks, x => x.StartsWith("source:sha256:", StringComparison.Ordinal));
        Assert.Equal(first.Project.ProjectId, second.Project.ProjectId);
        Assert.Equal(EngineeringJson.Serialize(first.Project), EngineeringJson.Serialize(second.Project));
        Assert.DoesNotContain(first.ClarificationQuestions, x => x.Contains("physical addresses", StringComparison.Ordinal));
        Assert.DoesNotContain(first.Diagnostics, x => x.Code == "REQ_UNCONFIRMED_ADDRESS");
    }

    [Fact]
    public async Task Analyzer_flags_safety_intent_for_qualified_review_without_certifying_it()
    {
        var analyzer = new RequirementAnalyzer(new StubRequirementProvider(RequirementAnalysisProposal.Empty));

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("急停时停止输送机"));

        Assert.True(result.RequiresSafetyReview);
        Assert.Contains(result.ClarificationQuestions, x => x.Contains("qualified engineer", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, x => x.Code == "REQ_SAFETY_REVIEW");
        Assert.False(result.NativeVendorArtifactGenerated);
    }

    [Fact]
    public async Task Analyzer_flags_safety_from_requirement_category_or_variable_classification()
    {
        var byCategory = await new RequirementAnalyzer(new StubRequirementProvider(Proposal(
            requirements: new[]
            {
                new EngineeringRequirement
                {
                    Title = "Guard door open",
                    SourceText = "Guard door opens.",
                    Category = RequirementCategory.SafetyRelated,
                    ExpectedBehavior = "Stop."
                }
            }))).AnalyzeAsync(new RequirementAnalysisRequest("Guard door opens."));

        var byClassification = await new RequirementAnalyzer(new StubRequirementProvider(Proposal(
            variables: new[]
            {
                new EngineeringVariable
                {
                    Symbol = "GuardInput",
                    DataType = PlcDataType.Bool,
                    Direction = EngineeringVariableDirection.Input,
                    SafetyClassification = "安全相关待专业审核"
                }
            }))).AnalyzeAsync(new RequirementAnalysisRequest("Read guard input."));

        Assert.True(byCategory.RequiresSafetyReview);
        Assert.True(byClassification.RequiresSafetyReview);
        Assert.Contains(byCategory.Diagnostics, x => x.Code == "REQ_SAFETY_REVIEW");
        Assert.Contains(byClassification.Diagnostics, x => x.Code == "REQ_SAFETY_REVIEW");
        Assert.False(byCategory.NativeVendorArtifactGenerated);
        Assert.False(byClassification.NativeVendorArtifactGenerated);
    }

    [Fact]
    public async Task Analyzer_produces_traceable_conveyor_design_deterministically()
    {
        const string requestText = "按下启动按钮后输送机运行。卡料时报警并停机。";
        var provider = new StubRequirementProvider(Proposal(
            requirements: new[]
            {
                new EngineeringRequirement
                {
                    Id = "r-run",
                    Title = "Start conveyor",
                    SourceText = "按下启动按钮后输送机运行",
                    Category = RequirementCategory.Sequence,
                    ExpectedBehavior = "Conveyor motor runs."
                },
                new EngineeringRequirement
                {
                    Id = "r-jam",
                    Title = "Jam alarm",
                    SourceText = "卡料时报警并停机",
                    Category = RequirementCategory.Alarm,
                    ExpectedBehavior = "Raise alarm and stop."
                }
            },
            variables: new[]
            {
                new EngineeringVariable { Symbol = "StartButton", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input, Address = "X0", SourceRequirementIds = new[] { "r-run" } },
                new EngineeringVariable { Symbol = "MotorRun", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output, SourceRequirementIds = new[] { "r-run" } },
                new EngineeringVariable { Symbol = "JamSensor", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input, SourceRequirementIds = new[] { "r-jam" } }
            },
            devices: new[]
            {
                new EngineeringDevice { Id = "conv", Name = "Conveyor", Kind = EngineeringDeviceKind.Conveyor, CommandVariables = new[] { "MotorRun" }, FeedbackVariables = new[] { "JamSensor" }, InterlockIds = new[] { "il-jam" } }
            },
            stateMachines: new[]
            {
                new StateMachine
                {
                    Id = "sm-conv",
                    Name = "Conveyor",
                    InitialStateId = "idle",
                    States = new[]
                    {
                        new StateDefinition { Id = "idle", Name = "Idle" },
                        new StateDefinition { Id = "running", Name = "Running" },
                        new StateDefinition { Id = "fault", Name = "Fault", IsFault = true }
                    },
                    Transitions = new[]
                    {
                        new StateTransition { Id = "t1", FromStateId = "idle", ToStateId = "running", Condition = "StartButton" },
                        new StateTransition { Id = "t2", FromStateId = "running", ToStateId = "fault", Condition = "JamSensor" }
                    }
                }
            },
            interlocks: new[]
            {
                new InterlockDefinition { Id = "il-jam", Name = "Jam stop", Condition = "JamSensor", InhibitActions = new[] { "insert" }, SourceRequirementIds = new[] { "r-jam" } }
            },
            alarms: new[]
            {
                new AlarmDefinition { Id = "al-jam", Name = "Jam", Trigger = "JamSensor", Message = "Jam detected", RequiresReset = true, ResetCondition = "Operator ack", SourceRequirementIds = new[] { "r-jam" } }
            },
            questions: new[] { "Confirm conveyor speed." }));

        var analyzer = new RequirementAnalyzer(provider);
        var first = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest(requestText));
        var second = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest(requestText));

        Assert.Equal(EngineeringJson.Serialize(first.Project), EngineeringJson.Serialize(second.Project));
        Assert.Equal(new[] { "REQ-001", "REQ-002" }, first.Project.Requirements.Select(x => x.Id));
        Assert.All(first.Project.Requirements, r =>
        {
            Assert.Contains(r.TraceLinks, x => x.StartsWith("request:sha256:", StringComparison.Ordinal));
            Assert.Contains(r.TraceLinks, x => x.StartsWith("source:sha256:", StringComparison.Ordinal));
        });
        Assert.All(first.Project.Variables, v => Assert.Null(v.Address));
        Assert.Equal(new[] { "REQ-001" }, first.Project.Variables[0].SourceRequirementIds);
        Assert.Equal(new[] { "REQ-001", "REQ-001", "REQ-002" }, first.Project.Variables.SelectMany(v => v.SourceRequirementIds).ToArray());
        Assert.Equal(new[] { "il-jam" }, first.Project.Devices.Single().InterlockIds);
        Assert.Equal(new[] { "REQ-002" }, first.Project.Interlocks.Single().SourceRequirementIds);
        Assert.Equal(new[] { "REQ-002" }, first.Project.Alarms.Single().SourceRequirementIds);
        Assert.Contains("Confirm conveyor speed.", first.ClarificationQuestions);
        Assert.Contains(first.Diagnostics, x => x.Code == "REQ_UNCONFIRMED_ADDRESS");
        Assert.False(first.RequiresSafetyReview);
        Assert.True(first.RequiresEngineerReview);
        Assert.False(first.NativeVendorArtifactGenerated);
    }

    [Fact]
    public async Task Analyzer_assigns_stable_ids_for_missing_entity_ids()
    {
        var provider = new StubRequirementProvider(Proposal(
            devices: new[] { new EngineeringDevice { Id = "", Name = "Conveyor" } },
            stateMachines: new[] { new StateMachine { Id = "", Name = "M" } },
            interlocks: new[] { new InterlockDefinition { Id = "", Name = "I" } },
            alarms: new[] { new AlarmDefinition { Id = "", Name = "A" } }));
        var analyzer = new RequirementAnalyzer(provider);

        var first = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Start."));
        var second = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Start."));

        Assert.Equal("DEV-001", first.Project.Devices.Single().Id);
        Assert.Equal("SM-001", first.Project.StateMachines.Single().Id);
        Assert.Equal("ILK-001", first.Project.Interlocks.Single().Id);
        Assert.Equal("ALM-001", first.Project.Alarms.Single().Id);
        Assert.Equal(4, first.Diagnostics.Count(x => x.Code == "REQ_MISSING_ID"));
        Assert.Equal(EngineeringJson.Serialize(first.Project), EngineeringJson.Serialize(second.Project));
    }

    [Fact]
    public async Task Analyzer_deduplicates_entity_ids_and_remaps_device_references()
    {
        var provider = new StubRequirementProvider(Proposal(
            devices: new[] { new EngineeringDevice { Id = "dev", Name = "Conveyor", InterlockIds = new[] { "IL1" } } },
            interlocks: new[]
            {
                new InterlockDefinition { Id = "IL1", Name = "First", Condition = "A" },
                new InterlockDefinition { Id = "IL1", Name = "Second", Condition = "B" }
            },
            alarms: new[]
            {
                new AlarmDefinition { Id = "AL1", Name = "First", Trigger = "A", Message = "A" },
                new AlarmDefinition { Id = "AL1", Name = "Second", Trigger = "B", Message = "B" }
            }));
        var analyzer = new RequirementAnalyzer(provider);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Start."));

        Assert.Equal(new[] { "IL1", "ILK-002" }, result.Project.Interlocks.Select(x => x.Id));
        Assert.Equal(new[] { "AL1", "ALM-002" }, result.Project.Alarms.Select(x => x.Id));
        Assert.Equal(new[] { "IL1" }, result.Project.Devices.Single().InterlockIds);
        Assert.Contains(result.Diagnostics, x => x.Code == "REQ_DUPLICATE_ENTITY_ID");
    }

    [Fact]
    public async Task Analyzer_removes_unknown_requirement_references()
    {
        var provider = new StubRequirementProvider(Proposal(
            requirements: new[]
            {
                new EngineeringRequirement { Id = "r1", Title = "Run", SourceText = "Run.", Category = RequirementCategory.Sequence, ExpectedBehavior = "Run." }
            },
            variables: new[]
            {
                new EngineeringVariable { Symbol = "A", DataType = PlcDataType.Bool, SourceRequirementIds = new[] { "r1", "ghost" } }
            },
            interlocks: new[]
            {
                new InterlockDefinition { Id = "il", Name = "I", Condition = "A", SourceRequirementIds = new[] { "ghost" } }
            },
            alarms: new[]
            {
                new AlarmDefinition { Id = "al", Name = "A", Trigger = "A", Message = "A", SourceRequirementIds = new[] { "ghost" } }
            }));
        var analyzer = new RequirementAnalyzer(provider);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Run."));

        Assert.Equal(new[] { "REQ-001" }, result.Project.Variables.Single().SourceRequirementIds);
        Assert.Empty(result.Project.Interlocks.Single().SourceRequirementIds);
        Assert.Empty(result.Project.Alarms.Single().SourceRequirementIds);
        Assert.Equal(3, result.Diagnostics.Count(x => x.Code == "REQ_TRACE_REFERENCE"));
    }

    [Fact]
    public async Task Analyzer_flags_incomplete_requirements_and_entities()
    {
        var provider = new StubRequirementProvider(Proposal(
            requirements: new[] { new EngineeringRequirement { SourceText = "Start." } },
            variables: new[] { new EngineeringVariable { Symbol = "", DataType = PlcDataType.Bool } },
            interlocks: new[] { new InterlockDefinition { Id = "il", Name = "I", Condition = "" } },
            alarms: new[] { new AlarmDefinition { Id = "al", Name = "A", Trigger = "" } }));
        var analyzer = new RequirementAnalyzer(provider);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Start."));

        Assert.True(result.Diagnostics.Count(x => x.Code == "REQ_INCOMPLETE") >= 4);
        Assert.Contains(result.Diagnostics, x => x.Code == "REQ_VARIABLE_SYMBOL");
        Assert.Contains(result.ClarificationQuestions, x => x.Contains("no title", StringComparison.Ordinal));
        Assert.Contains(result.ClarificationQuestions, x => x.Contains("no expected behavior", StringComparison.Ordinal));
        Assert.Contains(result.ClarificationQuestions, x => x.Contains("no interlock condition", StringComparison.Ordinal));
        Assert.Contains(result.ClarificationQuestions, x => x.Contains("no alarm trigger", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Analyzer_reports_unused_confirmed_addresses()
    {
        var provider = new StubRequirementProvider(Proposal(
            variables: new[] { new EngineeringVariable { Symbol = "A", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input } }));
        var analyzer = new RequirementAnalyzer(provider);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest(
            "Read A.",
            ConfirmedAddresses: new Dictionary<string, string> { ["Other"] = "X1" }));

        Assert.Null(result.Project.Variables.Single().Address);
        Assert.Contains(result.Diagnostics, x => x.Code == "REQ_UNUSED_CONFIRMED_ADDRESS");
    }

    [Fact]
    public async Task Analyzer_ignores_null_proposal_entries()
    {
        var provider = new StubRequirementProvider(Proposal(
            requirements: new EngineeringRequirement[] { null!, new EngineeringRequirement { Title = "T", SourceText = "x", ExpectedBehavior = "y" } },
            variables: new EngineeringVariable[] { null!, new EngineeringVariable { Symbol = "A", DataType = PlcDataType.Bool } },
            interlocks: new InterlockDefinition[] { null! },
            alarms: new AlarmDefinition[] { null! },
            devices: new EngineeringDevice[] { null! },
            stateMachines: new StateMachine[] { null! }));
        var analyzer = new RequirementAnalyzer(provider);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("x"));

        Assert.Single(result.Project.Requirements);
        Assert.Single(result.Project.Variables);
        Assert.Empty(result.Project.Interlocks);
        Assert.Empty(result.Project.Alarms);
        Assert.Empty(result.Project.Devices);
        Assert.Empty(result.Project.StateMachines);
        Assert.Equal(6, result.Diagnostics.Count(x => x.Code == "REQ_NULL_ITEM"));
    }

    [Fact]
    public async Task Analyzer_handles_null_proposal()
    {
        var analyzer = new RequirementAnalyzer(new StubRequirementProvider(null));

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Start."));

        Assert.Empty(result.Project.Requirements);
        Assert.Contains(result.Diagnostics, x => x.Code == "REQ_NO_STRUCTURED_ITEMS");
        Assert.Contains(result.ClarificationQuestions, x => x.Contains("Split the supplied description", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Analyzer_falls_back_to_full_request_when_source_phrase_is_absent()
    {
        var provider = new StubRequirementProvider(Proposal(
            requirements: new[] { new EngineeringRequirement { Title = "T", SourceText = "not present", ExpectedBehavior = "y" } }));
        var analyzer = new RequirementAnalyzer(provider);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Actual request text."));

        Assert.Equal("Actual request text.", result.Project.Requirements.Single().SourceText);
        Assert.Contains(result.Diagnostics, x => x.Code == "REQ_TRACE_SOURCE");
    }

    [Fact]
    public async Task Analyzer_rejects_empty_overlarge_and_non_positive_cycle_before_provider_call()
    {
        var provider = new StubRequirementProvider(RequirementAnalysisProposal.Empty);
        var analyzer = new RequirementAnalyzer(provider);

        await Assert.ThrowsAsync<ArgumentException>(() => analyzer.AnalyzeAsync(new RequirementAnalysisRequest(" ")));
        await Assert.ThrowsAsync<ArgumentException>(() => analyzer.AnalyzeAsync(
            new RequirementAnalysisRequest(new string('x', RequirementAnalyzer.MaximumSourceTextLength + 1))));
        await Assert.ThrowsAsync<ArgumentException>(() => analyzer.AnalyzeAsync(
            new RequirementAnalysisRequest("Start.", TaskCycleMs: 0)));
        Assert.Equal(0, provider.CallCount);
    }

    [Fact]
    public async Task Analyzer_accepts_source_text_at_exact_limit()
    {
        var provider = new StubRequirementProvider(RequirementAnalysisProposal.Empty);
        var analyzer = new RequirementAnalyzer(provider);
        var text = new string('x', RequirementAnalyzer.MaximumSourceTextLength);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest(text));

        Assert.Equal(RequirementAnalyzer.MaximumSourceTextLength, result.SourceText.Length);
        Assert.Equal(1, provider.CallCount);
    }

    [Fact]
    public async Task Analyzer_honors_explicit_project_id_and_defaults_deterministically()
    {
        var provider = new StubRequirementProvider(RequirementAnalysisProposal.Empty);
        var analyzer = new RequirementAnalyzer(provider);

        var explicitId = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Start.", ProjectId: " proj-1 "));
        var first = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Start."));
        var second = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Start."));

        Assert.Equal("proj-1", explicitId.Project.ProjectId);
        Assert.StartsWith("draft-", first.Project.ProjectId, StringComparison.Ordinal);
        Assert.Equal(first.Project.ProjectId, second.Project.ProjectId);
    }

    [Fact]
    public async Task Analyzer_checks_cancellation_before_and_after_provider()
    {
        var preCancelled = new StubRequirementProvider(RequirementAnalysisProposal.Empty);
        var preAnalyzer = new RequirementAnalyzer(preCancelled);
        using var preCts = new CancellationTokenSource();
        preCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            preAnalyzer.AnalyzeAsync(new RequirementAnalysisRequest("Start."), preCts.Token));
        Assert.Equal(0, preCancelled.CallCount);

        using var duringCts = new CancellationTokenSource();
        var duringAnalyzer = new RequirementAnalyzer(new CancelDuringProvider(duringCts));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            duringAnalyzer.AnalyzeAsync(new RequirementAnalysisRequest("Start."), duringCts.Token));
    }

    [Fact]
    public async Task Analyzer_generated_ids_avoid_all_occupied_ids()
    {
        var provider = new StubRequirementProvider(Proposal(
            devices: new[]
            {
                new EngineeringDevice { Id = "DEV-002", Name = "First" },
                new EngineeringDevice { Id = "", Name = "Second" }
            },
            interlocks: new[]
            {
                new InterlockDefinition { Id = "ILK-002", Name = "First", Condition = "A" },
                new InterlockDefinition { Id = "", Name = "Second", Condition = "B" }
            },
            alarms: new[]
            {
                new AlarmDefinition { Id = "ALM-002", Name = "First", Trigger = "A", Message = "A" },
                new AlarmDefinition { Id = "", Name = "Second", Trigger = "B", Message = "B" }
            }));
        var analyzer = new RequirementAnalyzer(provider);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Start."));

        Assert.Equal(new[] { "DEV-002", "DEV-003" }, result.Project.Devices.Select(x => x.Id));
        Assert.Equal(new[] { "ILK-002", "ILK-003" }, result.Project.Interlocks.Select(x => x.Id));
        Assert.Equal(new[] { "ALM-002", "ALM-003" }, result.Project.Alarms.Select(x => x.Id));
        Assert.Equal(result.Project.Devices.Count, result.Project.Devices.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(result.Project.Interlocks.Count, result.Project.Interlocks.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(result.Project.Alarms.Count, result.Project.Alarms.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task Analyzer_removes_references_to_duplicate_provider_requirement_ids()
    {
        var provider = new StubRequirementProvider(Proposal(
            requirements: new[]
            {
                new EngineeringRequirement { Id = "dup", Title = "First", SourceText = "A.", ExpectedBehavior = "A." },
                new EngineeringRequirement { Id = "dup", Title = "Second", SourceText = "B.", ExpectedBehavior = "B." },
                new EngineeringRequirement { Id = "ok", Title = "Third", SourceText = "C.", ExpectedBehavior = "C." }
            },
            variables: new[]
            {
                new EngineeringVariable { Symbol = "V", DataType = PlcDataType.Bool, SourceRequirementIds = new[] { "dup", "ok" } }
            }));
        var analyzer = new RequirementAnalyzer(provider);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("A. B. C."));

        Assert.Equal(new[] { "REQ-001", "REQ-002", "REQ-003" }, result.Project.Requirements.Select(x => x.Id));
        Assert.Equal(new[] { "REQ-003" }, result.Project.Variables.Single().SourceRequirementIds);
        Assert.Contains(result.Diagnostics, x => x.Code == "REQ_DUPLICATE_PROVIDER_ID");
        Assert.Contains(result.Diagnostics, x => x.Code == "REQ_TRACE_AMBIGUOUS_REFERENCE");
        Assert.DoesNotContain(result.Diagnostics, x => x.Code == "REQ_TRACE_REFERENCE");
    }

    [Fact]
    public async Task Analyzer_remaps_variable_device_links_after_device_id_normalization()
    {
        var provider = new StubRequirementProvider(Proposal(
            devices: new[]
            {
                new EngineeringDevice { Id = "d", Name = "First" },
                new EngineeringDevice { Id = "d", Name = "Second" },
                new EngineeringDevice { Id = "conv", Name = "Third" }
            },
            variables: new[]
            {
                new EngineeringVariable { Symbol = "A", DataType = PlcDataType.Bool, DeviceId = " d " },
                new EngineeringVariable { Symbol = "B", DataType = PlcDataType.Bool, DeviceId = "ghost" },
                new EngineeringVariable { Symbol = "C", DataType = PlcDataType.Bool, DeviceId = "DEV-002" }
            }));
        var analyzer = new RequirementAnalyzer(provider);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Start."));

        Assert.Equal(new[] { "d", "DEV-002", "conv" }, result.Project.Devices.Select(x => x.Id));
        Assert.Equal("d", result.Project.Variables.Single(x => x.Symbol == "A").DeviceId);
        Assert.Null(result.Project.Variables.Single(x => x.Symbol == "B").DeviceId);
        Assert.Equal("DEV-002", result.Project.Variables.Single(x => x.Symbol == "C").DeviceId);
        Assert.Contains(result.Diagnostics, x => x.Code == "REQ_UNKNOWN_DEVICE_REFERENCE");
        Assert.Contains(result.Diagnostics, x => x.Code == "REQ_DUPLICATE_ENTITY_ID");
    }

    [Fact]
    public async Task Analyzer_removes_provider_device_vendor_extensions_and_emits_warning()
    {
        var provider = new StubRequirementProvider(Proposal(
            devices: new[]
            {
                new EngineeringDevice
                {
                    Id = "conv",
                    Name = "Conveyor",
                    VendorExtensions = new Dictionary<string, string>
                    {
                        ["vendorBlock"] = "KV_MOV",
                        ["oemSlot"] = "3"
                    }
                },
                new EngineeringDevice
                {
                    Id = "sensor",
                    Name = "Sensor",
                    VendorExtensions = new Dictionary<string, string>()
                }
            }));
        var analyzer = new RequirementAnalyzer(provider);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest("Run conveyor."));
        var json = EngineeringJson.Serialize(result.Project);

        Assert.All(result.Project.Devices, device => Assert.Empty(device.VendorExtensions));
        Assert.DoesNotContain("vendorBlock", json, StringComparison.Ordinal);
        Assert.DoesNotContain("KV_MOV", json, StringComparison.Ordinal);
        var warning = Assert.Single(result.Diagnostics, x => x.Code == "REQ_VENDOR_EXTENSION_REMOVED");
        Assert.Equal(Models.DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal("devices[0].vendorExtensions", warning.Path);
        Assert.Contains("conv", warning.Message, StringComparison.Ordinal);
        Assert.True(result.RequiresEngineerReview);
        Assert.False(result.NativeVendorArtifactGenerated);
    }

    private static RequirementAnalysisProposal Proposal(
        IReadOnlyList<EngineeringRequirement>? requirements = null,
        IReadOnlyList<EngineeringVariable>? variables = null,
        IReadOnlyList<EngineeringDevice>? devices = null,
        IReadOnlyList<StateMachine>? stateMachines = null,
        IReadOnlyList<InterlockDefinition>? interlocks = null,
        IReadOnlyList<AlarmDefinition>? alarms = null,
        IReadOnlyList<string>? questions = null,
        string? description = null) => new(
            requirements ?? Array.Empty<EngineeringRequirement>(),
            variables ?? Array.Empty<EngineeringVariable>(),
            devices ?? Array.Empty<EngineeringDevice>(),
            stateMachines ?? Array.Empty<StateMachine>(),
            interlocks ?? Array.Empty<InterlockDefinition>(),
            alarms ?? Array.Empty<AlarmDefinition>(),
            questions ?? Array.Empty<string>(),
            description);

    private sealed class StubRequirementProvider(RequirementAnalysisProposal? proposal) : IRequirementAnalysisProvider
    {
        public int CallCount { get; private set; }

        public Task<RequirementAnalysisProposal> ProposeAsync(
            RequirementAnalysisRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(proposal!);
        }
    }

    private sealed class CancelDuringProvider(CancellationTokenSource cts) : IRequirementAnalysisProvider
    {
        public Task<RequirementAnalysisProposal> ProposeAsync(
            RequirementAnalysisRequest request,
            CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            return Task.FromResult(RequirementAnalysisProposal.Empty);
        }
    }
}
