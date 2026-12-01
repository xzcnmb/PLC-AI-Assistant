using System.Text.RegularExpressions;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks2;

/// <summary>
/// Resolves IR variable references to Mitsubishi device tokens (<c>X0</c>, <c>Y1F</c>, <c>M100</c>, <c>T0</c>,
/// <c>C10</c>, <c>D200</c>, <c>SM400</c>) using the addresses declared by the project.
/// <para>
/// Only declared addresses are used: nothing is invented. Sources, in priority order:
/// <see cref="VariableDefinition.Address"/>, then <see cref="DeviceSignal.Address"/> of
/// <see cref="DeviceDefinition.Signals"/>, then a reference that already IS a device token. Composite instance members
/// <c>{Instance}.Q</c> and <c>{Instance}.QU</c> resolve to the instance device (a timer/counter contact uses the same
/// token), while <c>.ET</c>, <c>.CV</c> and <c>.QD</c> have no single-device equivalent in this backend and are
/// rejected instead of being guessed.
/// </para>
/// <para>
/// Device-type validation is deliberately shallow (<c>1–2 letters + hexadecimal digits</c>): the legal device set and
/// the address ranges depend on the CPU family and were NOT verified against GX Works2 here.
/// </para>
/// </summary>
public sealed class GxWorks2DeviceMap
{
    private static readonly Regex PlausibleDevice = new(
        "^[A-Za-z]{1,2}[0-9A-Fa-f]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] AddressableMembers = ["Q", "QU"];
    private static readonly string[] NonAddressableMembers = ["ET", "CV", "QD"];

    private readonly Dictionary<string, string> _byReference;

    private GxWorks2DeviceMap(Dictionary<string, string> byReference)
    {
        _byReference = byReference;
    }

    public static GxWorks2DeviceMap Build(EngineeringProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var byReference = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var variable in project.Variables)
        {
            var device = Normalize(variable.Address);
            if (!IsPlausibleDevice(device)) continue;
            byReference[variable.Name] = device;

        }

        foreach (var device in project.Devices)
        {
            foreach (var signal in device.Signals)
            {
                if (byReference.ContainsKey(signal.Variable)) continue;
                var mapped = Normalize(signal.Address);
                if (!IsPlausibleDevice(mapped)) continue;
                byReference[signal.Variable] = mapped;
            }
        }

        return new GxWorks2DeviceMap(byReference);
    }

    /// <summary>
    /// Resolves <paramref name="reference"/>. On failure <paramref name="problem"/> explains why, so callers can report a
    /// precise diagnostic instead of emitting a wrong device.
    /// </summary>
    public bool TryResolve(string? reference, out string device, out string? problem)
    {
        device = string.Empty;
        problem = null;
        if (string.IsNullOrWhiteSpace(reference))
        {
            problem = "the reference is empty";
            return false;
        }

        var trimmed = reference.Trim();
        if (_byReference.TryGetValue(trimmed, out var declared))
        {
            device = declared;
            return true;
        }

        var dot = trimmed.LastIndexOf('.');
        if (dot > 0 && dot < trimmed.Length - 1)
        {
            var instance = trimmed[..dot];
            var member = trimmed[(dot + 1)..];
            if (_byReference.TryGetValue(instance, out var instanceDevice))
            {
                if (AddressableMembers.Contains(member, StringComparer.OrdinalIgnoreCase))
                {
                    device = instanceDevice;
                    return true;
                }
                if (NonAddressableMembers.Contains(member, StringComparer.OrdinalIgnoreCase))
                {
                    problem = $"instance member '.{member}' of '{instance}' has no single-device GX Works2 equivalent in this backend";
                    return false;
                }
            }
        }

        if (IsPlausibleDevice(trimmed))
        {
            device = Normalize(trimmed);
            return true;
        }

        problem = $"no Mitsubishi device address is declared for '{trimmed}'";
        return false;
    }

    public static bool IsPlausibleDevice(string? device)
        => !string.IsNullOrWhiteSpace(device) && PlausibleDevice.IsMatch(Normalize(device));

    /// <summary>Uppercases and strips whitespace so <c>m 100</c> and <c>M100</c> produce the same token.</summary>
    public static string Normalize(string? device)
        => string.IsNullOrEmpty(device) ? string.Empty : device.Replace(" ", string.Empty).Replace("\t", string.Empty).ToUpperInvariant();

    /// <summary>Operand text for an IR operand: a device, a <c>K</c> constant, or a passthrough literal.</summary>
    public bool TryResolveOperand(string? operand, out string text, out LadderDiagnostic? diagnostic)
    {
        text = string.Empty;
        diagnostic = null;

        if (string.IsNullOrWhiteSpace(operand))
        {
            diagnostic = GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnresolvedOperand, "An operand is empty.");
            return false;
        }

        var trimmed = operand.Trim();
        if (TryConvertConstant(trimmed, out var constant))
        {
            text = constant;
            return true;
        }

        if (!LadderConditionGraph.IsIdentifier(trimmed))
        {
            // Quoted strings / E-notation / already-prefixed constants are passed through unchanged.
            text = trimmed;
            return true;
        }

        if (TryResolve(trimmed, out var device, out var problem))
        {
            text = device;
            return true;
        }

        diagnostic = GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnresolvedOperand,
            $"Operand '{trimmed}' cannot be expressed as a GX Works2 operand: {problem}.");
        return false;
    }

    /// <summary>Plain decimal integers become <c>Knn</c> constants; anything else is left to the caller.</summary>
    private static bool TryConvertConstant(string text, out string constant)
    {
        constant = string.Empty;
        if (text.Length == 0) return false;
        var digits = text[0] == '+' || text[0] == '-' ? text[1..] : text;
        if (digits.Length == 0) return false;
        foreach (var ch in digits)
            if (ch < '0' || ch > '9') return false;
        constant = text[0] switch
        {
            '-' => "K" + text,      // K-5 is accepted by GX Works2 for signed constants
            '+' => "K" + digits,
            _ => "K" + text
        };
        return true;
    }
}
