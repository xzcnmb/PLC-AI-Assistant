using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Tests;

/// <summary>
/// Deterministic property-style coverage for bounded Ladder IR graphs. These tests use
/// generated examples rather than an external property-testing package so CI remains offline.
/// </summary>
public sealed class LadderIrPropertyTests
{
    private const int Seed = 0x51A77E;
    private const int GeneratedPrograms = 48;

    [Fact]
    public void Generated_valid_programs_round_trip_without_changing_ir_semantics()
    {
        Random random = new(Seed);

        for (int sample = 0; sample < GeneratedPrograms; sample++)
        {
            (LadderProgram program, EngineeringVariable[] variables) = CreateProgram(random, sample);
            string json = EngineeringJson.Serialize(program);
            LadderProgram copy = Assert.IsType<LadderProgram>(EngineeringJson.Deserialize<LadderProgram>(json));

            AssertProgramSemanticallyEqual(program, copy);
            Assert.Equal(json, EngineeringJson.Serialize(copy));

            LadderValidationResult result = LadderValidator.Validate(copy, variables);
            Assert.True(result.Passed, Describe(sample, result));
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        }
    }

    [Fact]
    public void Generated_unknown_connection_references_are_rejected_deterministically()
    {
        Random random = new(Seed);

        for (int sample = 0; sample < GeneratedPrograms; sample++)
        {
            (LadderProgram validProgram, EngineeringVariable[] variables) = CreateProgram(random, sample);
            LadderProgram invalidProgram = ReplaceFirstConnectionTarget(validProgram, $"missing_{sample}");

            LadderValidationResult first = LadderValidator.Validate(invalidProgram, variables);
            LadderValidationResult repeated = LadderValidator.Validate(invalidProgram, variables);

            Assert.False(first.Passed, $"Generated invalid program {sample} unexpectedly passed validation.");
            Assert.Contains(first.Diagnostics, diagnostic => diagnostic.Code == "E_UNKNOWN_NODE");
            Assert.Equal(
                first.Diagnostics.Select(FormatDiagnostic),
                repeated.Diagnostics.Select(FormatDiagnostic));
        }
    }

    private static (LadderProgram Program, EngineeringVariable[] Variables) CreateProgram(Random random, int sample)
    {
        int networkCount = random.Next(1, 5);
        var networks = new List<LadderNetwork>(networkCount);
        var variables = new List<EngineeringVariable>();

        for (int networkIndex = 0; networkIndex < networkCount; networkIndex++)
        {
            string networkId = $"N{sample:D3}_{networkIndex:D2}";
            int contactCount = random.Next(1, 8);
            var nodes = new List<LadderNode>(contactCount + 2)
            {
                new()
                {
                    Id = $"rail_{networkIndex}",
                    Kind = LadderElementKind.PowerRailLeft,
                    Ports = new[] { new LadderPort("out", "out") },
                    Comment = "source"
                }
            };

            for (int contactIndex = 0; contactIndex < contactCount; contactIndex++)
            {
                string symbol = $"Input_{sample}_{networkIndex}_{contactIndex}";
                LadderElementKind contactKind = random.Next(2) == 0
                    ? LadderElementKind.NormallyOpenContact
                    : LadderElementKind.NormallyClosedContact;
                nodes.Add(new LadderNode
                {
                    Id = $"contact_{networkIndex}_{contactIndex}",
                    Kind = contactKind,
                    Variable = symbol,
                    Ports = new[] { new LadderPort("in", "in"), new LadderPort("out", "out") },
                    SourceRequirementIds = new[] { $"REQ-{sample:D3}" },
                    Comment = $"contact {contactIndex}"
                });
                variables.Add(new EngineeringVariable
                {
                    Symbol = symbol,
                    DataType = PlcDataType.Bool,
                    Direction = EngineeringVariableDirection.Input,
                    SourceRequirementIds = new[] { $"REQ-{sample:D3}" }
                });
            }

            nodes.Add(new LadderNode
            {
                Id = $"coil_{networkIndex}",
                Kind = LadderElementKind.OutputCoil,
                Variable = $"Output_{sample}_{networkIndex}",
                Ports = new[] { new LadderPort("in", "in") },
                SourceRequirementIds = new[] { $"REQ-{sample:D3}" },
                Comment = "generated output"
            });
            variables.Add(new EngineeringVariable
            {
                Symbol = $"Output_{sample}_{networkIndex}",
                DataType = PlcDataType.Bool,
                Direction = EngineeringVariableDirection.Output,
                SourceRequirementIds = new[] { $"REQ-{sample:D3}" }
            });

            var connections = new List<LadderConnection>(nodes.Count - 1);
            for (int nodeIndex = 0; nodeIndex < nodes.Count - 1; nodeIndex++)
            {
                connections.Add(new LadderConnection(
                    Id: $"wire_{networkIndex}_{nodeIndex}",
                    SourceNodeId: nodes[nodeIndex].Id,
                    SourcePortId: "out",
                    TargetNodeId: nodes[nodeIndex + 1].Id,
                    TargetPortId: "in"));
            }

            networks.Add(new LadderNetwork
            {
                Id = networkId,
                Title = $"Generated network {networkIndex}",
                Comment = $"seed={Seed}; sample={sample}; network={networkIndex}",
                Nodes = nodes,
                Connections = connections
            });
        }

        return (
            new LadderProgram
            {
                SchemaVersion = "1.0",
                ProgramId = $"P{sample:D3}",
                Networks = networks
            },
            variables.ToArray());
    }

