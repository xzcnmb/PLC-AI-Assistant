using System.Collections;
using System.Globalization;
using System.Xml.Linq;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Rendering;

namespace PlcMcp.Engineering.Tests;

/// <summary>
/// Covers the preview-only contract of <see cref="LadderSvgRenderer"/>: deterministic layout,
/// series and parallel wiring, per-kind glyphs, escaped XML, node/network diagnostics, and the
/// hard resource budgets that stop an oversized IR from becoming an oversized SVG.
/// </summary>
public sealed class LadderSvgRendererTests
{
    // CJK operand that exercises the wide-character width estimate. Escaped so this file stays ASCII.
    private const string WideOperand = "\u624b\u52a8\u4e92\u9501\u53cd\u9988\u53d8\u91cf\u8d85\u957f\u540d\u79f0";

    [Fact]
    public void Render_IsDeterministic_AndMarksPreviewAsNonNative()
    {
        var program = ProgramOf(NetworkOf("n1", "Start & run", null,
            new[]
            {
                Node("coil", LadderElementKind.OutputCoil, "Motor<Run>"),
                Node("contact", LadderElementKind.NormallyOpenContact, "Start")
            },
            new[] { Conn("c1", "contact", "coil") }));

        var renderer = new LadderSvgRenderer();
        var first = renderer.Render(program);
        var second = renderer.Render(program);

        Assert.True(first.Success);
        Assert.True(first.IsPreview);
        Assert.Contains("Preview only", first.PreviewDisclaimer, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(first.Svg, second.Svg);
        Assert.Contains("data-preview=\"true\"", first.Svg);
        Assert.Contains("data-vendor-native=\"false\"", first.Svg);
        Assert.Contains("data-truncated=\"false\"", first.Svg);
        Assert.Contains("Start &amp; run", first.Svg);
        Assert.Contains("Motor&lt;Run&gt;", first.Svg);
        Assert.DoesNotContain("<script", first.Svg);
        Assert.NotNull(Parse(first));
    }

    [Fact]
    public void Render_IsIndependentOfInputOrder()
    {
        var nodes = new[]
        {
            Node("d", LadderElementKind.OutputCoil, "Out"),
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("c", LadderElementKind.NormallyOpenContact, "C"),
            Node("b", LadderElementKind.NormallyClosedContact, "B")
        };
        var connections = new[]
        {
            Conn("w3", "c", "d"),
            Conn("w1", "a", "b"),
            Conn("w4", "b", "d"),
            Conn("w2", "a", "c")
        };

        var forward = ProgramOf(NetworkOf("net", null, null, nodes, connections));
        var reversed = ProgramOf(NetworkOf("net", null, null, nodes.Reverse().ToArray(), connections.Reverse().ToArray()));

        var renderer = new LadderSvgRenderer();
        Assert.Equal(renderer.Render(forward).Svg, renderer.Render(reversed).Svg);
    }

    [Fact]
    public void Render_MarksEveryNetworkGroupAsPreviewOnly()
    {
        var result = new LadderSvgRenderer().Render(ProgramOf(
            NetworkOf("a", null, null, new[] { Node("x", LadderElementKind.NormallyOpenContact, "X") }),
            NetworkOf("b", null, null, new[] { Node("y", LadderElementKind.OutputCoil, "Y") })));

        var groups = Parse(result).Descendants().Where(e => e.Attribute("data-network-id") != null).ToList();
        Assert.Equal(2, groups.Count);
        Assert.All(groups, g =>
        {
            Assert.Equal("false", (string?)g.Attribute("data-vendor-native"));
            Assert.Equal("true", (string?)g.Attribute("data-preview"));
        });

        Assert.Contains("PREVIEW ONLY", result.Svg);
        Assert.Contains("not a vendor-native", result.Svg);
    }

    [Fact]
    public void Render_EscapesMarkupAndNeutralizesAttributeBreakout()
    {
        var node = new LadderNode
        {
            Id = "n\"1",
            Kind = LadderElementKind.NormallyOpenContact,
            Variable = "<img src=x onerror=alert(1)>",
            Comment = "]]>",
            Parameters = new Dictionary<string, string> { ["\"x\""] = "<y>" }
        };
        var program = new LadderProgram
        {
            ProgramId = "p\" onload=\"alert(1)",
            Networks = new[]
            {
                new LadderNetwork
                {
                    Id = "net\"><script>alert(1)</script>",
                    Title = "]]>&<\"'",
                    Comment = "a<b & c>d \"onclick=x\"",
                    Nodes = new[] { node }
                }
            }
        };

        var result = new LadderSvgRenderer().Render(program);
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", result.Svg);
        Assert.DoesNotContain("<script>alert", result.Svg);
        Assert.DoesNotContain("<img", result.Svg);
        Assert.DoesNotContain(document.Descendants().SelectMany(e => e.Attributes()),
            a => a.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(document.Descendants(), e => e.Name.LocalName == "script");
    }

    [Fact]
    public void Render_ReplacesIllegalXmlCharactersSoTheDocumentStaysParsable()
    {
        static string Ch(int code) => ((char)code).ToString();
        var dirty = "A" + Ch(0) + "B" + Ch(1) + "C" + Ch(27) + "D" + Ch(127) + "E" + Ch(0xFFFE) + "F" + Ch(0xD800) + "end";
        var program = ProgramOf(NetworkOf("net", "tab" + Ch(9) + "tab", "line" + Ch(10) + "break",
            new[] { Node("bad", LadderElementKind.OutputCoil, dirty) }));

        var result = new LadderSvgRenderer().Render(program);
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Contains("A" + Ch(0xFFFD) + "B", result.Svg, StringComparison.Ordinal);
        Assert.DoesNotContain("A" + Ch(0) + "B", result.Svg, StringComparison.Ordinal);
        Assert.DoesNotContain(Ch(1), result.Svg, StringComparison.Ordinal);
        Assert.DoesNotContain(Ch(27), result.Svg, StringComparison.Ordinal);
        Assert.DoesNotContain(Ch(0xFFFE), result.Svg, StringComparison.Ordinal);
        Assert.Equal("bad", (string?)NodeElement(document, "bad").Attribute("data-node-id"));
    }

    [Fact]
    public void Render_TruncatesLongLabelWithDiagnosticAndKeepsFullTextInTitle()
    {
        var program = ProgramOf(NetworkOf("net", null, null,
            new[] { Node("long", LadderElementKind.NormallyOpenContact, "CONVEYOR_2_OVERLOAD_FEEDBACK_DIGITAL_INPUT_WORD") }));

        var result = new LadderSvgRenderer().Render(program, new LadderSvgRenderOptions(NodeWidth: 40));
        var element = NodeElement(Parse(result), "long");

        Assert.True(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "LAY004");
        Assert.Equal("true", (string?)element.Attribute("data-label-truncated"));
        Assert.Contains("\u2026", element.ToString());
        Assert.Contains("CONVEYOR_2_OVERLOAD_FEEDBACK_DIGITAL_INPUT_WORD",
            element.Elements().First(e => e.Name.LocalName == "title").Value);
    }

    [Fact]
    public void Render_MeasuresWideCharactersAsFullEmAndDiagnosesOverflow()
    {
        var program = ProgramOf(NetworkOf("net", null, null,
            new[] { Node("cjk", LadderElementKind.NormallyOpenContact, WideOperand + WideOperand) }));

        var shortOperand = WideOperand[..6];
        var shortProgram = ProgramOf(NetworkOf("net", null, null,
            new[] { Node("cjk", LadderElementKind.NormallyOpenContact, shortOperand) }));
        var shortResult = new LadderSvgRenderer().Render(shortProgram);
        var longResult = new LadderSvgRenderer().Render(program);

        Assert.True(shortResult.Success);
        Assert.DoesNotContain(shortResult.Diagnostics, d => d.Code == "LAY004");
        Assert.Contains(shortOperand, shortResult.Svg);
        Assert.Contains(longResult.Diagnostics, d => d.Code == "LAY004");
    }
    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public void Budget_NodesPerNetworkIsHardCapped(int nodeCount, bool expectedSuccess)
    {
        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, Chain(nodeCount))),
            new LadderSvgRenderOptions(MaxNodesPerNetwork: 10));

