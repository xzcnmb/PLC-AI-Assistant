using PlcMcp.Engineering.Generators.StateMachine;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using Xunit;

namespace PlcMcp.Engineering.Tests.Generators.StateMachine;

/// <summary>Locks the condition language (<c>ConditionExpression.Grammar</c>) as implemented by
/// <see cref="ConditionExpressionParser"/>: tree shape, operator mapping, variable collection and structured errors.</summary>
public class ConditionExpressionParserTests
{
    [Fact]
    public void ParsesAndOrNotWithPrecedence()
    {
        var result = ConditionExpressionParser.Parse("Start && !Stop || Sensor1");

        Assert.True(result.Success);
        Assert.Empty(result.Errors);
        Assert.Equal("(Start AND NOT Stop) OR Sensor1", LadderConditionText.ToText(result.Condition!));
        Assert.Equal(new[] { "Start", "Stop", "Sensor1" }, result.Variables);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void ParsesParenthesesAndGroupNegation()
    {
        var result = ConditionExpressionParser.Parse("!(A && B) || C");

        Assert.True(result.Success);
        Assert.Equal("NOT (A AND B) OR C", LadderConditionText.ToText(result.Condition!));
    }

    [Fact]
    public void ParsesKeywordsCaseInsensitively()
    {
        var result = ConditionExpressionParser.Parse("a anD NoT b Or c");

        Assert.True(result.Success);
        Assert.Equal("(a AND NOT b) OR c", LadderConditionText.ToText(result.Condition!));
    }

    [Theory]
    [InlineData("A = 1", "EQ")]
    [InlineData("A == 1", "EQ")]
    [InlineData("A != 1", "NE")]
    [InlineData("A <> 1", "NE")]
    [InlineData("A > 1", "GT")]
    [InlineData("A >= 1", "GE")]
    [InlineData("A < 1", "LT")]
    [InlineData("A <= 1", "LE")]
    public void MapsComparisonOperatorsToIrNames(string expression, string expected)
    {
        var result = ConditionExpressionParser.Parse(expression);

        Assert.True(result.Success);
        var compare = Assert.IsType<CompareCondition>(result.Condition);
        Assert.Equal(expected, compare.Operator);
        Assert.Equal("A", compare.OperandA);
        Assert.Equal("1", compare.OperandB);
        Assert.Equal(new[] { "A" }, result.Variables); // the literal operand is not a variable
    }

    [Fact]
    public void BangFollowedByEqualsIsComparisonAndBareBangIsNegation()
    {
        var result = ConditionExpressionParser.Parse("!Flag && Mode != 3");

        Assert.True(result.Success);
        var and = Assert.IsType<AndCondition>(result.Condition);
        Assert.Equal(2, and.Terms.Count);
        var contact = Assert.IsType<ContactCondition>(and.Terms[0]);
        Assert.Equal(("Flag", ContactForm.NormallyClosed), (contact.Variable, contact.Form));
        var compare = Assert.IsType<CompareCondition>(and.Terms[1]);
        Assert.Equal("NE", compare.Operator);
        Assert.Equal("Mode", compare.OperandA);
        Assert.Equal("3", compare.OperandB);
    }

    [Fact]
    public void DoubleNegationFoldsAwayAndSingleNegationFoldsIntoContactForm()
    {
        Assert.Equal("NOT Stop", LadderConditionText.ToText(ConditionExpressionParser.Parse("!Stop").Condition!));

        var back = ConditionExpressionParser.Parse("NOT NOT Run").Condition!;
        var contact = Assert.IsType<ContactCondition>(back);
        Assert.Equal(ContactForm.NormallyOpen, contact.Form);
    }

    [Fact]
    public void ParsesEdgeContacts()
    {
        var result = ConditionExpressionParser.Parse("R_EDGE(Start) && F_EDGE(Stop)");

        Assert.True(result.Success);
        var and = Assert.IsType<AndCondition>(result.Condition);
        Assert.Equal(ContactForm.RisingEdge, Assert.IsType<ContactCondition>(and.Terms[0]).Form);
        Assert.Equal(ContactForm.FallingEdge, Assert.IsType<ContactCondition>(and.Terms[1]).Form);
        Assert.Equal(new[] { "Start", "Stop" }, result.Variables);
    }

    [Fact]
    public void ParsesDottedInstanceMembersAndTimeLiterals()
    {
        var result = ConditionExpressionParser.Parse("T1.ET >= T#3s && Motor.Start");

        Assert.True(result.Success);
        var and = Assert.IsType<AndCondition>(result.Condition);
        var compare = Assert.IsType<CompareCondition>(and.Terms[0]);
        Assert.Equal(("GE", "T1.ET", "T#3s"), (compare.Operator, compare.OperandA, compare.OperandB));
        Assert.Equal("Motor.Start", Assert.IsType<ContactCondition>(and.Terms[1]).Variable);
        Assert.Equal(new[] { "T1.ET", "Motor.Start" }, result.Variables);
    }

    [Fact]
    public void ParsesQuotedTextOperandInComparison()
    {
        var result = ConditionExpressionParser.Parse("Mode == 'auto'");

        Assert.True(result.Success);
        var compare = Assert.IsType<CompareCondition>(result.Condition);
        Assert.Equal("EQ", compare.Operator);
        Assert.Equal("'auto'", compare.OperandB);
        Assert.Equal(new[] { "Mode" }, result.Variables); // 'auto' is a text literal, Mode is the variable
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("false", false)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("2.5", true)]
    public void BareLiteralsBecomeConstants(string expression, bool expected)
    {
        var result = ConditionExpressionParser.Parse(expression);

        Assert.True(result.Success);
        Assert.Equal(expected, Assert.IsType<ConstCondition>(result.Condition).Value);
        Assert.Empty(result.Variables);
    }

    [Fact]
    public void SkipsLineComments()
    {
        var result = ConditionExpressionParser.Parse("Start // press the start button\n && Stop");

        Assert.True(result.Success);
        Assert.Equal("Start AND Stop", LadderConditionText.ToText(result.Condition!));
        Assert.Equal(new[] { "Start", "Stop" }, result.Variables);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Start &&")]
    [InlineData("(Start")]
    [InlineData("Start Stop")]
    [InlineData("Start & Stop")]
    [InlineData("Start | Stop")]
    [InlineData("Start && 'abc")]
    [InlineData("'text'")]
    [InlineData("R_EDGE(1)")]
    [InlineData("A == ")]
    [InlineData(")")]
    public void ReportsStructuredErrorsForMalformedExpressions(string expression)
    {
        var result = ConditionExpressionParser.Parse(expression);

        Assert.False(result.Success);
        Assert.Null(result.Condition);
        Assert.NotEmpty(result.Errors);
        var error = result.Errors[0];
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        Assert.InRange(error.Position, 0, expression.Length);

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("GEN-SM-005", diagnostic.Code);
        Assert.Equal(ConditionExpressionParser.ParseErrorCode, diagnostic.Code);
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.Message));
    }