    private static LadderProgram ReplaceFirstConnectionTarget(LadderProgram program, string unknownNodeId)
    {
        LadderNetwork first = Assert.Single(program.Networks.Take(1));
        Assert.NotEmpty(first.Connections);
        var replacementNetwork = new LadderNetwork
        {
            Id = first.Id,
            Title = first.Title,
            Comment = first.Comment,
            Nodes = first.Nodes,
            Connections = first.Connections
                .Select((connection, index) => index == 0
                    ? connection with { TargetNodeId = unknownNodeId }
                    : connection)
                .ToArray()
        };

        return new LadderProgram
        {
            SchemaVersion = program.SchemaVersion,
            ProgramId = program.ProgramId,
            Networks = new[] { replacementNetwork }.Concat(program.Networks.Skip(1)).ToArray()
        };
    }

    private static void AssertProgramSemanticallyEqual(LadderProgram expected, LadderProgram actual)
    {
        Assert.Equal(expected.SchemaVersion, actual.SchemaVersion);
        Assert.Equal(expected.ProgramId, actual.ProgramId);
        Assert.Equal(expected.Networks.Count, actual.Networks.Count);

        for (int networkIndex = 0; networkIndex < expected.Networks.Count; networkIndex++)
        {
            LadderNetwork left = expected.Networks[networkIndex];
            LadderNetwork right = actual.Networks[networkIndex];
            Assert.Equal(left.Id, right.Id);
            Assert.Equal(left.Title, right.Title);
            Assert.Equal(left.Comment, right.Comment);
            Assert.Equal(left.Nodes.Count, right.Nodes.Count);
            Assert.Equal(left.Connections, right.Connections);

            for (int nodeIndex = 0; nodeIndex < left.Nodes.Count; nodeIndex++)
            {
                LadderNode leftNode = left.Nodes[nodeIndex];
                LadderNode rightNode = right.Nodes[nodeIndex];
                Assert.Equal(leftNode.Id, rightNode.Id);
                Assert.Equal(leftNode.Kind, rightNode.Kind);
                Assert.Equal(leftNode.Variable, rightNode.Variable);
                Assert.Equal(leftNode.Comment, rightNode.Comment);
                Assert.Equal(leftNode.Ports, rightNode.Ports);
                Assert.Equal(leftNode.SourceRequirementIds, rightNode.SourceRequirementIds);
                Assert.Equal(
                    leftNode.Parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal),
                    rightNode.Parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal));
            }
        }
    }

    private static string FormatDiagnostic(EngineeringDiagnostic diagnostic)
        => $"{diagnostic.Code}|{diagnostic.Severity}|{diagnostic.Path}|{diagnostic.Message}";

    private static string Describe(int sample, LadderValidationResult result)
        => $"Generated program {sample} failed validation: {string.Join("; ", result.Diagnostics.Select(FormatDiagnostic))}";
}
