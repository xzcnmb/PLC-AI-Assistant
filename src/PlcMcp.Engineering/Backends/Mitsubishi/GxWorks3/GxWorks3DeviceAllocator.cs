using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks3;

/// <summary>Where a device assignment came from. User-declared addresses always win over auto-assignment.</summary>
public enum GxWorks3DeviceSource
{
    /// <summary>Taken from <see cref="VariableDefinition.Address"/>.</summary>
    VariableAddress,
    /// <summary>Taken from a <see cref="DeviceSignal.Address"/> of the project device table.</summary>
    DeviceSignalAddress,
    /// <summary>Allocated from the configured device window by this backend.</summary>
    AutoAssigned
}

/// <summary>One variable of the project variable table resolved to a MELSEC device (or explicitly not resolved).</summary>
public sealed record GxWorks3DeviceBinding(
    string Variable,
    string DataType,
    VariableKind Kind,
    GxWorks3Device? Device,
    GxWorks3DeviceSource? Source,
    int WordLength,
    string? Note)
{
    public bool HasDevice => Device.HasValue;

    public string DeviceText => Device?.Text ?? string.Empty;

    /// <summary>
    /// Literal text of a CONSTANT variable (<see cref="VariableDefinition.InitialValue"/>). A constant owns no device but
    /// must still be usable as an instruction operand, so it is resolved to a MELSEC K/H/E constant instead.
    /// </summary>
    public string? ConstantLiteral { get; init; }
}

/// <summary>Variable → device lookup plus the resolution rules for composite instance members (<c>T1.Q</c>, <c>C1.CV</c>).</summary>
public sealed class GxWorks3DeviceMap
{
    private readonly Dictionary<string, GxWorks3DeviceBinding> _bindings;

    public GxWorks3DeviceMap(IReadOnlyList<GxWorks3DeviceBinding> bindings)
    {
        Bindings = bindings;
        _bindings = bindings.ToDictionary(b => b.Variable, StringComparer.Ordinal);
    }

    public IReadOnlyList<GxWorks3DeviceBinding> Bindings { get; }

    public bool TryGetBinding(string variable, out GxWorks3DeviceBinding binding)
    {
        if (_bindings.TryGetValue(variable, out var found))
        {
            binding = found;
            return true;
        }
        binding = null!;
        return false;
    }

    /// <summary>
    /// Resolves a reference to a bit device. Accepts a plain variable, a timer/counter member that is a bit
    /// (<c>T1.Q</c>, <c>C1.Q</c>) or an already-numeric device text such as <c>X10</c>.
    /// </summary>
    public bool TryResolveBit(string? reference, out GxWorks3Device device, out string? error)
    {
        device = default;
        error = null;
        var text = (reference ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            error = "Empty variable reference.";
            return false;
        }

        // A variable of the project table always wins over a device-looking literal name ("M100" as a variable name).
        if (!_bindings.ContainsKey(BaseNameOf(text, out _))
            && GxWorks3Device.TryParse(text, out var direct, out _) && direct.DeviceClass is not (GxWorks3DeviceClass.T or GxWorks3DeviceClass.C))
        {
            if (!direct.IsBitDevice)
            {
                error = $"Device '{direct.Text}' is not a bit device.";
                return false;
            }
            device = direct;
            return true;
        }

        if (!TryResolveByReference(text, out var baseBinding, out var member, out var baseError))
        {
            error = baseError;
            return false;
        }

        var resolved = baseBinding.Device!.Value;
        if (member is null)
        {
            if (!resolved.IsBitDevice)
            {
                error = $"Variable '{baseBinding.Variable}' maps to word device '{resolved.Text}', which cannot be used as a contact/coil.";
                return false;
            }
            device = resolved;
            return true;
        }

        if (GxWorks3TypeMap.IsUnmappedMember(member))
        {
            error = $"Member '{member}' of '{baseBinding.Variable}' has no single MELSEC device reference in this offline backend.";
            return false;
        }
        if ((GxWorks3TypeMap.IsTimerInstanceType(baseBinding.DataType) || GxWorks3TypeMap.IsCounterInstanceType(baseBinding.DataType))
            && member == "Q"
            && resolved.IsBitDevice)
        {
            device = resolved;
            return true;
        }
        error = $"Member '{member}' of '{baseBinding.Variable}' ({baseBinding.DataType}) is not a bit member modelled by this backend.";
        return false;
    }

