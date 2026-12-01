using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Validation;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Projects.Validation;

/// <summary>Combines domain/topology checks with binding and type checks against the declared variable table.</summary>
public sealed class LadderProjectValidator
{
    public IReadOnlyList<LadderDiagnostic> Validate(EngineeringProject project, LadderProgram program)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(program);
        var diagnostics = new List<LadderDiagnostic>();
        if (project.Variables is null || program.Networks is null || program.Networks.Any(n => n is null ||
            n.Elements is null || n.Connections is null || n.Elements.Any(e => e is null) || n.Connections.Any(c => c is null)))
            return [new(DiagnosticSeverity.Error, "ENG-100", "Variable table, networks, elements and connections must not be null.")];
        diagnostics.AddRange(new EngineeringProjectValidator().Validate(project).Diagnostics);
        diagnostics.AddRange(new LadderValidator().Validate(program));
        var variables = project.Variables.Where(v => v is not null && !string.IsNullOrWhiteSpace(v.Name))
            .GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var network in program.Networks)
        foreach (var element in network.Elements)
        {
            var resolved = new Dictionary<string, LadderValueKind>(StringComparer.Ordinal);
            foreach (var reference in LadderValidator.ReferencedVariables(element)) Resolve(reference);
            if (element is NormallyOpenContact or NormallyClosedContact or PositiveEdgeContact or NegativeEdgeContact || LadderValidator.IsCoil(element))
                Require(element.Variable, LadderValueKind.Bool);
            if (LadderValidator.IsCoil(element)) Writable(element.Variable);
            var instance = LadderValidator.InstanceOf(element);
            if (instance is not null)
            {
                var expected = element switch
                {
                    TimerOn => "TON", TimerOff => "TOF", TimerPulse => "TP",
                    CounterUp => "CTU", CounterDown => "CTD", CounterUpDown => "CTUD", _ => ""
                };
                if (!variables.TryGetValue(instance, out var definition)) Error("ENG-101", $"Instance '{instance}' is not declared.");
                else if (definition.Kind != VariableKind.Instance || !definition.DataType.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    Error("ENG-104", $"Instance '{instance}' must have kind Instance and type {expected}.");
                Require(LadderValidator.PresetOf(element), element is TimerOn or TimerOff or TimerPulse ? LadderValueKind.Time : LadderValueKind.Int);
            }
            switch (element)
            {
                case CounterUp c when c.Reset is not null: Require(c.Reset, LadderValueKind.Bool); break;
                case CounterDown c when c.Load is not null: Require(c.Load, LadderValueKind.Bool); break;
                case CounterUpDown c:
                    if (c.Reset is not null) Require(c.Reset, LadderValueKind.Bool);
                    if (c.Load is not null) Require(c.Load, LadderValueKind.Bool);
                    if (c.CountDown is not null) Require(c.CountDown, LadderValueKind.Bool);
                    break;
                case Move m:
                    Writable(m.Target);
                    Compatible(m.Source, m.Target, allowNumericPromotion: true);
                    break;
                case Arithmetic a:
                    Writable(a.Target);
                    foreach (var operand in new[] { a.OperandA, a.OperandB, a.Target })
                    {
                        var kind = Resolve(operand);
                        if (kind != LadderValueKind.Unknown && kind is not (LadderValueKind.Int or LadderValueKind.Real))
                            Error("ENG-102", $"Arithmetic operand '{operand}' must be numeric.");
                    }
                    Compatible(a.OperandA, a.Target, allowNumericPromotion: true);
                    Compatible(a.OperandB, a.Target, allowNumericPromotion: true);
                    break;
                case Compare c: Compatible(c.OperandA, c.OperandB, allowNumericPromotion: true, comparison: true); break;
                case FunctionBlockCall f:
                    if (!variables.TryGetValue(f.Instance, out var definition) || definition.Kind != VariableKind.Instance ||
                        !definition.DataType.Equals(f.BlockType, StringComparison.OrdinalIgnoreCase))
                        Error("ENG-104", $"Function-block instance '{f.Instance}' must be declared with type '{f.BlockType}'.");
                    break;
            }

            void Error(string code, string message) => diagnostics.Add(new(DiagnosticSeverity.Error, code, message, network.Id, element.Id));
            LadderValueKind Resolve(string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) { Error("ENG-101", "A variable or operand is required."); return LadderValueKind.Unknown; }
                if (resolved.TryGetValue(value, out var previous)) return previous;
                var name = value.Trim();
                LadderValueKind kind;
                if (variables.TryGetValue(name, out var variable))
                {
                    kind = LadderValue.KindForDataType(variable.DataType);
                    if (kind == LadderValueKind.Unknown)
                        Error("ENG-102", $"'{name}' has non-scalar or unsupported type '{variable.DataType}'; use a declared scalar member.");
                }
                else if (TryMember(name, out var memberKind)) kind = memberKind;
                else if (!LadderConditionGraph.IsIdentifier(name) || name.Equals("true", StringComparison.OrdinalIgnoreCase) || name.Equals("false", StringComparison.OrdinalIgnoreCase))
                {
                    if (LadderValue.TryParse(name, null, out var literal) &&
                        (literal.Kind != LadderValueKind.Text || name.StartsWith('\'') && name.EndsWith('\''))) kind = literal.Kind;
                    else { Error("ENG-101", $"Operand '{name}' is not a declared variable or supported literal."); kind = LadderValueKind.Unknown; }
                }
                else { Error("ENG-101", $"Variable '{name}' is not declared, or its instance member is invalid."); kind = LadderValueKind.Unknown; }
                resolved[value] = kind;
                return kind;
            }
            bool TryMember(string name, out LadderValueKind kind)
            {
                kind = LadderValueKind.Unknown;
                var parts = name.Split('.');
                if (parts.Length != 2 || !variables.TryGetValue(parts[0], out var root) || root.Kind != VariableKind.Instance) return false;
                var member = parts[1].ToUpperInvariant();
                var type = root.DataType.ToUpperInvariant();
                if (type is "TON" or "TOF" or "TP") kind = member switch { "Q" => LadderValueKind.Bool, "ET" => LadderValueKind.Time, _ => LadderValueKind.Unknown };
                if (type is "CTU" or "CTD") kind = member switch { "Q" => LadderValueKind.Bool, "CV" => LadderValueKind.Int, _ => LadderValueKind.Unknown };
                if (type == "CTUD") kind = member switch { "QU" or "QD" => LadderValueKind.Bool, "CV" => LadderValueKind.Int, _ => LadderValueKind.Unknown };
                return kind != LadderValueKind.Unknown;
            }
            void Require(string? value, LadderValueKind expected)
            {
                var actual = Resolve(value);
                if (actual != LadderValueKind.Unknown && actual != expected) Error("ENG-102", $"'{value}' must have type {expected}, found {actual}.");
            }
            void Writable(string? name)
            {
                if (name is null || !variables.TryGetValue(name, out var definition) || !VariableTypeRules.IsWritable(definition.Kind) || definition.Kind == VariableKind.Instance)
                    Error("ENG-103", $"'{name}' is not a writable scalar variable (inputs, constants and instance members are read-only).");
            }
            void Compatible(string source, string destination, bool allowNumericPromotion, bool comparison = false)
            {
                var a = Resolve(source); var b = Resolve(destination);
                if (a == LadderValueKind.Unknown || b == LadderValueKind.Unknown || a == b) return;
                if (allowNumericPromotion && (a is LadderValueKind.Int or LadderValueKind.Real) && (b is LadderValueKind.Int or LadderValueKind.Real) &&
                    (comparison || b == LadderValueKind.Real)) return;
                Error("ENG-102", $"Incompatible types: '{source}' ({a}) and '{destination}' ({b}); implicit narrowing is unsupported.");
            }
        }
        return diagnostics;
    }
}
