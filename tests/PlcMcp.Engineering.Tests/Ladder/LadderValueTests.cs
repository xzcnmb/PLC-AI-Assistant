using PlcMcp.Engineering.Ladder;
using Xunit;

namespace PlcMcp.Engineering.Tests.Ladder;

public class LadderValueTests
{
    [Theory]
    [InlineData("true", "BOOL", LadderValueKind.Bool)]
    [InlineData("0", "BOOL", LadderValueKind.Bool)]
    [InlineData("1", "BOOL", LadderValueKind.Bool)]
    [InlineData("-42", "INT", LadderValueKind.Int)]
    [InlineData("3.9", "INT", LadderValueKind.Int)]
    [InlineData("1.5", "REAL", LadderValueKind.Real)]
    [InlineData("T#2s", "TIME", LadderValueKind.Time)]
    [InlineData("'hello'", "STRING", LadderValueKind.Text)]
    [InlineData("hello", "WSTRING", LadderValueKind.Text)]
    public void TryParse_UsesDeclaredDataType(string text, string dataType, LadderValueKind kind)
    {
        Assert.True(LadderValue.TryParse(text, dataType, out var v));
        Assert.Equal(kind, v.Kind);
    }

    [Theory]
    [InlineData("TRUE", null, LadderValueKind.Bool)]
    [InlineData("T#1m30s", null, LadderValueKind.Time)]
    [InlineData("12", null, LadderValueKind.Int)]
    [InlineData("0", null, LadderValueKind.Int)]
    [InlineData("1", null, LadderValueKind.Int)]
    [InlineData("1.5", null, LadderValueKind.Real)]
    [InlineData("abc", null, LadderValueKind.Text)]
    [InlineData("'q'", null, LadderValueKind.Text)]
    public void TryParse_InfersWhenTypeUnknown(string text, string? dataType, LadderValueKind kind)
    {
        Assert.True(LadderValue.TryParse(text, dataType, out var v));
        Assert.Equal(kind, v.Kind);
    }

    [Fact]
    public void TryParse_RejectsInvalid()
    {
        Assert.False(LadderValue.TryParse("", "BOOL", out _));
        Assert.False(LadderValue.TryParse("maybe", "BOOL", out _));
        Assert.False(LadderValue.TryParse("abc", "INT", out _));
        Assert.Throws<FormatException>(() => LadderValue.Parse("x", "REAL"));
        Assert.True(LadderValue.TryParse("x", "UNKNOWN_TYPE", out var v));
        Assert.Equal(LadderValueKind.Text, v.Kind);
    }

    [Theory]
    [InlineData("T#1m30s", 90_000)]
    [InlineData("T#500ms", 500)]
    [InlineData("T#2h", 7_200_000)]
    [InlineData("T#1d", 86_400_000)]
    [InlineData("T#1m30s500ms", 90_500)]
    [InlineData("TIME#250ms", 250)]
    [InlineData("250", 250)]
    [InlineData("t#1.5s", 1500)]
    public void TryParseTime_AcceptsIecLiterals(string text, double expectedMs)
    {
        Assert.True(LadderValue.TryParseTime(text, out var t));
        Assert.Equal(expectedMs, t.TotalMilliseconds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("T#1x")]
    [InlineData("T#1s junk")]
    [InlineData("T#")]
    public void TryParseTime_RejectsMalformed(string text)
    {
        Assert.False(LadderValue.TryParseTime(text, out _));
    }

    [Theory]
    [InlineData(90_000, "T#90s")]
    [InlineData(2_000, "T#2s")]
    [InlineData(250, "T#250ms")]
    [InlineData(1_500, "T#1500ms")]
    [InlineData(3_600_000, "T#1h")]
    [InlineData(5_400_000, "T#90m")]
    [InlineData(172_800_000, "T#2d")]
    [InlineData(0, "T#0ms")]
    public void FormatTime_UsesLargestWholeUnit(double ms, string expected)
    {
        Assert.Equal(expected, LadderValue.FormatTime(TimeSpan.FromMilliseconds(ms)));
    }

    [Fact]
    public void KindForDataType_MapsIecTypes()
    {
        Assert.Equal(LadderValueKind.Bool, LadderValue.KindForDataType("bool"));
        Assert.Equal(LadderValueKind.Int, LadderValue.KindForDataType("DINT"));
        Assert.Equal(LadderValueKind.Int, LadderValue.KindForDataType("WORD"));
        Assert.Equal(LadderValueKind.Real, LadderValue.KindForDataType("LREAL"));
        Assert.Equal(LadderValueKind.Time, LadderValue.KindForDataType("TIME"));
        Assert.Equal(LadderValueKind.Text, LadderValue.KindForDataType("STRING"));
        Assert.Equal(LadderValueKind.Unknown, LadderValue.KindForDataType("TON"));
        Assert.Equal(LadderValueKind.Unknown, LadderValue.KindForDataType(null));
    }

    [Fact]
    public void Conversions_AreLenientAndExplicit()
    {
        Assert.Equal(1, LadderValue.Of(true).AsInt());
        Assert.Equal(0, LadderValue.Of(false).AsReal());
        Assert.Equal(4, LadderValue.Of(3.6).AsInt());
        Assert.Equal(250.0, LadderValue.Of(TimeSpan.FromMilliseconds(250)).AsReal());
        Assert.Equal(TimeSpan.FromMilliseconds(100), LadderValue.Of(100L).AsTime());
        Assert.False(LadderValue.Unknown.IsTruthy());
        Assert.True(LadderValue.Of("x").IsTruthy());
        Assert.False(LadderValue.Of(0d).IsTruthy());
        Assert.True(LadderValue.Of(TimeSpan.Zero).IsUnknown == false);
        Assert.Equal(LadderValueKind.Unknown, LadderValue.Unknown.Kind);
    }

    [Fact]
    public void ToText_IsCanonical()
    {
        Assert.Equal("true", LadderValue.Of(true).ToText());
        Assert.Equal("42", LadderValue.Of(42L).ToText());
        Assert.Equal("1.5", LadderValue.Of(1.5).ToText());
        Assert.Equal("T#3s", LadderValue.Of(TimeSpan.FromSeconds(3)).ToText());
        Assert.Equal("abc", LadderValue.Of("abc").ToText());
        Assert.Equal(string.Empty, LadderValue.Unknown.ToText());
    }
}
