using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Tests;

public sealed class EngineeringDomainAndLadderTests
{
    [Fact]
    public void Project_json_round_trip_preserves_schema_and_enum_values()
    {
        var project = new EngineeringProject
        {
            SchemaVersion = "1.0",
            ProjectId = "line01",
            Name = "Conveyor",
            Vendor = PlcVendor.Keyence,
            Variables = new[] { new EngineeringVariable { Symbol = "Start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input } },
            Requirements = new[] { new EngineeringRequirement { Id = "REQ-1", Title = "Start", ExpectedBehavior = "Run" } }
        };

        var json = EngineeringJson.Serialize(project);
        var copy = EngineeringJson.Deserialize<EngineeringProject>(json);

        Assert.NotNull(copy);
        Assert.Equal(project.ProjectId, copy!.ProjectId);
        Assert.Equal(PlcVendor.Keyence, copy.Vendor);
        Assert.Contains("schemaVersion", json);
        Assert.DoesNotContain("StartButton", json);
    }

    [Fact]
    public void Project_validator_reports_duplicate_and_unknown_references()
    {
        var project = new EngineeringProject
        {
            ProjectId = "p",
            Name = "P",
            Variables = new[] { new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool }, new EngineeringVariable { Symbol = "run", DataType = PlcDataType.Bool } },
            Devices = new[] { new EngineeringDevice { Id = "motor", Name = "Motor", CommandVariables = new[] { "Missing" } } },
            StateMachines = new[] { new StateMachine { Id = "sm", InitialStateId = "missing", States = new[] { new StateDefinition { Id = "idle", Name = "Idle" } } } }
        };

        var diagnostics = EngineeringModelValidator.Validate(project);

        Assert.Contains(diagnostics, x => x.Code == "E_DUPLICATE_VARIABLE");
        Assert.Contains(diagnostics, x => x.Code == "E_UNKNOWN_VARIABLE");
        Assert.Contains(diagnostics, x => x.Code == "E_UNKNOWN_INITIAL_STATE");
    }

    [Fact]
    public void Ladder_validator_rejects_unknown_nodes_and_variables()
    {
        var program = new LadderProgram
        {
            ProgramId = "MAIN",
            Networks = new[]
            {
                new LadderNetwork
                {
                    Id = "N1",
                    Nodes = new[]
                    {
                        new LadderNode { Id = "contact", Kind = LadderElementKind.NormallyOpenContact, Variable = "Unknown" },
                        new LadderNode { Id = "coil", Kind = LadderElementKind.OutputCoil, Variable = "Run" }
                    },
                    Connections = new[] { new LadderConnection("c1", "contact", "out", "missing", "in") }
                }
            }
        };

        var result = LadderValidator.Validate(program, new[] { new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool } });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, x => x.Code == "E_UNKNOWN_VARIABLE");
        Assert.Contains(result.Diagnostics, x => x.Code == "E_UNKNOWN_NODE");
    }

    [Fact]
    public void Ladder_json_round_trip_preserves_connection_semantics()
    {
        var program = new LadderProgram
        {
            ProgramId = "MAIN",
            Networks = new[] { new LadderNetwork { Id = "N1", Nodes = new[] { new LadderNode { Id = "p", Kind = LadderElementKind.PowerRailLeft } }, Connections = Array.Empty<LadderConnection>() } }
        };

        var json = EngineeringJson.Serialize(program);
        var copy = EngineeringJson.Deserialize<LadderProgram>(json);

        Assert.NotNull(copy);
        Assert.Equal("N1", copy!.Networks.Single().Id);
        Assert.Equal(LadderElementKind.PowerRailLeft, copy.Networks.Single().Nodes.Single().Kind);
    }

    [Fact]
    public void Project_validator_reports_interlock_alarm_and_trace_problems()
    {
        var project = new EngineeringProject
        {
            ProjectId = "p",
            Name = "P",
            Requirements = new[] { new EngineeringRequirement { Id = "REQ-1", Title = "Run", ExpectedBehavior = "Run" } },
            Variables = new[]
            {
                new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool, SourceRequirementIds = new[] { "REQ-404" }, DeviceId = "ghost" }
            },
            Devices = new[]
            {
                new EngineeringDevice { Id = "motor", Name = "Motor", CommandVariables = new[] { "Run" }, InterlockIds = new[] { "IL-404" } }
            },
            StateMachines = new[]
            {
                new StateMachine
                {
                    Id = "sm",
                    InitialStateId = "idle",
                    States = new[] { new StateDefinition { Id = "idle", Name = "Idle" } },
                    Transitions = new[]
                    {
                        new StateTransition { Id = "t1", FromStateId = "idle", ToStateId = "idle", Condition = "always" },
                        new StateTransition { Id = "T1", FromStateId = "idle", ToStateId = "idle", Condition = "again" }
                    }
                }
            },
            Interlocks = new[]
            {
                new InterlockDefinition { Id = "IL-1", Name = "Guard", Condition = "guard closed" },
                new InterlockDefinition { Id = "il-1", Name = "Guard2", Condition = "", SourceRequirementIds = new[] { "REQ-404" } }
            },
            Alarms = new[]
            {
                new AlarmDefinition { Id = "AL-1", Name = "Overload", Trigger = "", SourceRequirementIds = new[] { "REQ-404" } }
            }
        };

        var diagnostics = EngineeringModelValidator.Validate(project);

        Assert.Contains(diagnostics, x => x.Code == "E_DUPLICATE_INTERLOCK");
        Assert.Contains(diagnostics, x => x.Code == "E_DUPLICATE_TRANSITION");
        Assert.Contains(diagnostics, x => x.Code == "E_UNKNOWN_INTERLOCK");
        Assert.Contains(diagnostics, x => x.Code == "E_UNKNOWN_DEVICE");
        Assert.Contains(diagnostics, x => x.Code == "E_UNKNOWN_REQUIREMENT" && x.Path == "variables[Run]");
        Assert.Contains(diagnostics, x => x.Code == "E_UNKNOWN_REQUIREMENT" && x.Path == "interlocks[il-1]");
        Assert.Contains(diagnostics, x => x.Code == "E_UNKNOWN_REQUIREMENT" && x.Path == "alarms[AL-1]");
        Assert.Contains(diagnostics, x => x.Code == "E_REQUIRED" && x.Path == "interlocks[il-1].condition");
        Assert.Contains(diagnostics, x => x.Code == "E_REQUIRED" && x.Path == "alarms[AL-1].trigger");
        Assert.Equal(3, diagnostics.Count(x => x.Code == "E_UNKNOWN_REQUIREMENT"));
    }

    [Fact]
    public void Domain_json_round_trip_preserves_devices_state_machines_interlocks_and_alarms()
    {
        var project = new EngineeringProject
        {
            ProjectId = "line01",
            Name = "Conveyor",
            Requirements = new[] { new EngineeringRequirement { Id = "REQ-1", Title = "Run", ExpectedBehavior = "Run" } },
            Variables = new[]
            {
                new EngineeringVariable { Symbol = "RunCmd", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output, DeviceId = "motor", SourceRequirementIds = new[] { "REQ-1" } },
                new EngineeringVariable { Symbol = "RunFb", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input, DeviceId = "motor" }
            },
            Devices = new[]
            {
                new EngineeringDevice
                {
                    Id = "motor",
                    Name = "Motor",
                    Kind = EngineeringDeviceKind.Motor,
                    CommandVariables = new[] { "RunCmd" },
                    FeedbackVariables = new[] { "RunFb" },
                    TimeoutMs = 500,
                    ManualAllowed = true,
                    FaultVariable = "RunFb"
                }
            },
            StateMachines = new[]
            {
                new StateMachine
                {
                    Id = "sm",
                    Name = "Conveyor",
                    InitialStateId = "idle",
                    States = new[] { new StateDefinition { Id = "idle", Name = "Idle" }, new StateDefinition { Id = "fault", Name = "Fault", IsFault = true } },
                    Transitions = new[] { new StateTransition { Id = "t1", FromStateId = "idle", ToStateId = "fault", Condition = "RunFb stuck", Priority = 1 } }
                }
            },
            Interlocks = new[] { new InterlockDefinition { Id = "IL-1", Name = "Guard", Condition = "guard closed", InhibitActions = new[] { "RunCmd" }, SourceRequirementIds = new[] { "REQ-1" } } },
            Alarms = new[] { new AlarmDefinition { Id = "AL-1", Name = "Overload", Trigger = "RunFb stuck", Message = "Motor overload", RequiresReset = true, ResetCondition = "reset command", SourceRequirementIds = new[] { "REQ-1" } } }
        };

        var json = EngineeringJson.Serialize(project);
        var copy = EngineeringJson.Deserialize<EngineeringProject>(json);

        Assert.NotNull(copy);
        var device = copy!.Devices.Single();
        Assert.Equal(EngineeringDeviceKind.Motor, device.Kind);
        Assert.Equal(500, device.TimeoutMs);
        Assert.True(device.ManualAllowed);
        var machine = copy.StateMachines.Single();
        Assert.Equal("fault", machine.Transitions.Single().ToStateId);
        Assert.True(machine.States.Single(x => x.Id == "fault").IsFault);
        var interlock = copy.Interlocks.Single();
        Assert.Equal(new[] { "RunCmd" }, interlock.InhibitActions);
        Assert.Equal(new[] { "REQ-1" }, interlock.SourceRequirementIds);
        var alarm = copy.Alarms.Single();
        Assert.True(alarm.RequiresReset);
        Assert.Equal("reset command", alarm.ResetCondition);
        Assert.Equal(EngineeringVariableDirection.Output, copy.Variables.Single(x => x.Symbol == "RunCmd").Direction);
        Assert.Empty(EngineeringModelValidator.Validate(copy));
    }

    [Fact]
    public void Project_validator_tolerates_null_collections_from_json()
    {
        var json = """{"schemaVersion":"1.0","projectId":"p","name":"P","requirements":null,"variables":null,"devices":null,"stateMachines":null,"interlocks":null,"alarms":null}""";
        var project = EngineeringJson.Deserialize<EngineeringProject>(json);

        Assert.NotNull(project);
        var diagnostics = EngineeringModelValidator.Validate(project!);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void Ladder_validator_accepts_declared_ports_and_directions()
    {
        var program = new LadderProgram
        {
            ProgramId = "MAIN",
            Networks = new[]
            {
                new LadderNetwork
                {
                    Id = "N1",
                    Nodes = new[]
                    {
                        new LadderNode
                        {
                            Id = "contact",
                            Kind = LadderElementKind.NormallyOpenContact,
                            Variable = "Run",
                            Ports = new[] { new LadderPort("p1", "in"), new LadderPort("p2", "out") }
                        },
                        new LadderNode
                        {
                            Id = "coil",
                            Kind = LadderElementKind.OutputCoil,
                            Variable = "Done",
                            Ports = new[] { new LadderPort("p1", "in") }
                        }
                    },
                    Connections = new[] { new LadderConnection("c1", "contact", "p2", "coil", "p1") }
                }
            }
        };

        var result = LadderValidator.Validate(program, new[] { new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool }, new EngineeringVariable { Symbol = "Done", DataType = PlcDataType.Bool } });

        Assert.True(result.Passed);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Ladder_validator_flags_undeclared_and_misdirected_ports_as_warnings()
    {
        var program = new LadderProgram
        {
            ProgramId = "MAIN",
            Networks = new[]
            {
                new LadderNetwork
                {
                    Id = "N1",
                    Nodes = new[]
                    {
                        new LadderNode
                        {
                            Id = "contact",
                            Kind = LadderElementKind.NormallyOpenContact,
                            Variable = "Run",
                            Ports = new[] { new LadderPort("p1", "in"), new LadderPort("p2", "out") }
                        },
                        new LadderNode
                        {
                            Id = "coil",
                            Kind = LadderElementKind.OutputCoil,
                            Variable = "Done",
                            Ports = new[] { new LadderPort("p1", "out") }
                        }
                    },
                    Connections = new[]
                    {
                        new LadderConnection("c1", "contact", "p2", "coil", "p1"),
                        new LadderConnection("c2", "contact", "pX", "coil", "p1")
                    }
                }
            }
        };

        var result = LadderValidator.Validate(program);

        Assert.True(result.Passed);
        Assert.Contains(result.Diagnostics, x => x.Code == "E_UNKNOWN_PORT" && x.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(result.Diagnostics, x => x.Code == "E_PORT_DIRECTION" && x.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Ladder_validator_requires_connection_ids_and_rejects_self_connections()
    {
        var program = new LadderProgram
        {
            ProgramId = "MAIN",
            Networks = new[]
            {
                new LadderNetwork
                {
                    Id = "N1",
                    Nodes = new[] { new LadderNode { Id = "p", Kind = LadderElementKind.PowerRailLeft } },
                    Connections = new[]
                    {
                        new LadderConnection("c1", "p", "out", "p", "in"),
                        new LadderConnection("C1", "p", "out", "p", "in"),
                        new LadderConnection("", "p", "out", "p", "in")
                    }
                }
            }
        };

        var result = LadderValidator.Validate(program);

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, x => x.Code == "E_DUPLICATE_CONNECTION");
        Assert.Contains(result.Diagnostics, x => x.Code == "E_REQUIRED_ID");
        Assert.Equal(3, result.Diagnostics.Count(x => x.Code == "E_SELF_CONNECTION"));
        Assert.DoesNotContain(result.Diagnostics, x => x.Code == "E_UNKNOWN_NODE");
    }

    [Fact]
    public void Ladder_json_round_trip_preserves_ports_parameters_and_trace_links()
    {
        var program = new LadderProgram
        {
            ProgramId = "MAIN",
            Networks = new[]
            {
                new LadderNetwork
                {
                    Id = "N1",
                    Title = "Delay",
                    Comment = "Timer network",
                    Nodes = new[]
                    {
                        new LadderNode
                        {
                            Id = "timer",
                            Kind = LadderElementKind.TimerOn,
                            Parameters = new Dictionary<string, string> { ["preset"] = "T#2s" },
                            Ports = new[] { new LadderPort("in", "in"), new LadderPort("out", "out"), new LadderPort("q", "out") },
                            SourceRequirementIds = new[] { "REQ-1" },
                            Comment = "Delay on"
                        },
                        new LadderNode { Id = "rail", Kind = LadderElementKind.PowerRailLeft }
                    },
                    Connections = new[] { new LadderConnection("c1", "rail", "out", "timer", "in") }
                }
            }
        };

        var json = EngineeringJson.Serialize(program);
        var copy = EngineeringJson.Deserialize<LadderProgram>(json);

        Assert.NotNull(copy);
        var network = copy!.Networks.Single();
        Assert.Equal("Delay", network.Title);
        Assert.Equal("Timer network", network.Comment);
        var timer = network.Nodes.Single(x => x.Id == "timer");
        Assert.Equal("T#2s", timer.Parameters["preset"]);
        Assert.Equal(3, timer.Ports.Count);
        Assert.Equal("out", timer.Ports.Single(x => x.Id == "out").Direction);
        Assert.Equal(new[] { "REQ-1" }, timer.SourceRequirementIds);
        Assert.Equal("Delay on", timer.Comment);
        var connection = network.Connections.Single();
        Assert.Equal("rail", connection.SourceNodeId);
        Assert.Equal("out", connection.SourcePortId);
        Assert.Equal("timer", connection.TargetNodeId);
        Assert.Equal("in", connection.TargetPortId);
    }

    [Fact]
    public void Ladder_validator_rejects_non_bool_contact_and_coil_variables()
    {
        var program = new LadderProgram
        {
            ProgramId = "MAIN",
            Networks = new[]
            {
                new LadderNetwork
                {
                    Id = "N1",
                    Nodes = new[]
                    {
                        new LadderNode { Id = "contact", Kind = LadderElementKind.NormallyOpenContact, Variable = "CounterValue" },
                        new LadderNode { Id = "setcoil", Kind = LadderElementKind.SetCoil, Variable = "Run" },
                        new LadderNode { Id = "counter", Kind = LadderElementKind.CounterUp, Variable = "CounterValue" }
                    }
                }
            }
        };

        var result = LadderValidator.Validate(program, new[]
        {
            new EngineeringVariable { Symbol = "CounterValue", DataType = PlcDataType.Int16 },
            new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool }
        });

        Assert.False(result.Passed);
        var mismatch = Assert.Single(result.Diagnostics, x => x.Code == "E_TYPE_MISMATCH");
        Assert.Equal(DiagnosticSeverity.Error, mismatch.Severity);
        Assert.Equal("networks[N1].nodes[contact]", mismatch.Path);
        Assert.DoesNotContain(result.Diagnostics, x => x.Code == "E_UNKNOWN_VARIABLE");
    }

    [Fact]
    public void Ladder_validator_reports_null_variable_entries_instead_of_throwing()
    {
        var program = new LadderProgram
        {
            ProgramId = "MAIN",
            Networks = new[]
            {
                new LadderNetwork
                {
                    Id = "N1",
                    Nodes = new[]
                    {
                        new LadderNode { Id = "contact", Kind = LadderElementKind.NormallyOpenContact, Variable = "Run" }
                    }
                }
            }
        };

        var result = LadderValidator.Validate(program, new EngineeringVariable?[] { null, new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool } });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, x => x.Code == "E_NULL_ENTRY" && x.Path == "variables");
        Assert.DoesNotContain(result.Diagnostics, x => x.Code == "E_UNKNOWN_VARIABLE");
        Assert.DoesNotContain(result.Diagnostics, x => x.Code == "E_TYPE_MISMATCH");
    }

    [Fact]
    public void Ladder_validator_tolerates_null_entries_from_json()
    {
        var json = """{"schemaVersion":"1.0","programId":"MAIN","networks":[{"id":"N1","nodes":[null],"connections":[null]}]}""";
        var program = EngineeringJson.Deserialize<LadderProgram>(json);

        Assert.NotNull(program);
        var result = LadderValidator.Validate(program!);

        Assert.False(result.Passed);
        Assert.Equal(2, result.Diagnostics.Count(x => x.Code == "E_NULL_ENTRY"));

        var nullNetworks = EngineeringJson.Deserialize<LadderProgram>("""{"schemaVersion":"1.0","programId":"MAIN","networks":null}""");
        Assert.NotNull(nullNetworks);
        var emptyResult = LadderValidator.Validate(nullNetworks!);
        Assert.True(emptyResult.Passed);
        Assert.Empty(emptyResult.Diagnostics);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("2.0")]
    [InlineData("99.0")]
    public void Project_validator_rejects_unsupported_or_missing_schema_version(string? schemaVersion)
    {
        var project = new EngineeringProject
        {
            SchemaVersion = schemaVersion!,
            ProjectId = "p",
            Name = "P"
        };

        var diagnostics = EngineeringModelValidator.Validate(project);

        var versionDiagnostic = Assert.Single(diagnostics, x => x.Code == "E_SCHEMA_VERSION");
        Assert.Equal("schemaVersion", versionDiagnostic.Path);
        Assert.Equal(DiagnosticSeverity.Error, versionDiagnostic.Severity);
        Assert.False(EngineeringModelValidator.IsSupportedSchemaVersion(schemaVersion));
        Assert.Single(EngineeringModelValidator.ValidateSchemaVersion(schemaVersion, "$.schemaVersion"),
            x => x.Code == "E_SCHEMA_VERSION" && x.Path == "$.schemaVersion");
    }

    [Fact]
    public void Project_validator_reports_null_entries_across_all_collections_without_spurious_required_id()
    {
        var json = """
        {
          "schemaVersion": "1.0",
          "projectId": "p",
          "name": "P",
          "requirements": [null],
          "variables": [null],
          "devices": [null],
          "stateMachines": [
            null,
            {
              "id": "sm",
              "name": "SM",
              "initialStateId": "idle",
              "states": [null, { "id": "idle", "name": "Idle" }],
              "transitions": [null]
            }
          ],
          "interlocks": [null],
          "alarms": [null]
        }
        """;

        var project = EngineeringJson.Deserialize<EngineeringProject>(json);
        Assert.NotNull(project);

        var diagnostics = EngineeringModelValidator.Validate(project!);

        Assert.Equal(8, diagnostics.Count(x => x.Code == "E_NULL_ENTRY"));
        Assert.Contains(diagnostics, x => x.Code == "E_NULL_ENTRY" && x.Path == "requirements");
        Assert.Contains(diagnostics, x => x.Code == "E_NULL_ENTRY" && x.Path == "variables");
        Assert.Contains(diagnostics, x => x.Code == "E_NULL_ENTRY" && x.Path == "devices");
        Assert.Contains(diagnostics, x => x.Code == "E_NULL_ENTRY" && x.Path == "stateMachines");
        Assert.Contains(diagnostics, x => x.Code == "E_NULL_ENTRY" && x.Path == "stateMachines[sm].states");
        Assert.Contains(diagnostics, x => x.Code == "E_NULL_ENTRY" && x.Path == "stateMachines[sm].transitions");
        Assert.Contains(diagnostics, x => x.Code == "E_NULL_ENTRY" && x.Path == "interlocks");
        Assert.Contains(diagnostics, x => x.Code == "E_NULL_ENTRY" && x.Path == "alarms");
        Assert.DoesNotContain(diagnostics, x => x.Code == "E_REQUIRED_ID");
        Assert.False(EngineeringModelValidator.HasValidProjectShape(project!));
    }

    [Fact]
    public void Project_validator_strict_rejects_null_top_level_and_nested_collections()
    {
        var nullCollectionsJson = """{"schemaVersion":"1.0","projectId":"p","name":"P","requirements":null,"variables":null,"devices":null,"stateMachines":null,"interlocks":null,"alarms":null,"vendorExtensions":null}""";
        var projectWithNullCollections = EngineeringJson.Deserialize<EngineeringProject>(nullCollectionsJson)!;

        Assert.Empty(EngineeringModelValidator.Validate(projectWithNullCollections));
        Assert.False(EngineeringModelValidator.HasValidProjectShape(projectWithNullCollections));
        Assert.Contains(EngineeringModelValidator.ValidateStrict(projectWithNullCollections),
            x => x.Code == "E_NULL_ENTRY" && x.Path == "$");

        var nullNestedJson = """{"schemaVersion":"1.0","projectId":"p","name":"P","devices":[{"id":"d1","name":"D1","commandVariables":null,"feedbackVariables":[]}]}""";
        var projectWithNullNested = EngineeringJson.Deserialize<EngineeringProject>(nullNestedJson)!;

        Assert.False(EngineeringModelValidator.HasValidProjectShape(projectWithNullNested));
        Assert.Contains(EngineeringModelValidator.ValidateStrict(projectWithNullNested),
            x => x.Code == "E_NULL_ENTRY" && x.Path == "$");
    }
}
