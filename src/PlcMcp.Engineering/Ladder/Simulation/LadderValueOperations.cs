using System.Globalization;

namespace PlcMcp.Engineering.Ladder.Simulation;

internal enum ArithmeticOutcome { Success, UnknownOperator, DivisionByZero }

/// <summary>
/// Value-domain rules of the simulator: coercion into a declared type, comparison and arithmetic over
/// <see cref="LadderValue"/>. Kept separate from the scan engine so the numeric semantics are testable on their own.
/// </summary>
internal static class LadderValueOperations
{
    /// <summary>IEC data type name used when a variable is inferred from IR usage.</summary>
    public static string DataTypeFor(LadderValueKind kind) => kind switch
    {
        LadderValueKind.Bool => "BOOL",
        LadderValueKind.Int => "INT",
        LadderValueKind.Real => "REAL",
        LadderValueKind.Time => "TIME",
        LadderValueKind.Text => "STRING",
        _ => "INT"
    };

    /// <summary>
    /// Converts <paramref name="value"/> to the declared kind of its target. A declaration always wins:
    /// a BOOL coil over an INT tag stores 0/1, and an INT target truncates a REAL source.
    /// </summary>
    public static LadderValue Coerce(LadderValue value, LadderValueKind target) => target switch
    {
        LadderValueKind.Bool => LadderValue.Of(value.IsTruthy()),
        LadderValueKind.Int => LadderValue.Of(value.AsInt()),
        LadderValueKind.Real => LadderValue.Of(value.AsReal()),
        LadderValueKind.Time => LadderValue.Of(value.AsTime()),
        LadderValueKind.Text => LadderValue.Of(value.ToText()),
        _ => value
    };

    /// <summary>
    /// Comparison with PLC-like typing: two TIME operands compare as durations, a REAL on either side promotes to
    /// floating point, TEXT on either side compares ordinally, everything else compares as 64-bit integers.
    /// An unrecognised operator yields false; callers validate the operator first.
    /// </summary>
    public static bool Compare(LadderValue a, LadderValue b, string? op)
    {
        var sign = (a.Kind, b.Kind) switch
        {
            (LadderValueKind.Text, _) or (_, LadderValueKind.Text) => string.CompareOrdinal(a.ToText(), b.ToText()),
            (LadderValueKind.Time, LadderValueKind.Time) => a.TimeValue.CompareTo(b.TimeValue),
            (LadderValueKind.Real, _) or (_, LadderValueKind.Real) => a.AsReal().CompareTo(b.AsReal()),
            _ => a.AsInt().CompareTo(b.AsInt())
        };
        return op switch
        {
            "EQ" => sign == 0,
            "NE" => sign != 0,
            "GT" => sign > 0,
            "GE" => sign >= 0,
            "LT" => sign < 0,
            "LE" => sign <= 0,
            _ => false
        };
    }

    /// <summary>
    /// ADD/SUB/MUL/DIV/MOD over <paramref name="real"/> (floating point) or integer domain.
    /// DIV and MOD by zero never produce a value: the caller reports SIM-006 and keeps the previous target value.
    /// </summary>
    public static ArithmeticOutcome TryArithmetic(string? op, LadderValue a, LadderValue b, bool real, out LadderValue result)
    {
        result = LadderValue.Unknown;
        switch (op)
        {
            case "ADD":
            case "SUB":
            case "MUL":
            case "DIV":
            case "MOD":
                break;
            default:
                return ArithmeticOutcome.UnknownOperator;
        }

        if (real)
        {
            var x = a.AsReal();
            var y = b.AsReal();
            if (y == 0 && (op == "DIV" || op == "MOD")) return ArithmeticOutcome.DivisionByZero;
            var value = op switch
            {
                "ADD" => x + y,
                "SUB" => x - y,
                "MUL" => x * y,
                "DIV" => x / y,
                _ => x % y
            };
            result = LadderValue.Of(value);
            return ArithmeticOutcome.Success;
        }

        var p = a.AsInt();
        var q = b.AsInt();
        if (q == 0 && (op == "DIV" || op == "MOD")) return ArithmeticOutcome.DivisionByZero;
        var integral = op switch
        {
            "ADD" => p + q,
            "SUB" => p - q,
            "MUL" => p * q,
            "DIV" => p / q,
            _ => p % q
        };
        result = LadderValue.Of(integral);
        return ArithmeticOutcome.Success;
    }

    /// <summary>Parses an integer preset or variable text against the invariant culture.</summary>
    public static bool TryParseInt64(string? text, out long value)
        => long.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}