    /// <summary>Resolves a reference to a word device (data register, or the current value of a timer/counter).</summary>
    public bool TryResolveWord(string? reference, out GxWorks3Device device, out string? error)
    {
        device = default;
        error = null;
        var text = (reference ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            error = "Empty variable reference.";
            return false;
        }

        if (!_bindings.ContainsKey(BaseNameOf(text, out _)) && GxWorks3Device.TryParse(text, out var direct, out _))
        {
            if (!direct.HasWordValue)
            {
                error = $"Device '{direct.Text}' has no word value.";
                return false;
            }
            device = direct;
            return true;
        }

        if (!TryResolveByReference(text, out var baseBinding, out var member, out var baseError))
        {
            error = baseError;
            return false;
        }

        var resolved = baseBinding.Device!.Value;
        if (member is null)
        {
            if (!resolved.HasWordValue)
            {
                error = $"Variable '{baseBinding.Variable}' maps to bit device '{resolved.Text}', which has no word value.";
                return false;
            }
            device = resolved;
            return true;
        }

        if (GxWorks3TypeMap.IsUnmappedMember(member))
        {
            error = $"Member '{member}' of '{baseBinding.Variable}' has no single MELSEC device reference in this offline backend.";
            return false;
        }
        if (GxWorks3TypeMap.IsTimerInstanceType(baseBinding.DataType) && member == "ET")
        {
            device = resolved;
            return true;
        }
        if (GxWorks3TypeMap.IsCounterInstanceType(baseBinding.DataType) && member == "CV")
        {
            device = resolved;
            return true;
        }
        error = $"Member '{member}' of '{baseBinding.Variable}' ({baseBinding.DataType}) is not a word member modelled by this backend.";
        return false;
    }

    /// <summary>Resolves the binding of a plain variable or of the base of a composite reference (<c>T1</c> for <c>T1.Q</c>).</summary>
    public bool TryResolveByReference(string reference, out GxWorks3DeviceBinding binding, out string? member, out string? error)
    {
        binding = null!;
        member = null;
        error = null;
        var text = (reference ?? string.Empty).Trim();

        var baseName = BaseNameOf(text, out var compositeMember);
        member = compositeMember;

        if (!_bindings.TryGetValue(baseName, out var found))
        {
            error = $"'{baseName}' is not a variable of the project variable table.";
            return false;
        }
        if (!found.HasDevice)
        {
            error = $"Variable '{baseName}' has no MELSEC device assignment ({found.Note ?? "no device"}).";
            return false;
        }
        binding = found;
        return true;
    }

    /// <summary>Splits <c>Base.Member</c> references on the last dot (variable names may themselves contain a dot).</summary>
    private static string BaseNameOf(string text, out string? member)
    {
        var dot = text.LastIndexOf('.');
        if (dot <= 0)
        {
            member = null;
            return text;
        }
        member = text[(dot + 1)..];
        return text[..dot];
    }

    /// <summary>
    /// Literal text of a CONSTANT variable (unquoted), usable where an instruction needs a K/H/E operand.
    /// Returns false for any other variable or when the constant has no initial value.
    /// </summary>
    public bool TryResolveConstantLiteral(string? reference, out string literal)
    {
        literal = string.Empty;
        var text = (reference ?? string.Empty).Trim();
        if (text.Length == 0) return false;
        if (!_bindings.TryGetValue(text, out var binding)) return false;
        if (string.IsNullOrWhiteSpace(binding.ConstantLiteral)) return false;
        var value = binding.ConstantLiteral!.Trim();
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'') value = value[1..^1];
        literal = value;
        return value.Length > 0;
    }

    /// <summary>Variables that actually own a device (the rows of the device comment table).</summary>
    public IEnumerable<GxWorks3DeviceBinding> WithDevice => Bindings.Where(b => b.HasDevice);
}