    [Fact]
    public void ErrorCarriesPositionAndTokenText()
    {
        var result = ConditionExpressionParser.Parse("Start && ");

        Assert.False(result.Success);
        var error = Assert.Single(result.Errors);
        Assert.Equal(9, error.Position);
        Assert.Contains("Expected a variable name or literal", error.Message);
        Assert.Contains("position 9", error.Describe());
    }

    [Fact]
    public void TryParseMirrorsParse()
    {
        Assert.True(ConditionExpressionParser.TryParse("Start && !Stop", out var condition));
        Assert.NotNull(condition);
        Assert.Equal("Start AND NOT Stop", LadderConditionText.ToText(condition!));

        Assert.False(ConditionExpressionParser.TryParse("Start &&", out var broken));
        Assert.Null(broken);
    }

    [Fact]
    public void ParsedTreeRoundTripsThroughTheNegationNormalForm()
    {
        var condition = ConditionExpressionParser.Parse("!(Start && Sensor1) || Stop").Condition!;
        var nnf = LadderConditionNegation.ToNegationNormalForm(condition, diagnostics: null);

        var rebuilt = ConditionExpressionParser.Parse("!Start || !Sensor1 || Stop").Condition!;
        Assert.Equal(LadderConditionText.ToText(nnf), LadderConditionText.ToText(rebuilt));
    }
}