        Assert.Equal(expectedSuccess, result.Success);
        Assert.Equal(!expectedSuccess, result.Diagnostics.Any(d => d.Code == "IR006"));
        if (!expectedSuccess)
        {
            Assert.True(result.Svg.Length < 8192, "A rejected IR must not produce a large SVG.");
        }
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void Budget_TotalNodesIsHardCappedAcrossNetworks(int networkCount, bool expectedSuccess)
    {
        var networks = Enumerable.Range(0, networkCount)
            .Select(i => NetworkOf("net" + i, null, null, Chain(10)))
            .ToArray();

        var result = new LadderSvgRenderer().Render(ProgramOf(networks),
            new LadderSvgRenderOptions(MaxNodesPerNetwork: 50, MaxTotalNodes: 20));

        Assert.Equal(expectedSuccess, result.Success);
        Assert.Equal(!expectedSuccess, result.Diagnostics.Any(d => d.Code == "IR014" && d.Message.Contains("net2")));
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void Budget_NetworkCountIsHardCapped(int networkCount, bool expectedSuccess)
    {
        var networks = Enumerable.Range(0, networkCount)
            .Select(i => NetworkOf("net" + i, null, null, new[] { Node("v" + i, LadderElementKind.NormallyOpenContact, "X") }))
            .ToArray();

        var result = new LadderSvgRenderer().Render(ProgramOf(networks), new LadderSvgRenderOptions(MaxNetworks: 3));

        Assert.Equal(expectedSuccess, result.Success);
        Assert.Equal(!expectedSuccess, result.Diagnostics.Any(d => d.Code == "IR003"));
    }
    [Fact]
    public void Budget_ConnectionCountsAreHardCapped()
    {
        LadderConnection[] Links(int network, int count)
            => Enumerable.Range(0, count).Select(i => Conn($"k{network}_{i:D2}", $"s{i:D2}", $"s{i + 1:D2}")).ToArray();

        var perNetwork = new LadderSvgRenderer().Render(
            ProgramOf(NetworkOf("net", null, null, Chain(8), Links(0, 6))),
            new LadderSvgRenderOptions(MaxConnectionsPerNetwork: 5));
        Assert.False(perNetwork.Success);
        Assert.Contains(perNetwork.Diagnostics, d => d.Code == "IR013");

        var total = new LadderSvgRenderer().Render(
            ProgramOf(NetworkOf("net0", null, null, Chain(8), Links(0, 5)), NetworkOf("net1", null, null, Chain(8), Links(1, 5))),
            new LadderSvgRenderOptions(MaxConnectionsPerNetwork: 50, MaxTotalConnections: 8));
        Assert.False(total.Success);
        Assert.Contains(total.Diagnostics, d => d.Code == "IR015");
        Assert.True(total.Svg.Length < 8192);
    }

    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void Budget_SingleTextFieldLengthIsHardCapped(int length, bool expectedSuccess)
    {
        var program = ProgramOf(NetworkOf("net", null, null,
            new[] { Node("n1", LadderElementKind.NormallyOpenContact, new string('V', length)) }));

        var result = new LadderSvgRenderer().Render(program, new LadderSvgRenderOptions(MaxTextLength: 64));

        Assert.Equal(expectedSuccess, result.Success);
        Assert.Equal(!expectedSuccess, result.Diagnostics.Any(d => d.Code == "IR016"));
    }

    [Theory]
    [InlineData("title")]
    [InlineData("comment")]
    [InlineData("programId")]
    [InlineData("parameter")]
    public void Budget_TextCeilingAppliesToEveryUserString(string field)
    {
        var longText = new string('x', 40);
        var node = new LadderNode
        {
            Id = "n1",
            Kind = LadderElementKind.NormallyOpenContact,
            Variable = "OK",
            Parameters = field == "parameter"
                ? new Dictionary<string, string> { ["pt"] = longText }
                : new Dictionary<string, string>()
        };

        var program = new LadderProgram
        {
            ProgramId = field == "programId" ? longText : "p",
            Networks = new[]
            {
                new LadderNetwork
                {
                    Id = "net",
                    Title = field == "title" ? longText : null,
                    Comment = field == "comment" ? longText : null,
                    Nodes = new[] { node }
                }
            }
        };

        var result = new LadderSvgRenderer().Render(program, new LadderSvgRenderOptions(MaxTextLength: 32));

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "IR016");
    }
    [Fact]
    public void Budget_OutputSizeIsRejectedBeforeRendering()
    {
        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, Chain(60))),
            new LadderSvgRenderOptions(MaxSvgChars: 1024));

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "IR017");
        Assert.True(result.Svg.Length < 8192, "Rejection must not emit the oversized document.");
    }

    [Fact]
    public void Budget_RejectsTheFiveHundredByFiveThousandScenarioCheaply()
    {
        var networks = Enumerable.Range(0, 12)
            .Select(i => NetworkOf($"net{i}", null, null, Chain(500)))
            .ToArray();

        var result = new LadderSvgRenderer().Render(ProgramOf(networks));

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "IR014" && d.Message.Contains("net10"));
        Assert.True(result.Svg.Length < 16384);
    }

    [Fact]
    public void Budget_RejectsTooManyNetworksEvenWhenEachOneIsSmall()
    {
        var networks = Enumerable.Range(0, 101)
            .Select(i => NetworkOf($"net{i}", null, null, new[] { Node($"n{i}", LadderElementKind.NormallyOpenContact, "X") }))
            .ToArray();

        var result = new LadderSvgRenderer().Render(ProgramOf(networks));

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "IR003");
        Assert.True(result.Svg.Length < 8192);
    }

    [Fact]
    public void Budget_CallerCannotDisableCeilings()
    {
        var normalized = new LadderSvgRenderOptions(
            NodeWidth: 999_999, NodeHeight: 999_999, ColumnGap: 999_999, RowGap: 999_999,
            NetworkGap: 999_999, Margin: 999_999, MaxNodesPerNetwork: int.MaxValue, MaxNetworks: int.MaxValue,
            MaxTotalNodes: int.MaxValue, MaxConnectionsPerNetwork: int.MaxValue, MaxTotalConnections: int.MaxValue,
            MaxTextLength: int.MaxValue, MaxSvgChars: int.MaxValue, MaxWidth: int.MaxValue, MaxHeight: int.MaxValue)
            .Normalize();

        Assert.Equal(LadderSvgRenderOptions.NodesPerNetworkCeiling, normalized.MaxNodesPerNetwork);
        Assert.Equal(LadderSvgRenderOptions.NetworksCeiling, normalized.MaxNetworks);
        Assert.Equal(LadderSvgRenderOptions.TotalNodesCeiling, normalized.MaxTotalNodes);
        Assert.Equal(LadderSvgRenderOptions.ConnectionsPerNetworkCeiling, normalized.MaxConnectionsPerNetwork);
        Assert.Equal(LadderSvgRenderOptions.TotalConnectionsCeiling, normalized.MaxTotalConnections);
        Assert.Equal(LadderSvgRenderOptions.TextLengthCeiling, normalized.MaxTextLength);
        Assert.Equal(LadderSvgRenderOptions.SvgCharsCeiling, normalized.MaxSvgChars);
        Assert.Equal(LadderSvgRenderOptions.WidthCeiling, normalized.MaxWidth);
        Assert.Equal(LadderSvgRenderOptions.HeightCeiling, normalized.MaxHeight);
        Assert.Equal(512, normalized.NodeWidth);
        Assert.Equal(256, normalized.Margin);
    }

    [Fact]
    public void Budget_NormalizeRaisesNonsenseValuesToUsableMinimums()
    {
        var normalized = new LadderSvgRenderOptions(
            NodeWidth: 0, NodeHeight: -1, ColumnGap: 0, RowGap: -5, NetworkGap: 0, Margin: -9,
            MaxNodesPerNetwork: 0, MaxNetworks: 0, MaxTotalNodes: -1, MaxConnectionsPerNetwork: 0,
            MaxTotalConnections: 0, MaxTextLength: 1, MaxSvgChars: 1, MaxWidth: 1, MaxHeight: 1)
            .Normalize();

        Assert.Equal(1, normalized.MaxNodesPerNetwork);
        Assert.Equal(1, normalized.MaxNetworks);
        Assert.Equal(1, normalized.MaxTotalNodes);
        Assert.Equal(1, normalized.MaxConnectionsPerNetwork);
        Assert.Equal(1, normalized.MaxTotalConnections);
        Assert.Equal(16, normalized.MaxTextLength);
        Assert.Equal(1024, normalized.MaxSvgChars);
        Assert.Equal(256, normalized.MaxWidth);
        Assert.Equal(256, normalized.MaxHeight);
        Assert.InRange(normalized.NodeWidth, 32, 512);
        Assert.InRange(normalized.RowGap, LadderSvgRenderOptions.MinimumRowGap, 256);
    }
    [Fact]
    public void Budget_DiagnosticListItselfIsBounded()
    {
        var networks = Enumerable.Range(0, 250)
            .Select(i => new LadderNetwork
            {
                Id = $"net{i}",
                Nodes = new LadderNode[] { null! },
                Connections = Array.Empty<LadderConnection>()
            })
            .ToArray();

        var result = new LadderSvgRenderer().Render(
            new LadderProgram { ProgramId = "p", Networks = networks },
            new LadderSvgRenderOptions(MaxNetworks: 500, MaxTotalNodes: 20000));

        Assert.False(result.Success);
        Assert.True(result.Diagnostics.Count <= 201, $"Expected a bounded list, got {result.Diagnostics.Count}.");
        Assert.Contains(result.Diagnostics, d => d.Code == "DIAG001");
        Assert.True(result.Svg.Length < 32768);
    }

    [Fact]
    public void Render_SeriesChainStaysOnOneRowWithStraightWires()
    {
        var nodes = new[]
        {
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("b", LadderElementKind.NormallyOpenContact, "B"),
            Node("c", LadderElementKind.NormallyClosedContact, "C"),
            Node("d", LadderElementKind.OutputCoil, "M")
        };
        var connections = new[] { Conn("w1", "a", "b"), Conn("w2", "b", "c"), Conn("w3", "c", "d") };

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, nodes, connections)));
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Equal(new[] { "0", "1", "2", "3" }, new[] { "a", "b", "c", "d" }.Select(id => Column(document, id)));
        Assert.All(new[] { "a", "b", "c", "d" }, id => Assert.Equal("0", Row(document, id)));
        foreach (var wire in Wires(document))
        {
            Assert.DoesNotContain("V", (string?)wire.Attribute("d") ?? string.Empty);
        }
    }

    [Fact]
    public void Render_ParallelBranchStacksRowsAndMarksJunctions()
    {
        var nodes = new[]
        {
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("b", LadderElementKind.NormallyOpenContact, "B"),
            Node("c", LadderElementKind.NormallyOpenContact, "C"),
            Node("d", LadderElementKind.OutputCoil, "M")
        };
        var connections = new[]
        {
            Conn("w1", "a", "b"), Conn("w2", "a", "c"), Conn("w3", "b", "d"), Conn("w4", "c", "d")
        };

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, nodes, connections)));
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Equal("0", Column(document, "a"));
        Assert.Equal("1", Column(document, "b"));
        Assert.Equal("1", Column(document, "c"));
        Assert.Equal("2", Column(document, "d"));
        Assert.Equal("0", Row(document, "b"));
        Assert.Equal("1", Row(document, "c"));
        Assert.Equal("0", Row(document, "d"));

        var dots = JunctionDots(document).ToList();
        Assert.Contains(dots, p => p == JunctionOf(document, "a", true));
        Assert.Contains(dots, p => p == JunctionOf(document, "d", false));
        Assert.Contains("V", (string?)Wire(document, "w2").Attribute("d") ?? string.Empty);
    }

    [Fact]
    public void Render_RowGapKeepsNextRowLabelsClearOfPreviousGlyphs()
    {
        var nodes = new[]
        {
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("b", LadderElementKind.NormallyOpenContact, "B"),
            Node("c", LadderElementKind.NormallyOpenContact, "C"),
            Node("d", LadderElementKind.OutputCoil, "M")
        };
        var connections = new[]
        {
            Conn("w1", "a", "b"), Conn("w2", "a", "c"), Conn("w3", "b", "d"), Conn("w4", "c", "d")
        };
        var result = new LadderSvgRenderer().Render(
            ProgramOf(NetworkOf("net", null, null, nodes, connections)),
            new LadderSvgRenderOptions(RowGap: 8));
        var document = Parse(result);
        var firstRow = Rect(document, "b");
        var secondRow = Rect(document, "c");
        var clearance = Math.Abs(IntAttr(firstRow, "y") - IntAttr(secondRow, "y"))
                        - Math.Max(IntAttr(firstRow, "height"), IntAttr(secondRow, "height"));

        Assert.True(result.Success);
        Assert.NotEqual(Row(document, "b"), Row(document, "c"));
        Assert.True(clearance >= LadderSvgRenderOptions.MinimumRowGap);
    }

    [Fact]
    public void Render_HeightLimitDropsTheFirstUnfittingNetworkAndAllFollowingNetworks()
    {
        var branches = Enumerable.Range(0, 8)
            .Select(i => Node($"b{i:D2}", LadderElementKind.NormallyOpenContact, $"B{i}"))
            .ToArray();
        var nodes = new[] { Node("root", LadderElementKind.NormallyOpenContact, "Root") }
            .Concat(branches)
            .Append(Node("out", LadderElementKind.OutputCoil, "Out"))
            .ToArray();
        var connections = branches.Select((node, i) => Conn($"in{i:D2}", "root", node.Id))
            .Concat(branches.Select((node, i) => Conn($"out{i:D2}", node.Id, "out")))
            .ToArray();
        var result = new LadderSvgRenderer().Render(ProgramOf(
                NetworkOf("tall", null, null, nodes, connections),
                NetworkOf("small", null, null, new[] { Node("last", LadderElementKind.NormallyOpenContact, "Last") })),
            new LadderSvgRenderOptions(MaxHeight: 256));
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Equal("0", (string?)document.Root!.Attribute("data-drawn-network-count"));
        Assert.DoesNotContain(document.Descendants(), e => (string?)e.Attribute("data-network-id") == "small");
        Assert.Contains(result.Diagnostics, d => d.Code == "LAY009" && d.Message.Contains("small"));
    }

    [Fact]
    public void Render_TextShorteningDiagnosticsKeepTheirNetworkContext()
    {
        var nodeA = Node("same", LadderElementKind.NormallyOpenContact, "A_VERY_LONG_OPERAND_NAME");
        var nodeB = Node("same", LadderElementKind.NormallyOpenContact, "A_VERY_LONG_OPERAND_NAME");
        var result = new LadderSvgRenderer().Render(ProgramOf(
            NetworkOf("first", null, null, new[] { nodeA }),
            NetworkOf("second", null, null, new[] { nodeB })),
            new LadderSvgRenderOptions(NodeWidth: 40));
        var diagnostics = result.Diagnostics.Where(d => d.Code == "LAY004").ToArray();

        Assert.True(result.Success);
        Assert.Equal(2, diagnostics.Length);
        Assert.Contains(diagnostics, d => d.NetworkId == "first" && d.NodeId == "same");
        Assert.Contains(diagnostics, d => d.NetworkId == "second" && d.NodeId == "same");
    }

    [Fact]
    public void Render_FailureSvgStaysWithinTheConfiguredCharacterBudget()
    {
        var quotedId = new string('"', 150);
        var result = new LadderSvgRenderer().Render(ProgramOf(
                NetworkOf(quotedId, null, null, new[] { Node("a", LadderElementKind.NormallyOpenContact, "A") }),
                NetworkOf(quotedId, null, null, new[] { Node("b", LadderElementKind.NormallyOpenContact, "B") })),
            new LadderSvgRenderOptions(MaxSvgChars: 1024));

        Assert.False(result.Success);
        Assert.True(result.Svg.Length <= 1024, $"Failure SVG was {result.Svg.Length} characters.");
        Assert.NotNull(Parse(result));
    }

    [Fact]
    public void Render_OversizedIdentifiersAreCappedInDiagnosticMetadata()
    {
        var oversizedId = new string('n', 5000);
        var result = new LadderSvgRenderer().Render(ProgramOf(
            NetworkOf(oversizedId, null, null, new[] { Node("node", LadderElementKind.NormallyOpenContact, "A") })));
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Code == "IR016");

        Assert.False(result.Success);
        Assert.Equal(128, diagnostic.NetworkId!.Length);
        Assert.DoesNotContain(oversizedId[..200], diagnostic.Message);
    }
    [Fact]
    public void Render_ReportsCyclesAndKeepsEveryNode()
    {
        var nodes = Chain(10);
        var connections = Enumerable.Range(0, 9)
            .Select(i => Conn($"c{i:D2}", $"s{i:D2}", $"s{i + 1:D2}"))
            .Append(Conn("cycle", "s09", "s00"))
            .ToArray();

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("loop", null, null, nodes, connections)));
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "LAY003" && d.Message.Contains("cycle"));
        Assert.Equal(10, Nodes(document).Count());
        Assert.Equal(10, Wires(document).Count());
        Assert.Single(Wires(document), w => (string?)w.Attribute("data-feedback") == "true");
        Assert.All(Nodes(document), n => Assert.NotNull(n.Attribute("data-node-id")));
    }

    [Fact]
    public void Render_FeedbackWireReturnsBesideTargetWithoutCrossingNodesOrRails()
    {
        var nodes = Chain(10);
        var connections = Enumerable.Range(0, 9)
            .Select(i => Conn($"c{i:D2}", $"s{i:D2}", $"s{i + 1:D2}"))
            .Append(Conn("cycle", "s09", "s00"))
            .ToArray();

        var result = new LadderSvgRenderer().Render(
            ProgramOf(NetworkOf("loop", null, null, nodes, connections)),
            new LadderSvgRenderOptions(Margin: 8));
        var document = Parse(result);
        var wire = Wire(document, "cycle");
        var path = PathOf(wire).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var targetRect = Rect(document, "s00");
        var targetX = IntAttr(targetRect, "x");
        var targetY = IntAttr(targetRect, "y") + IntAttr(targetRect, "height") / 2;
        var rails = document.Descendants().Single(e => (string?)e.Attribute("data-role") == "rails");
        var railPath = (string?)rails.Attribute("d") ?? string.Empty;
        var railTokens = railPath.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var rightRailX = int.Parse(railTokens[6], CultureInfo.InvariantCulture);

        Assert.True(result.Success);
        Assert.Equal("true", (string?)wire.Attribute("data-feedback"));
        Assert.True(int.Parse(path[4], CultureInfo.InvariantCulture) < rightRailX);
        Assert.True(int.Parse(path[8], CultureInfo.InvariantCulture) < targetX);
        Assert.True(targetX - int.Parse(path[8], CultureInfo.InvariantCulture) <= 28);
        Assert.Equal(targetY, int.Parse(path[10], CultureInfo.InvariantCulture));
        Assert.All(Nodes(document).Where(n => (string?)n.Attribute("data-node-id") is not ("s00" or "s09")),
            node => Assert.False(PathIntersectsRect(wire, Rect(document, node.Attribute("data-node-id")!.Value))));
    }

    [Fact]
    public void Render_DoesNotLetWarningsHideLaterStructuralErrors()
    {
        var nodes = Enumerable.Range(0, 210)
            .Select(i => Node($"n{i:D3}", LadderElementKind.NormallyOpenContact))
            .ToArray();
        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, nodes,
            new[] { Conn(string.Empty, "missing-source", "missing-target") })));

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics,
            d => d.Code == "IR018" && d.Severity == LadderRenderDiagnosticSeverity.Error);
        Assert.Contains(result.Diagnostics, d => d.Code == "DIAG001");
        Assert.Equal("true", (string?)Parse(result).Root!.Attribute("data-error"));
    }

    [Fact]
    public void Render_RejectsOversizedNodeListBeforeEnumeratingIt()
    {
        var network = new LadderNetwork
        {
            Id = "large",
            Nodes = new OversizedUnreadableNodeList(501),
            Connections = Array.Empty<LadderConnection>()
        };
        var result = new LadderSvgRenderer().Render(new LadderProgram
        {
            ProgramId = "p",
            Networks = new[] { network }
        });

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "IR006");
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "IR028");
    }

    [Fact]
    public void Render_KeepsFunctionBlockParameterBaselineInsideItsBody()
    {
        var block = new LadderNode
        {
            Id = "fb",
            Kind = LadderElementKind.FunctionBlockCall,
            Variable = "Timer1",
            Ports = new[] { new LadderPort("in", "in"), new LadderPort("out", "out") },
            Parameters = new Dictionary<string, string> { ["PT"] = "T#1S" }
        };
        var document = Parse(new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, new[] { block }))));
        var rect = Rect(document, "fb");
        var parameter = NodeElement(document, "fb").Elements()
            .Single(e => e.Name.LocalName == "text" && e.Value == "PT=T#1S");

        Assert.True(IntAttr(parameter, "y") <= IntAttr(rect, "y") + IntAttr(rect, "height") - 2);
    }

    [Fact]
    public void Render_DrawsEveryNodeAndWireAndReportsNoTruncationWithinBudget()
    {
        var nodes = Chain(30);
        var connections = Enumerable.Range(0, 29).Select(i => Conn($"c{i:D2}", $"s{i:D2}", $"s{i + 1:D2}")).ToArray();

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("wide", "Chain", null, nodes, connections)));
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code is "LAY001" or "LAY002" or "LAY004" or "LAY005" or "LAY008" or "LAY009");
        Assert.Equal(30, Nodes(document).Count());
        Assert.Equal(29, Wires(document).Count());
        Assert.Contains("data-truncated=\"false\"", result.Svg);
        Assert.Single(document.Descendants(), e => (string?)e.Attribute("data-role") == "rails");
    }

    [Fact]
    public void Render_TiesDanglingSidesToTheRails()
    {
        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null,
            new[] { Node("a", LadderElementKind.NormallyOpenContact, "A"), Node("b", LadderElementKind.OutputCoil, "M") },
            new[] { Conn("w1", "a", "b") })));

        var stubs = Parse(result).Descendants().Where(e => (string?)e.Attribute("data-role") == "rail-stub").ToList();
        Assert.Contains(result.Diagnostics, d => d.Code == "LAY011");
        Assert.Contains(stubs, s => (string?)s.Attribute("data-side") == "left");
        Assert.Contains(stubs, s => (string?)s.Attribute("data-side") == "right");
    }

    [Fact]
    public void Render_TypicalRungNeedsNoLayoutComplaint()
    {
        var nodes = new[]
        {
            Node("no", LadderElementKind.NormallyOpenContact, "Start"),
            Node("nc", LadderElementKind.NormallyClosedContact, "EStop"),
            Node("ton", LadderElementKind.TimerOn, "RunTimer"),
            Node("coil", LadderElementKind.OutputCoil, "Conveyor")
        };
        var connections = new[] { Conn("w1", "no", "nc"), Conn("w2", "nc", "ton"), Conn("w3", "ton", "coil") };

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("rung", "Conveyor start", "check", nodes, connections)));

        Assert.True(result.Success);
        Assert.DoesNotContain(result.Diagnostics, d =>
            d.Code.StartsWith("LAY", StringComparison.Ordinal) && d.Severity == LadderRenderDiagnosticSeverity.Warning);
        Assert.Equal(new[] { "0", "1", "2", "3" }, new[] { "no", "nc", "ton", "coil" }.Select(id => Column(Parse(result), id)));
    }
    [Theory]
    [InlineData(LadderElementKind.NormallyOpenContact, "contact-no")]
    [InlineData(LadderElementKind.NormallyClosedContact, "contact-nc")]
    [InlineData(LadderElementKind.PositiveEdgeContact, "contact-edge-rising")]
    [InlineData(LadderElementKind.NegativeEdgeContact, "contact-edge-falling")]
    [InlineData(LadderElementKind.OutputCoil, "coil")]
    [InlineData(LadderElementKind.NegatedCoil, "coil-negated")]
    [InlineData(LadderElementKind.SetCoil, "coil-set")]
    [InlineData(LadderElementKind.ResetCoil, "coil-reset")]
    [InlineData(LadderElementKind.TimerOn, "ton")]
    [InlineData(LadderElementKind.TimerOff, "tof")]
    [InlineData(LadderElementKind.TimerPulse, "tp")]
    [InlineData(LadderElementKind.CounterUp, "ctu")]
    [InlineData(LadderElementKind.CounterDown, "ctd")]
    [InlineData(LadderElementKind.CounterUpDown, "ctud")]
    [InlineData(LadderElementKind.Compare, "compare")]
    [InlineData(LadderElementKind.Move, "move")]
    [InlineData(LadderElementKind.Arithmetic, "arithmetic")]
    [InlineData(LadderElementKind.FunctionBlockCall, "function-block")]
    [InlineData(LadderElementKind.VendorInstruction, "vendor")]
    [InlineData(LadderElementKind.PowerRailLeft, "rail-left")]
    [InlineData(LadderElementKind.PowerRailRight, "rail-right")]
    [InlineData(LadderElementKind.Branch, "branch")]
    [InlineData(LadderElementKind.BranchJoin, "branch-join")]
    [InlineData(LadderElementKind.RungComment, "rung-comment")]
    public void Render_MapsEveryIrKindToADistinctSymbol(LadderElementKind kind, string symbol)
    {
        var needsOperand = kind is LadderElementKind.NormallyOpenContact or LadderElementKind.NormallyClosedContact
            or LadderElementKind.PositiveEdgeContact or LadderElementKind.NegativeEdgeContact
            or LadderElementKind.OutputCoil or LadderElementKind.NegatedCoil
            or LadderElementKind.SetCoil or LadderElementKind.ResetCoil;

        var node = new LadderNode
        {
            Id = "g1",
            Kind = kind,
            Variable = needsOperand ? "Operand" : null,
            Comment = kind == LadderElementKind.RungComment ? "note" : null
        };
        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, new[] { node })));

        Assert.True(result.Success);
        Assert.Equal(symbol, (string?)NodeElement(Parse(result), "g1").Attribute("data-symbol"));
    }

    [Fact]
    public void Render_ContactAndCoilVariantsDrawDistinctMarks()
    {
        var open = NodeXml(LadderElementKind.NormallyOpenContact, "Start");
        var closed = NodeXml(LadderElementKind.NormallyClosedContact, "Stop");
        var rising = NodeXml(LadderElementKind.PositiveEdgeContact, "Clk");
        var coil = NodeXml(LadderElementKind.OutputCoil, "M");
        var negated = NodeXml(LadderElementKind.NegatedCoil, "M");
        var set = NodeXml(LadderElementKind.SetCoil, "M");
        var reset = NodeXml(LadderElementKind.ResetCoil, "M");

        Assert.True(Paths(closed).Count() > Paths(open).Count(), "NC adds a diagonal stroke.");
        Assert.Contains(Paths(open).Select(PathOf), d => !d.Contains('L'));
        Assert.Contains(Paths(rising).Select(PathOf), d => d.Contains('L') && d.Contains('Z'));
        Assert.Contains(Paths(coil).Select(PathOf), d => d.Contains('Q'));
        Assert.True(Paths(negated).Count() > Paths(coil).Count(), "A negated coil adds a slash.");
        Assert.Contains(">S<", set.ToString());
        Assert.Contains(">R<", reset.ToString());
        Assert.DoesNotContain(">S<", coil.ToString());
    }
    [Fact]
    public void Render_BlocksDrawNamePinsAndOperands()
    {
        var ton = new LadderNode
        {
            Id = "t1",
            Kind = LadderElementKind.TimerOn,
            Variable = "RunTimer",
            Parameters = new Dictionary<string, string> { ["PT"] = "T#5S" }
        };
        var ctu = new LadderNode
        {
            Id = "c1",
            Kind = LadderElementKind.CounterUp,
            Parameters = new Dictionary<string, string> { ["PV"] = "10" }
        };
        var cmp = new LadderNode
        {
            Id = "p1",
            Kind = LadderElementKind.Compare,
            Parameters = new Dictionary<string, string> { ["op"] = ">=" }
        };

        var document = Parse(new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, new[] { ton, ctu, cmp }))));

        Assert.Contains(">TON<", NodeText(document, "t1"));
        Assert.Contains(">IN<", NodeText(document, "t1"));
        Assert.Contains(">Q<", NodeText(document, "t1"));
        Assert.Contains(">ET<", NodeText(document, "t1"));
        Assert.Contains("RunTimer", NodeText(document, "t1"));
        Assert.Contains("PT=T#5S", NodeText(document, "t1"));

        Assert.Contains(">CTU<", NodeText(document, "c1"));
        Assert.Contains(">CU<", NodeText(document, "c1"));
        Assert.Contains(">CV<", NodeText(document, "c1"));
        Assert.Contains("PV=10", NodeText(document, "c1"));

        Assert.Contains("&gt;=", NodeText(document, "p1"));
        Assert.Contains(">IN1<", NodeText(document, "p1"));
        Assert.Contains(">Q<", NodeText(document, "p1"));

        Assert.True(RectHeight(document, "c1") > RectHeight(document, "p1") || RectHeight(document, "c1") >= 60);
    }

    [Fact]
    public void Render_UnmodelledKindsAndHiddenParametersAreDiagnosed()
    {
        var vendor = new LadderNode { Id = "v1", Kind = LadderElementKind.VendorInstruction, Variable = "KvVendorOp" };
        var move = new LadderNode { Id = "m1", Kind = LadderElementKind.Move, Variable = "Word1" };
        var block = new LadderNode
        {
            Id = "fb",
            Kind = LadderElementKind.FunctionBlockCall,
            Variable = "Axis1",
            Parameters = new Dictionary<string, string>
            {
                ["a"] = "1", ["b"] = "2", ["c"] = "3", ["d"] = "4", ["e"] = "5"
            }
        };

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, new[] { vendor, move, block })));
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Contains("stroke-dasharray", NodeText(document, "v1"));
        Assert.Contains(result.Diagnostics, d => d.Code == "LAY007" && d.Message.Contains("VendorInstruction"));
        Assert.Contains(">MOV<", NodeText(document, "m1"));
        Assert.Equal("2", (string?)NodeElement(document, "fb").Attribute("data-parameters-hidden"));
        Assert.Contains(result.Diagnostics, d => d.Code == "LAY006" && d.Message.Contains("omits 2"));
        Assert.Contains(">a=1<", NodeText(document, "fb"));
        Assert.DoesNotContain(">e=5<", NodeText(document, "fb"));
    }

    [Fact]
    public void Render_RailBranchAndCommentKindsDrawTheirOwnShapes()
    {
        var program = ProgramOf(NetworkOf("net", null, null, new[]
        {
            new LadderNode { Id = "rl", Kind = LadderElementKind.PowerRailLeft },
            new LadderNode { Id = "cm", Kind = LadderElementKind.RungComment, Comment = WideOperand },
            new LadderNode { Id = "br", Kind = LadderElementKind.BranchJoin }
        }));

        var result = new LadderSvgRenderer().Render(program);
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.NotNull(NodeElement(document, "rl").Elements().FirstOrDefault(e => e.Name.LocalName == "path"));
        Assert.NotNull(NodeElement(document, "br").Elements().FirstOrDefault(e => e.Name.LocalName == "circle"));
        Assert.Contains(WideOperand, NodeText(document, "cm"));
    }
    [Fact]
    public void Render_ReportsUnknownConnectionWithoutThrowing()
    {
        var program = ProgramOf(NetworkOf("n1", null, null,
            new[] { Node("a", LadderElementKind.NormallyOpenContact, "X") },
            new[] { Conn("bad", "a", "missing") }));

        var result = new LadderSvgRenderer().Render(program);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "IR012");
        Assert.Contains("invalid IR", result.Svg, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(Parse(result));
    }

    [Fact]
    public void Render_ReportsUnknownSourceAndSelfAndDuplicateConnectionIds()
    {
        var nodes = new[] { Node("a", LadderElementKind.NormallyOpenContact, "A"), Node("b", LadderElementKind.OutputCoil, "B") };

        var self = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, nodes, new[] { Conn("loop", "a", "a") })));
        var duplicate = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, nodes,
            new[] { Conn("w1", "a", "b"), Conn("w1", "b", "a") })));
        var unknownSource = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, nodes, new[] { Conn("w1", "ghost", "b") })));
        var missingId = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, nodes, new[] { Conn(" ", "a", "b") })));

        Assert.False(self.Success);
        Assert.Contains(self.Diagnostics, d => d.Code == "IR019");
        Assert.False(duplicate.Success);
        Assert.Contains(duplicate.Diagnostics, d => d.Code == "IR018");
        Assert.False(unknownSource.Success);
        Assert.Contains(unknownSource.Diagnostics, d => d.Code == "IR011");
        Assert.False(missingId.Success);
        Assert.Contains(missingId.Diagnostics, d => d.Code == "IR018" && d.Message.Contains("required"));
    }

    [Fact]
    public void Render_ReportsDuplicateAndMissingNodeIdsAndNullEntries()
    {
        var duplicates = new LadderProgram
        {
            ProgramId = "p",
            Networks = new[]
            {
                new LadderNetwork
                {
                    Id = "net",
                    Nodes = new[]
                    {
                        Node("dup", LadderElementKind.NormallyOpenContact, "A"),
                        Node("dup", LadderElementKind.OutputCoil, "B"),
                        new LadderNode { Id = " ", Kind = LadderElementKind.NormallyOpenContact, Variable = "C" }
                    }
                }
            }
        };

        var withNulls = new LadderProgram
        {
            ProgramId = "p",
            Networks = new LadderNetwork[]
            {
                null!,
                new LadderNetwork
                {
                    Id = "net",
                    Nodes = new LadderNode[] { null!, Node("a", LadderElementKind.NormallyOpenContact, "A") },
                    Connections = new LadderConnection[] { null! }
                }
            },
        };

        var renderer = new LadderSvgRenderer();
        var duplicateResult = renderer.Render(duplicates);
        var nullResult = renderer.Render(withNulls);

        Assert.False(duplicateResult.Success);
        Assert.Contains(duplicateResult.Diagnostics, d => d.Code == "IR009");
        Assert.Contains(duplicateResult.Diagnostics, d => d.Code == "IR008");
        Assert.False(nullResult.Success);
        Assert.Contains(nullResult.Diagnostics, d => d.Code == "IR004");
        Assert.Contains(nullResult.Diagnostics, d => d.Code == "IR007");
        Assert.Contains(nullResult.Diagnostics, d => d.Code == "IR010");
        Assert.Contains(nullResult.Diagnostics, d => d.Code == "IR024");
    }
    [Fact]
    public void Render_SemanticWarningsKeepThePreviewDrawing()
    {
        var source = new LadderNode
        {
            Id = "a",
            Kind = LadderElementKind.NormallyOpenContact,
            Variable = "A",
            Ports = new[] { new LadderPort("in", "in"), new LadderPort("out", "out") }
        };
        var target = new LadderNode
        {
            Id = "b",
            Kind = LadderElementKind.OutputCoil,
            Variable = null,
            Ports = new[] { new LadderPort("in", "in") }
        };
        var coilDriven = new LadderNode { Id = "k1", Kind = LadderElementKind.OutputCoil, Variable = "K1" };
        var fedByCoil = new LadderNode { Id = "k2", Kind = LadderElementKind.NormallyOpenContact, Variable = "K2" };
        var island = new LadderNode { Id = "island", Kind = LadderElementKind.NormallyOpenContact, Variable = "I" };

        var result = new LadderSvgRenderer().Render(ProgramOf(
            NetworkOf("net", null, null, new[] { source, target, coilDriven, fedByCoil, island },
                new[] { new LadderConnection("w1", "a", "ghost-port", "b", "in"), Conn("w2", "k1", "k2") })));
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "IR020" && d.NodeId == "b");
        Assert.Contains(result.Diagnostics, d => d.Code == "IR021" && d.Message.Contains("ghost-port"));
        Assert.Contains(result.Diagnostics, d => d.Code == "IR023" && d.NodeId == "k1");
        Assert.Contains(result.Diagnostics, d => d.Code == "IR022" && d.NodeId == "island");
        Assert.Equal("true", (string?)NodeElement(document, "b").Attribute("data-missing-variable"));
        Assert.Equal(5, Nodes(document).Count());
        Assert.Equal(2, Wires(document).Count());
    }

    [Fact]
    public void Render_ConsultsTheSharedLadderValidator()
    {
        var program = new LadderProgram
        {
            ProgramId = " ",
            Networks = new[] { NetworkOf("net", null, null, new[] { Node("a", LadderElementKind.NormallyOpenContact, "A") }) }
        };

        var result = new LadderSvgRenderer().Render(program);

        Assert.True(result.Success, "A missing program id is a preview warning, not a render blocker.");
        Assert.Contains(result.Diagnostics, d => d.Code == "IR025" && d.Message.Contains("programId"));
    }

    [Fact]
    public void Render_ReportsPortDirectionMismatchOnlyOnce()
    {
        var source = new LadderNode
        {
            Id = "a",
            Kind = LadderElementKind.NormallyOpenContact,
            Variable = "A",
            Ports = new[] { new LadderPort("out", "out") }
        };
        var target = new LadderNode
        {
            Id = "b",
            Kind = LadderElementKind.OutputCoil,
            Variable = "M",
            Ports = new[] { new LadderPort("link", "out") }
        };
        var program = ProgramOf(NetworkOf("net", null, null, new[] { source, target },
            new[] { new LadderConnection("w1", "a", "out", "b", "link") }));

        var result = new LadderSvgRenderer().Render(program);

        Assert.True(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "IR021" && d.Message.Contains("direction"));
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "IR025" && d.Message.Contains("direction"));
        Assert.Single(Wires(Parse(result)));
    }

    [Fact]
    public void Render_ReportsDuplicateNetworkId()
    {
        var program = ProgramOf(
            NetworkOf("same", null, null, new[] { Node("a", LadderElementKind.NormallyOpenContact, "A") }),
            NetworkOf("same", null, null, new[] { Node("b", LadderElementKind.NormallyOpenContact, "B") }));

        var result = new LadderSvgRenderer().Render(program);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "IR003" && d.Message.Contains("duplicated"));
        Assert.Contains(result.Diagnostics, d => d.Code == "IR003" && d.NetworkId == "same");

    }

    [Fact]
    public void Render_EmptyAndNullProgramsAreSafe()
    {
        var empty = new LadderSvgRenderer().Render(new LadderProgram { ProgramId = "empty", Networks = Array.Empty<LadderNetwork>() });
        var missing = new LadderSvgRenderer().Render(null);

        Assert.True(empty.Success);
        Assert.Contains(empty.Diagnostics, d => d.Code == "IR002");
        Assert.Empty(Nodes(Parse(empty)));
        Assert.Contains("data-network-count=\"0\"", empty.Svg);

        Assert.False(missing.Success);
        Assert.Contains(missing.Diagnostics, d => d.Code == "IR001" && d.Severity == LadderRenderDiagnosticSeverity.Error);
        Assert.Contains("data-vendor-native=\"false\"", missing.Svg);
        Assert.NotNull(Parse(missing));
    }
    [Fact]
    public void Render_ClipsWidthAndHeightWithExplicitDiagnostics()
    {
        var nodes = Chain(10);
        var connections = Enumerable.Range(0, 9)
            .Select(i => Conn($"c{i:D2}", $"s{i:D2}", $"s{i + 1:D2}"))
            .Append(Conn("cycle", "s09", "s00"))
            .ToArray();

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("cycle", null, null, nodes, connections)),
            new LadderSvgRenderOptions(MaxWidth: 256, MaxHeight: 256));
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "LAY003");
        Assert.Contains(result.Diagnostics, d => d.Code == "LAY001");
        Assert.Contains(result.Diagnostics, d => d.Code == "LAY008");
        Assert.Contains("width=\"256\"", result.Svg);
        Assert.Contains("data-truncated=\"true\"", result.Svg);
        Assert.True(Nodes(document).Count() < 10, "Clipped nodes are omitted, never drawn outside the viewport.");
    }

    [Fact]
    public void Render_OmitsTrailingNetworksWithExplicitDiagnostic()
    {
        var networks = Enumerable.Range(0, 6)
            .Select(i => NetworkOf($"net{i}", null, null, new[] { Node($"a{i}", LadderElementKind.OutputCoil, "M") }))
            .ToArray();

        var result = new LadderSvgRenderer().Render(ProgramOf(networks), new LadderSvgRenderOptions(MaxHeight: 300));
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "LAY002");
        var omission = Assert.Single(result.Diagnostics, d => d.Code == "LAY009");
        Assert.Contains("net5", omission.Message);
        Assert.Equal(6, IntAttr(document.Root!, "data-network-count"));
        Assert.True(IntAttr(document.Root!, "data-drawn-network-count") < 6);
    }

    [Theory]
    [InlineData(0, 0, 0, 0, 0)]
    [InlineData(-1, -1, -1, -1, -1)]
    [InlineData(512, 256, 256, 256, 1024)]
    [InlineData(32, 24, 8, 8, 4_000_000)]
    public void Render_NeverThrowsOnDegenerateOptions(int nodeWidth, int nodeHeight, int gap, int margin, int maxChars)
    {
        var program = ProgramOf(NetworkOf("net", "t", "c", Chain(4),
            new[] { Conn("w1", "s00", "s01"), Conn("w2", "s01", "s02"), Conn("w3", "s02", "s03") }));

        var result = new LadderSvgRenderer().Render(program, new LadderSvgRenderOptions(
            NodeWidth: nodeWidth, NodeHeight: nodeHeight, ColumnGap: gap, RowGap: gap,
            NetworkGap: gap, Margin: margin, MaxSvgChars: maxChars, MaxWidth: 256, MaxHeight: 256));

        Assert.NotNull(result.Svg);
        Assert.NotNull(Parse(result));
    }

    [Fact]
    public void Render_ParallelBranchAndJoin_DeduplicatesJunctionDots()
    {
        var nodes = new[]
        {
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("b", LadderElementKind.NormallyOpenContact, "B"),
            Node("c", LadderElementKind.NormallyOpenContact, "C"),
            Node("d", LadderElementKind.OutputCoil, "M")
        };
        var connections = new[]
        {
            Conn("w1", "a", "b"), Conn("w2", "a", "c"), Conn("w3", "b", "d"), Conn("w4", "c", "d")
        };

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, nodes, connections)));
        var document = Parse(result);

        Assert.True(result.Success);
        var dots = JunctionDots(document).ToList();
        Assert.Equal(2, dots.Count);
        Assert.Contains(JunctionOf(document, "a", right: true), dots);
        Assert.Contains(JunctionOf(document, "d", right: false), dots);
    }

    [Fact]
    public void Render_SameRowSkipConnection_RoutesThroughRowGapWithDiagnostic()
    {
        var nodes = new[]
        {
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("b", LadderElementKind.NormallyOpenContact, "B"),
            Node("c", LadderElementKind.NormallyOpenContact, "C"),
            Node("d", LadderElementKind.OutputCoil, "M")
        };
        var connections = new[]
        {
            Conn("w1", "a", "b"),
            Conn("w2", "b", "c"),
            Conn("w3", "c", "d"),
            Conn("skip", "a", "d")
        };

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, nodes, connections)));
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "LAY005");
        Assert.Equal("true", (string?)Wire(document, "skip").Attribute("data-routed-around"));
    }

    [Fact]
    public void Render_CrossRowWire_ChoosesCrossingFreeColumnGap()
    {
        var nodes = new[]
        {
            Node("r0", LadderElementKind.NormallyOpenContact, "R0"),
            Node("n1", LadderElementKind.NormallyOpenContact, "N1"),
            Node("n2", LadderElementKind.NormallyOpenContact, "N2"),
            Node("n3", LadderElementKind.OutputCoil, "OUT"),
            Node("p0", LadderElementKind.NormallyOpenContact, "P0"),
            Node("p1", LadderElementKind.NormallyOpenContact, "P1")
        };
        var connections = new[]
        {
            Conn("w1", "r0", "n1"),
            Conn("w2", "n1", "n2"),
            Conn("w3", "n2", "n3"),
            Conn("w4", "p0", "p1"),
            Conn("join", "p1", "n3")
        };

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, nodes, connections)));
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Null(Wire(document, "join").Attribute("data-routed-around"));
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "LAY005");
    }

    [Fact]
    public void Render_CaseInsensitiveDuplicateIds_ReportsErrorsWithoutThrowing()
    {
        var program = ProgramOf(
            NetworkOf("Net1", null, null, new[]
            {
                Node("n1", LadderElementKind.NormallyOpenContact, "A"),
                Node("N1", LadderElementKind.OutputCoil, "B")
            }),
            NetworkOf("net1", null, null, new[] { Node("c1", LadderElementKind.OutputCoil, "C") }));

        var result = new LadderSvgRenderer().Render(program);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "IR003");
        Assert.Contains(result.Diagnostics, d => d.Code == "IR009");
        Assert.Equal("true", (string?)Parse(result).Root!.Attribute("data-error"));
    }

    [Fact]
    public void Render_WrongDirectionPort_ReportsIR021WarningAndStillDraws()
    {
        var source = new LadderNode
        {
            Id = "a",
            Kind = LadderElementKind.NormallyOpenContact,
            Variable = "A",
            Ports = new[] { new LadderPort("in", "in"), new LadderPort("out", "out") }
        };
        var target = new LadderNode
        {
            Id = "b",
            Kind = LadderElementKind.OutputCoil,
            Variable = "M",
            Ports = new[] { new LadderPort("in", "in") }
        };

        var result = new LadderSvgRenderer().Render(ProgramOf(
            NetworkOf("net", null, null, new[] { source, target },
                new[] { new LadderConnection("w1", "a", "in", "b", "in") })));

        Assert.True(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "IR021" && d.NodeId == "a");
        Assert.Single(Wires(Parse(result)));
    }

    [Fact]
    public void Budget_PortAndRequirementStringsAndHugeParameterMap_AreRejectedBeforeRendering()
    {
        var longPortNode = new LadderNode
        {
            Id = "n1",
            Kind = LadderElementKind.FunctionBlockCall,
            Variable = "FB1",
            Ports = new[] { new LadderPort(new string('P', 40), "in") }
        };
        var longReqNode = new LadderNode
        {
            Id = "n2",
            Kind = LadderElementKind.NormallyOpenContact,
            Variable = "Start",
            SourceRequirementIds = new[] { new string('R', 40) }
        };
        var hugeParams = Enumerable.Range(0, 200).ToDictionary(i => $"p{i}", i => $"v{i}");
        var hugeParamNode = new LadderNode
        {
            Id = "n3",
            Kind = LadderElementKind.FunctionBlockCall,
            Variable = "Axis",
            Parameters = hugeParams
        };

        var renderer = new LadderSvgRenderer();
        var portResult = renderer.Render(ProgramOf(NetworkOf("net", null, null, new[] { longPortNode })),
            new LadderSvgRenderOptions(MaxTextLength: 24));
        var reqResult = renderer.Render(ProgramOf(NetworkOf("net", null, null, new[] { longReqNode })),
            new LadderSvgRenderOptions(MaxTextLength: 24));
        var paramResult = renderer.Render(ProgramOf(NetworkOf("net", null, null, new[] { hugeParamNode })),
            new LadderSvgRenderOptions(MaxSvgChars: 1024));

        Assert.False(portResult.Success);
        Assert.Contains(portResult.Diagnostics, d => d.Code == "IR016");
        Assert.False(reqResult.Success);
        Assert.Contains(reqResult.Diagnostics, d => d.Code == "IR016");
        Assert.False(paramResult.Success);
        Assert.Contains(paramResult.Diagnostics, d => d.Code == "IR017");
    }

    [Fact]
    public void Render_FunctionBlockWithDeclaredPorts_DrawsDeclaredPinsAndPreviewMetadata()
    {
        var fb = new LadderNode
        {
            Id = "fb1",
            Kind = LadderElementKind.FunctionBlockCall,
            Variable = "ConveyorDrive",
            Ports = new[]
            {
                new LadderPort("EN", "in"),
                new LadderPort("CMD", "in"),
                new LadderPort("ENO", "out"),
                new LadderPort("FAULT", "out")
            }
        };

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, new[] { fb })));
        var document = Parse(result);
        var text = NodeText(document, "fb1");

        Assert.True(result.Success);
        Assert.Contains(">EN<", text);
        Assert.Contains(">CMD<", text);
        Assert.Contains(">ENO<", text);
        Assert.Contains(">FAULT<", text);
        Assert.Equal("true", (string?)document.Root!.Attribute("data-preview"));
        Assert.Equal("false", (string?)document.Root!.Attribute("data-vendor-native"));
    }

    [Fact]
    public void Render_TurnsNextToTheTargetWhenTheWireFeedsAMerge()
    {
        // v and u are two columns apart and u takes two inputs, so the vertical segment should sit
        // in the gap just left of u rather than just right of v.
        var nodes = new[]
        {
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("b", LadderElementKind.NormallyOpenContact, "B"),
            Node("c", LadderElementKind.NormallyOpenContact, "C"),
            Node("v", LadderElementKind.NormallyOpenContact, "V"),
            Node("u", LadderElementKind.OutputCoil, "U")
        };
        var connections = new[]
        {
            Conn("w1", "a", "b"), Conn("w2", "b", "c"), Conn("w3", "c", "u"), Conn("w4", "v", "u")
        };

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, nodes, connections)));
        var document = Parse(result);

        Assert.True(result.Success);
        Assert.Equal("3", Column(document, "u"));
        Assert.Equal("0", Row(document, "b"));
        Assert.Equal("1", Row(document, "v"));

        var path = (string?)Wire(document, "w4").Attribute("d") ?? string.Empty;
        var numbers = path.Split(new[] { 'M', 'H', 'V', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(n => int.Parse(n, CultureInfo.InvariantCulture))
            .ToArray();
        var firstHorizontal = numbers[2];
        var sourceRight = numbers[0];
        var targetLeft = numbers[^1];
        Assert.True(firstHorizontal > (sourceRight + targetLeft) / 2,
            $"Expected the merge to turn near its target, got d=\"{path}\".");
    }
    [Fact]
    public void Render_ConvertsAnUnexpectedInternalFailureIntoADiagnostic()
    {
        // Reading the network list throws, standing in for any fault below Render. The documented
        // contract is a diagnostic plus a small error document, never an exception to the caller.
        var program = new LadderProgram
        {
            ProgramId = "p",
            Networks = new FaultyNetworkList()
        };

        var result = new LadderSvgRenderer().Render(program);

        Assert.False(result.Success);
        var failure = Assert.Single(result.Diagnostics, d => d.Code == "IR028");
        Assert.Equal(LadderRenderDiagnosticSeverity.Error, failure.Severity);
        Assert.Contains("InvalidOperationException", failure.Message);
        Assert.Contains("data-error=\"true\"", result.Svg);
        Assert.True(result.Svg.Length < 8192, "A fault must not emit a partial document.");
        Assert.NotNull(Parse(result));
    }

    [Fact]
    public void Render_KeepsAstralGlyphsWholeAndWithinTheReservedLabelBand()
    {
        // U+1F600 is one glyph stored as a surrogate pair. Cutting between the two units would
        // turn it into U+FFFD, and a third drawn line would sit on top of the network title.
        var face = char.ConvertFromUtf32(0x1F600);
        var operand = string.Concat(Enumerable.Repeat(face, 12));

        var result = new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null,
            new[] { Node("emoji", LadderElementKind.NormallyOpenContact, operand) })),
            new LadderSvgRenderOptions(NodeWidth: 40));
        var element = NodeElement(Parse(result), "emoji");

        Assert.True(result.Success);
        Assert.DoesNotContain("\uFFFD", result.Svg);
        Assert.Contains(face, result.Svg);
        Assert.Contains(result.Diagnostics, d => d.Code == "LAY004");
        Assert.Equal(LadderSvgRenderOptions.MaxLabelLines,
            element.Elements().Count(e => e.Name.LocalName == "text"));
        Assert.Contains("\u2026", element.ToString());
        Assert.Contains(operand, element.Elements().First(e => e.Name.LocalName == "title").Value);
    }

    /// <summary>An IR network list that fails while it is being read.</summary>
    private sealed class FaultyNetworkList : IReadOnlyList<LadderNetwork>
    {
        public int Count => 2;

        public LadderNetwork this[int index] => throw new InvalidOperationException("simulated preview fault");

        public IEnumerator<LadderNetwork> GetEnumerator() => throw new InvalidOperationException("simulated preview fault");

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class OversizedUnreadableNodeList(int count) : IReadOnlyList<LadderNode>
    {
        public int Count => count;

        public LadderNode this[int index] => throw new InvalidOperationException("node list should not be read before budget rejection");

        public IEnumerator<LadderNode> GetEnumerator() => throw new InvalidOperationException("node list should not be enumerated before budget rejection");

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static LadderProgram ProgramOf(params LadderNetwork[] networks) =>
        new() { ProgramId = "program", Networks = networks };

    private static LadderNetwork NetworkOf(
        string id,
        string? title,
        string? comment,
        LadderNode[] nodes,
        LadderConnection[]? connections = null) => new()
        {
            Id = id,
            Title = title,
            Comment = comment,
            Nodes = nodes,
            Connections = connections ?? Array.Empty<LadderConnection>()
        };

    private static LadderNode Node(string id, LadderElementKind kind, string? variable = null, string? comment = null) => new()
    {
        Id = id,
        Kind = kind,
        Variable = variable,
        Comment = comment,
        Ports = new[] { new LadderPort("in", "in"), new LadderPort("out", "out") }
    };

    private static LadderConnection Conn(string id, string source, string target) => new(id, source, "out", target, "in");

    private static LadderNode[] Chain(int count) => Enumerable.Range(0, count)
        .Select(i => Node($"s{i:D2}", i % 2 == 0 ? LadderElementKind.NormallyOpenContact : LadderElementKind.Compare, $"V{i}"))
        .ToArray();

    private static XDocument Parse(LadderSvgRenderResult result) => XDocument.Parse(result.Svg);

    private static XElement NodeXml(LadderElementKind kind, string variable)
    {
        var node = new LadderNode { Id = "g1", Kind = kind, Variable = variable };
        return NodeElement(Parse(new LadderSvgRenderer().Render(ProgramOf(NetworkOf("net", null, null, new[] { node })))), "g1");
    }

    private static IEnumerable<XElement> Nodes(XDocument document) =>
        document.Descendants().Where(e => e.Attribute("data-node-id") != null);

    private static IEnumerable<XElement> Wires(XDocument document) =>
        document.Descendants().Where(e => e.Attribute("data-connection-id") != null);

    private static XElement Wire(XDocument document, string id) =>
        Wires(document).Single(w => (string?)w.Attribute("data-connection-id") == id);

    private static XElement NodeElement(XDocument document, string id) =>
        Nodes(document).Single(e => (string?)e.Attribute("data-node-id") == id);

    private static string Column(XDocument document, string id) =>
        (string?)NodeElement(document, id).Attribute("data-column") ?? string.Empty;

    private static string Row(XDocument document, string id) =>
        (string?)NodeElement(document, id).Attribute("data-row") ?? string.Empty;

    private static string NodeText(XDocument document, string id) => NodeElement(document, id).ToString();

    private static IEnumerable<XElement> Paths(XElement node) => node.Elements().Where(e => e.Name.LocalName == "path");

    private static string PathOf(XElement path) => (string?)path.Attribute("d") ?? string.Empty;
    private static XElement Rect(XDocument document, string id) =>
        NodeElement(document, id).Elements().First(e => e.Name.LocalName == "rect");

    private static bool PathIntersectsRect(XElement path, XElement rect)
    {
        var tokens = PathOf(path).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var x = int.Parse(tokens[1], CultureInfo.InvariantCulture);
        var y = int.Parse(tokens[2], CultureInfo.InvariantCulture);
        var left = IntAttr(rect, "x");
        var top = IntAttr(rect, "y");
        var right = left + IntAttr(rect, "width");
        var bottom = top + IntAttr(rect, "height");

        for (var i = 3; i + 1 < tokens.Length; i += 2)
        {
            var next = int.Parse(tokens[i + 1], CultureInfo.InvariantCulture);
            if (tokens[i] == "H")
            {
                if (y > top && y < bottom && Math.Max(x, next) > left && Math.Min(x, next) < right)
                {
                    return true;
                }

                x = next;
            }
            else if (tokens[i] == "V")
            {
                if (x > left && x < right && Math.Max(y, next) > top && Math.Min(y, next) < bottom)
                {
                    return true;
                }

                y = next;
            }
        }

        return false;
    }

    private static int IntAttr(XElement element, string name) =>
        int.Parse(element.Attribute(name)?.Value ?? throw new InvalidOperationException($"Missing attribute '{name}'."), CultureInfo.InvariantCulture);

    private static int RectHeight(XDocument document, string id) =>
        IntAttr(Rect(document, id), "height");

    private static IEnumerable<(int X, int Y)> JunctionDots(XDocument document) =>
        document.Descendants()
            .Where(e => e.Name.LocalName == "circle" && (string?)e.Attribute("r") == "3")
            .Select(e => (IntAttr(e, "cx"), IntAttr(e, "cy")));

    private static (int X, int Y) JunctionOf(XDocument document, string id, bool right)
    {
        var rect = Rect(document, id);
        var x = IntAttr(rect, "x");
        var width = IntAttr(rect, "width");
        var y = IntAttr(rect, "y");
        var height = IntAttr(rect, "height");
        return (right ? x + width : x, y + height / 2);
    }
}
