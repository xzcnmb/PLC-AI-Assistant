using PlcMcp.Engineering.Analyzers;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Tests;

public class StPrecheckAnalyzerTests
{
    private readonly StPrecheckAnalyzer _analyzer = new();

    [Fact]
    public void Analyze_ValidStructuredText_ReturnsPassedWithVendorDisclaimer()
    {
        var code = """
            PROGRAM MainLogic
            VAR
                bStart : BOOL;
                nCounter : INT;
            END_VAR

            IF bStart THEN
                nCounter := nCounter + 1;
            END_IF;
            END_PROGRAM
            """;

        var result = _analyzer.Analyze(code);

        Assert.True(result.Passed);
        Assert.False(result.IsVendorCompiler);
        Assert.Contains("Not a vendor compiler verification", result.Disclaimer);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Analyze_UnmatchedIfStatement_ReportsError()
    {
        var code = """
            IF bSensor THEN
                nSpeed := 100;
            // Missing END_IF
            """;

        var result = _analyzer.Analyze(code);

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, d => d.Code == "ST001" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Analyze_UnclosedComment_ReportsError()
    {
        var code = """
            (* This is an unclosed comment
            nSpeed := 10;
            """;

        var result = _analyzer.Analyze(code);

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, d => d.Code == "ST010" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Analyze_UnbalancedParenthesis_ReportsError()
    {
        var code = """
            nResult := (10 + (20 * 2);
            """;

        var result = _analyzer.Analyze(code);

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && (d.Code == "ST011" || d.Code == "ST012"));
    }

    [Fact]
    public void Analyze_SuspiciousAssignmentInIfCondition_ReportsWarning()
    {
        var code = """
            IF bSensor := TRUE THEN
                nSpeed := 50;
            END_IF;
            """;

        var result = _analyzer.Analyze(code);

        Assert.Contains(result.Diagnostics, d => d.Code == "ST014" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Analyze_MissingSemicolon_ReportsWarning()
    {
        var code = """
            nValue := 42
            """;

        var result = _analyzer.Analyze(code);

        Assert.Contains(result.Diagnostics, d => d.Code == "ST013" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Analyze_UnassignedLocatedQOutput_ReportsWarningST015AndStaysHeuristic()
    {
        var code = """
            PROGRAM ConveyorControl
            VAR
                bStart AT %IX0.0 : BOOL;
                bMotorRun AT %QX0.0 : BOOL := FALSE;
            END_VAR

            IF bStart THEN
                // No assignment to bMotorRun
            END_IF;
            END_PROGRAM
            """;

        var result = _analyzer.Analyze(code);

        Assert.True(result.Passed);
        Assert.False(result.IsVendorCompiler);
        Assert.Contains("Not a vendor compiler verification", result.Disclaimer);
        var diag = Assert.Single(result.Diagnostics, d => d.Code == "ST015");
        Assert.Equal(DiagnosticSeverity.Warning, diag.Severity);
        Assert.Equal(4, diag.Line);
        Assert.Contains("bMotorRun", diag.Message);
        Assert.Contains("%QX0.0", diag.Message);
    }

    [Fact]
    public void Analyze_AssignedLocatedQOutput_CaseInsensitiveAndWhitespace_DoesNotReportST015()
    {
        var code = """
            PROGRAM MainLogic
            VAR_OUTPUT
                motor_cmd   at   %qx0.1  :  BOOL ;
                speed_out   AT   %QW2    :  INT ;
            END_VAR

            MOTOR_CMD
              := TRUE;
            Speed_Out := 1200;
            END_PROGRAM
            """;

        var result = _analyzer.Analyze(code);

        Assert.True(result.Passed);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "ST015");
    }

    [Fact]
    public void Analyze_PseudoAssignmentInCommentsAndStrings_StillReportsST015()
    {
        var code = """
            PROGRAM MainLogic
            VAR
                bValve AT %QX0.2 : BOOL;
                sLog : STRING;
            END_VAR

            // bValve := TRUE;
            (*
               bValve := TRUE;
               'don''t break'
            *)
            sLog := 'bValve := TRUE;';
            IF bValve = FALSE THEN
                sLog := "bValve := TRUE;";
            END_IF;
            END_PROGRAM
            """;

        var result = _analyzer.Analyze(code);

        Assert.True(result.Passed);
        var diag = Assert.Single(result.Diagnostics, d => d.Code == "ST015");
        Assert.Equal(DiagnosticSeverity.Warning, diag.Severity);
        Assert.Contains("bValve", diag.Message);
    }

    [Fact]
    public void Analyze_MultipleLocatedOutputs_FlagsOnlyUnassignedOnes()
    {
        var code = """
            PROGRAM MultiOut
            VAR
                bOutA AT %QX0.0 : BOOL;
                bOutB AT %QX0.1 : BOOL;
                nOutW AT %QW1 : WORD;
            END_VAR

            bOutA := TRUE;
            END_PROGRAM
            """;

        var result = _analyzer.Analyze(code);

        var st015 = result.Diagnostics.Where(d => d.Code == "ST015").ToList();
        Assert.Equal(2, st015.Count);
        Assert.Contains(st015, d => d.Message.Contains("bOutB") && d.Message.Contains("%QX0.1"));
        Assert.Contains(st015, d => d.Message.Contains("nOutW") && d.Message.Contains("%QW1"));
        Assert.DoesNotContain(st015, d => d.Message.Contains("bOutA"));
    }

    [Fact]
    public void Analyze_NoLocatedQDeclaration_DoesNotGuessByNameOrOtherAddress()
    {
        var code = """
            PROGRAM NoQOutputs
            VAR_INPUT
                bIn AT %IX0.0 : BOOL;
                bMisplaced AT %QX0.9 : BOOL;
            END_VAR
            VAR_OUTPUT
                nStatusWord : INT;
            END_VAR
            VAR
                bFlag AT %MX0.0 : BOOL;
                bMotorOut : BOOL;
            END_VAR

            IF bIn THEN
                bFlag := TRUE;
            END_IF;
            END_PROGRAM
            """;

        var result = _analyzer.Analyze(code);

        Assert.True(result.Passed);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "ST015");
    }

    [Fact]
    public void Analyze_IdentifierBoundaryAndStructMember_DoesNotSuppressST015()
    {
        var code = """
            PROGRAM BoundaryCheck
            VAR
                Out AT %QX0.0 : BOOL;
                Out2 : BOOL;
                Motor : INT;
            END_VAR

            Out2 := TRUE;
            Motor.Out := TRUE;
            Other := Out;
            END_PROGRAM
            """;

        var result = _analyzer.Analyze(code);

        var diag = Assert.Single(result.Diagnostics, d => d.Code == "ST015");
        Assert.Contains("'Out'", diag.Message);
    }

    [Fact]
    public void Analyze_BitSliceOrArrayIndexedAssignmentOnQOutput_ClearsST015()
    {
        var code = """
            PROGRAM BitWrite
            VAR_GLOBAL
                wStatus AT %QW4 : WORD;
            END_VAR

            wStatus.0 := TRUE;
            END_PROGRAM
            """;

        var result = _analyzer.Analyze(code);

        Assert.True(result.Passed);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "ST015");
    }

    [Fact]
    public void Analyze_VarSectionVariants_BalanceWithEndVarWithoutST006()
    {
        var code = """
            PROGRAM AllVarSections
            VAR_INPUT
                bEnable : BOOL;
            END_VAR
            VAR_OUTPUT
                bReady AT %QX0.0 : BOOL;
            END_VAR
            VAR_IN_OUT
                nCounter : INT;
            END_VAR
            VAR_GLOBAL
                bGlobalFlag : BOOL;
            END_VAR
            VAR_EXTERNAL
                bExtSignal : BOOL;
            END_VAR
            VAR_TEMP
                nScratch : INT;
            END_VAR
            VAR_STAT
                var_flag : BOOL;
            END_VAR

            bReady := bEnable AND NOT var_flag;
            END_PROGRAM
            """;

        var result = _analyzer.Analyze(code);

        Assert.True(result.Passed);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "ST006");
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "ST015");
    }

    [Fact]
    public void Analyze_UnclosedVarOutput_ReportsST006()
    {
        var code = """
            PROGRAM UnclosedVarOutput
            VAR_OUTPUT
                bOut AT %QX0.0 : BOOL;

            bOut := TRUE;
            END_PROGRAM
            """;

        var result = _analyzer.Analyze(code);

        Assert.False(result.Passed);
        var diag = Assert.Single(result.Diagnostics, d => d.Code == "ST006");
        Assert.Equal(DiagnosticSeverity.Error, diag.Severity);
    }

    [Fact]
    public void Analyze_VarInputAndVarOutput_WithVarPrefixIdentifiers_BalancesWithoutST006()
    {
        var code = """
            PROGRAM MultiSectionVarBalance
            VAR_INPUT
                bIn AT %IX0.0 : BOOL;
                bMisplaced AT %QX0.9 : BOOL;
                VARIABLE : BOOL;
            END_VAR
            VAR_OUTPUT
                bOut AT %QX0.0 : BOOL;
                VAR_CUSTOM AT %QX0.1 : BOOL;
            END_VAR

            IF bIn AND VARIABLE THEN
                bOut := TRUE;
                VAR_CUSTOM := FALSE;
            END_IF;
            END_PROGRAM
            """;

        var result = _analyzer.Analyze(code);

        Assert.True(result.Passed);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "ST006");
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "ST015");
    }

    [Fact]
    public void Analyze_VarOutputAndVarUnassignedQ_IgnoresVarInputQAndNonQOrUnmappedVars()
    {
        var code = """
            PROGRAM SectionBoundaryCheck
            VAR_INPUT
                bIn AT %IX0.0 : BOOL;
                bMisplacedInputQ AT %QX0.9 : BOOL;
            END_VAR
            VAR_OUTPUT
                bUnmappedOut : BOOL;
                bMissingWildcardQ AT %Q* : BOOL;
            END_VAR
            VAR
                bFlag AT %MX0.0 : BOOL;
                bAssignedQ AT %QX0.2 : BOOL;
                wUnassignedQ AT %QW1 : WORD;
            END_VAR

            IF bIn THEN
                bFlag := TRUE;
                bAssignedQ := TRUE;
            END_IF;
            END_PROGRAM
            """;

        var result = _analyzer.Analyze(code);

        Assert.True(result.Passed);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "ST006");
        var st015 = result.Diagnostics.Where(d => d.Code == "ST015").ToList();
        Assert.Equal(2, st015.Count);
        Assert.Contains(st015, d => d.Message.Contains("bMissingWildcardQ") && d.Message.Contains("%Q*"));
        Assert.Contains(st015, d => d.Message.Contains("wUnassignedQ") && d.Message.Contains("%QW1"));
        Assert.DoesNotContain(st015, d => d.Message.Contains("bMisplacedInputQ"));
        Assert.DoesNotContain(st015, d => d.Message.Contains("bUnmappedOut"));
        Assert.DoesNotContain(st015, d => d.Message.Contains("bFlag"));
        Assert.DoesNotContain(st015, d => d.Message.Contains("bAssignedQ"));
    }
}