public sealed record GxWorks3DeviceMapResult(GxWorks3DeviceMap Map, IReadOnlyList<LadderDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Assigns MELSEC devices to the project variable table. User-declared addresses
/// (<see cref="VariableDefinition.Address"/>, then <see cref="DeviceSignal.Address"/>) are honoured and validated;
/// everything else comes from the configured windows in declaration order, so the result is deterministic.
/// <para>
/// Honest scope: the windows are the caller's declaration, not a GX Works3 CPU parameter file. Allocation is
/// sequential — it does not try to match the device layout the real project uses.
/// </para>
/// </summary>
public sealed class GxWorks3DeviceAllocator
{
    private readonly GxWorks3BackendOptions _options;
    private readonly Dictionary<GxWorks3DeviceClass, GxWorks3DeviceWindow> _windows;
    private readonly Dictionary<GxWorks3DeviceClass, int> _cursors = new();

    public GxWorks3DeviceAllocator(GxWorks3BackendOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _windows = new Dictionary<GxWorks3DeviceClass, GxWorks3DeviceWindow>
        {
            [GxWorks3DeviceClass.X] = GxWorks3DeviceWindow.FromStart(_options.InputDeviceStart, _options.InputPoints),
            [GxWorks3DeviceClass.Y] = GxWorks3DeviceWindow.FromStart(_options.OutputDeviceStart, _options.OutputPoints),
            [GxWorks3DeviceClass.M] = GxWorks3DeviceWindow.FromStart(_options.InternalBitDeviceStart, _options.InternalBitPoints),
            [GxWorks3DeviceClass.D] = GxWorks3DeviceWindow.FromStart(_options.WordDeviceStart, _options.WordPoints),
            [GxWorks3DeviceClass.T] = GxWorks3DeviceWindow.FromStart(_options.TimerDeviceStart, _options.TimerPoints),
            [GxWorks3DeviceClass.C] = GxWorks3DeviceWindow.FromStart(_options.CounterDeviceStart, _options.CounterPoints)
        };
        foreach (var window in _windows.Values) _cursors[window.DeviceClass] = window.First;
    }

    public IReadOnlyDictionary<GxWorks3DeviceClass, GxWorks3DeviceWindow> Windows => _windows;

    public GxWorks3DeviceMapResult Build(EngineeringProject project)
    {
        if (project is null) throw new ArgumentNullException(nameof(project));
        return Build(project.Variables, CollectAddressHints(project));
    }

    /// <summary>Device signal addresses of the project device table, used only when the variable carries no address.</summary>
    public static IReadOnlyDictionary<string, string> CollectAddressHints(EngineeringProject project)
    {
        var hints = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var device in project.Devices)
        {
            foreach (var signal in device.Signals)
            {
                if (string.IsNullOrWhiteSpace(signal.Address)) continue;
                if (hints.ContainsKey(signal.Variable)) continue;
                hints[signal.Variable] = signal.Address!;
            }
        }
        return hints;
    }

    public GxWorks3DeviceMapResult Build(
        IReadOnlyList<VariableDefinition> variables,
        IReadOnlyDictionary<string, string>? addressHints = null)
    {
        if (variables is null) throw new ArgumentNullException(nameof(variables));
        addressHints ??= new Dictionary<string, string>(StringComparer.Ordinal);

        var diagnostics = new List<LadderDiagnostic>();
        var bindings = new List<GxWorks3DeviceBinding>(variables.Count);
        var occupied = new HashSet<GxWorks3Device>();

        foreach (var variable in variables)
        {
            if (variable.Kind == VariableKind.Constant)
            {
                bindings.Add(new GxWorks3DeviceBinding(variable.Name, variable.DataType, variable.Kind, null, null, 0,
                    "CONSTANT variable: kept as a literal, no device allocated.")
                {
                    ConstantLiteral = variable.InitialValue
                });
                diagnostics.Add(GxWorks3DiagnosticCodes.Info(
                    GxWorks3DiagnosticCodes.ConstantVariableSkipped,
                    $"Variable '{variable.Name}' is a CONSTANT; it stays a literal in the instruction list and is not part of the device comment table."));
                continue;
            }

            // Function-block instances are device-backed by their current-value word (T/C), not by an IEC data type,
            // so the instance types must be classified BEFORE the data-type table is consulted.
            var isInstance = variable.Kind == VariableKind.Instance;
            var isTimer = GxWorks3TypeMap.IsTimerInstanceType(variable.DataType);
            var isCounter = GxWorks3TypeMap.IsCounterInstanceType(variable.DataType);
            var wordLength = isInstance ? 1 : GxWorks3TypeMap.WordLengthOf(variable.DataType);
            var isBool = GxWorks3TypeMap.IsBool(variable.DataType);

            if (isInstance && !isTimer && !isCounter)
            {
                bindings.Add(new GxWorks3DeviceBinding(variable.Name, variable.DataType, variable.Kind, null, null, 0,
                    "Instance type has no device pool in this backend."));
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                    GxWorks3DiagnosticCodes.NoInstanceDevicePool,
                    $"Instance variable '{variable.Name}' of type '{variable.DataType}' has no device pool: only TON/TOF/TP (timer) and CTU/CTD/CTUD (counter) instances are mapped."));
                continue;
            }

            if (!isInstance && !isBool && wordLength == 0)
            {
                bindings.Add(new GxWorks3DeviceBinding(variable.Name, variable.DataType, variable.Kind, null, null, 0,
                    $"Data type '{variable.DataType}' is not modelled."));
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                    GxWorks3DiagnosticCodes.UnsupportedDataType,
                    $"Variable '{variable.Name}' has data type '{variable.DataType}', which this offline device model cannot represent. No device was assigned; the variable is unusable in the instruction list."));
                continue;
            }

            // 1) User-declared address (variable first, then device signal).
            string? declared = variable.Address;
            GxWorks3DeviceSource declaredSource = GxWorks3DeviceSource.VariableAddress;
            if (string.IsNullOrWhiteSpace(declared) && addressHints.TryGetValue(variable.Name, out var hint))
            {
                declared = hint;
                declaredSource = GxWorks3DeviceSource.DeviceSignalAddress;
            }

            if (!string.IsNullOrWhiteSpace(declared))
            {
                if (!GxWorks3Device.TryParse(declared, out var declaredDevice, out var parseError))
                {
                    bindings.Add(new GxWorks3DeviceBinding(variable.Name, variable.DataType, variable.Kind, null, null, wordLength,
                        $"Declared address '{declared}' rejected."));
                    diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                        GxWorks3DiagnosticCodes.InvalidDeviceAddress,
                        $"Variable '{variable.Name}': {parseError} The declared address '{declared}' was NOT used."));
                    continue;
                }

                var shapeError = CheckShape(variable, declaredDevice, wordLength, isBool);
                if (shapeError is not null)
                {
                    bindings.Add(new GxWorks3DeviceBinding(variable.Name, variable.DataType, variable.Kind, null, null, wordLength,
                        $"Declared address '{declaredDevice.Text}' rejected: {shapeError}"));
                    diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                        GxWorks3DiagnosticCodes.InvalidDeviceAddress,
                        $"Variable '{variable.Name}': {shapeError}"));
                    continue;
                }

                if (!TryOccupy(declaredDevice, Math.Max(1, wordLength), occupied))
                {
                    diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                        GxWorks3DiagnosticCodes.DuplicateDevice,
                        $"Variable '{variable.Name}': declared address '{declaredDevice.Text}' overlaps a device already used by another variable."));
                    bindings.Add(new GxWorks3DeviceBinding(variable.Name, variable.DataType, variable.Kind, declaredDevice, null, wordLength,
                        "Declared address overlaps another variable."));
                    continue;
                }

                if (wordLength > 1)
                {
                    diagnostics.Add(GxWorks3DiagnosticCodes.Info(
                        GxWorks3DiagnosticCodes.MultiWordVariable,
                        $"Variable '{variable.Name}' ({variable.DataType}) occupies {wordLength} consecutive words starting at {declaredDevice.Text}."));
                }

                bindings.Add(new GxWorks3DeviceBinding(variable.Name, variable.DataType, variable.Kind, declaredDevice, declaredSource, wordLength,
                    declaredSource == GxWorks3DeviceSource.VariableAddress ? "Address from the variable table." : "Address from the device signal table."));
                continue;
            }

            // 2) Auto-assign from the matching device window.
            var targetClass = PoolFor(variable, isBool);
            if (targetClass is null)
            {
                bindings.Add(new GxWorks3DeviceBinding(variable.Name, variable.DataType, variable.Kind, null, null, wordLength,
                    "No device pool matches this variable kind/data type."));
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                    GxWorks3DiagnosticCodes.UnsupportedDataType,
                    $"Variable '{variable.Name}' ({variable.Kind}, {variable.DataType}) has no device pool: BOOL inputs/outputs use X/Y, BOOL internals use M, word types use D."));
                continue;
            }

            if (!TryAllocate(targetClass.Value, Math.Max(1, wordLength), occupied, out var allocated))
            {
                var window = _windows[targetClass.Value];
                bindings.Add(new GxWorks3DeviceBinding(variable.Name, variable.DataType, variable.Kind, null, null, wordLength,
                    $"Device window {window.DeviceClass} exhausted."));
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                    GxWorks3DiagnosticCodes.DeviceWindowExhausted,
                    $"Variable '{variable.Name}' could not be allocated: the {window.DeviceClass} window {GxWorks3DeviceCatalog.Get(window.DeviceClass).Letter}{window.First}..{GxWorks3DeviceCatalog.Get(window.DeviceClass).Letter}{window.Last} is exhausted (widen the window through the target options)."));
                continue;
            }

            if (wordLength > 1)
            {
                diagnostics.Add(GxWorks3DiagnosticCodes.Info(
                    GxWorks3DiagnosticCodes.MultiWordVariable,
                    $"Variable '{variable.Name}' ({variable.DataType}) occupies {wordLength} consecutive words starting at {allocated.Text}."));
            }

            var note = targetClass.Value == GxWorks3DeviceClass.T || targetClass.Value == GxWorks3DeviceClass.C
                ? $"Auto-assigned from the {targetClass.Value} instance window."
                : $"Auto-assigned from the {targetClass.Value} window.";
            bindings.Add(new GxWorks3DeviceBinding(variable.Name, variable.DataType, variable.Kind, allocated, GxWorks3DeviceSource.AutoAssigned, wordLength, note));
        }

        return new GxWorks3DeviceMapResult(new GxWorks3DeviceMap(bindings), diagnostics);
    }

    private static string? CheckShape(VariableDefinition variable, GxWorks3Device device, int wordLength, bool isBool)
    {
        if (isBool && !device.IsBitDevice)
            return $"device '{device.Text}' is not a bit device but the variable data type is BOOL.";
        if (!isBool && !device.HasWordValue)
            return $"device '{device.Text}' has no word value but the variable data type is '{variable.DataType}'.";
        if (variable.Kind == VariableKind.Input && device.DeviceClass != GxWorks3DeviceClass.X)
            return $"an Input variable must use an X device, but '{device.Text}' is a {device.DeviceClass} device.";
        if (variable.Kind == VariableKind.Output && device.DeviceClass != GxWorks3DeviceClass.Y)
            return $"an Output variable must use a Y device, but '{device.Text}' is a {device.DeviceClass} device.";
        if (variable.Kind == VariableKind.Instance && GxWorks3TypeMap.IsTimerInstanceType(variable.DataType) && device.DeviceClass != GxWorks3DeviceClass.T)
            return $"a {variable.DataType} instance must use a T device, but '{device.Text}' is a {device.DeviceClass} device.";
        if (variable.Kind == VariableKind.Instance && GxWorks3TypeMap.IsCounterInstanceType(variable.DataType) && device.DeviceClass != GxWorks3DeviceClass.C)
            return $"a {variable.DataType} instance must use a C device, but '{device.Text}' is a {device.DeviceClass} device.";
        // Multi-word variables are validated against the declared window only when they were auto-assigned; a
        // user-declared address is taken as given (the user's CPU parameter file is authoritative there).
        return null;
    }

    private GxWorks3DeviceClass? PoolFor(VariableDefinition variable, bool isBool)
    {
        if (variable.Kind == VariableKind.Instance)
        {
            if (GxWorks3TypeMap.IsTimerInstanceType(variable.DataType)) return GxWorks3DeviceClass.T;
            if (GxWorks3TypeMap.IsCounterInstanceType(variable.DataType)) return GxWorks3DeviceClass.C;
            return null;
        }
        if (isBool)
        {
            return variable.Kind switch
            {
                VariableKind.Input => GxWorks3DeviceClass.X,
                VariableKind.Output => GxWorks3DeviceClass.Y,
                _ => GxWorks3DeviceClass.M
            };
        }
        return variable.Kind switch
        {
            VariableKind.Internal => GxWorks3DeviceClass.D,
            _ => null
        };
    }

    private bool TryAllocate(GxWorks3DeviceClass deviceClass, int length, HashSet<GxWorks3Device> occupied, out GxWorks3Device device)
    {
        device = default;
        if (!_windows.TryGetValue(deviceClass, out var window)) return false;
        var cursor = _cursors.TryGetValue(deviceClass, out var c) ? c : window.First;
        while (window.Fits(cursor, length))
        {
            var candidate = new GxWorks3Device(deviceClass, cursor);
            if (TryOccupy(candidate, length, occupied))
            {
                device = candidate;
                _cursors[deviceClass] = cursor + length;
                return true;
            }
            cursor++;
        }
        _cursors[deviceClass] = cursor;
        return false;
    }

    private static bool TryOccupy(GxWorks3Device device, int length, HashSet<GxWorks3Device> occupied)
    {
        for (var i = 0; i < length; i++)
        {
            if (!occupied.Add(device.Offset(i)))
            {
                // Roll back the partial reservation so a failed attempt leaves no phantom words behind.
                for (var j = 0; j < i; j++) occupied.Remove(device.Offset(j));
                return false;
            }
        }
        return true;
    }
}
