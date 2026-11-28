using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Planning;

/// <summary>
/// Deterministic Phase 2 I/O suggestion and confirmed-address validation service.
/// Never invents physical addresses, hardware facts, or vendor mappings.
/// </summary>
public sealed class IoPlanningService
{
    public IoPlanningResult Plan(IoPlanningRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var diagnostics = new List<EngineeringDiagnostic>();
        var questions = new List<string>();
        var validSignals = new List<NormalizedSignal>();
        var signalsBySymbol = new Dictionary<string, NormalizedSignal>(StringComparer.OrdinalIgnoreCase);

        var sourceSignals = request.Signals ?? Array.Empty<IoSignalSpec>();
        for (var index = 0; index < sourceSignals.Count; index++)
        {
            var spec = sourceSignals[index];
            var path = $"signals[{index}]";
            if (spec is null)
            {
                diagnostics.Add(new("PLAN_NULL_ENTRY", "Signal specification entry must not be null.", path, DiagnosticSeverity.Error));
                continue;
            }

            var symbol = PlanningHelpers.Clean(spec.Symbol);
            if (symbol is null)
            {
                diagnostics.Add(new("PLAN_REQUIRED_SYMBOL", "Signal specification must provide a non-empty symbol.", $"{path}.symbol", DiagnosticSeverity.Error));
                continue;
            }

            if (!Enum.IsDefined(spec.DataType))
            {
                diagnostics.Add(new("PLAN_INVALID_DATA_TYPE", $"Signal '{symbol}' has undefined data type '{spec.DataType}'.", $"{path}.dataType", DiagnosticSeverity.Error));
                continue;
            }

            if (!Enum.IsDefined(spec.Direction))
            {
                diagnostics.Add(new("PLAN_INVALID_DIRECTION", $"Signal '{symbol}' has undefined direction '{spec.Direction}'.", $"{path}.direction", DiagnosticSeverity.Error));
                continue;
            }

            var deviceId = PlanningHelpers.Clean(spec.DeviceId);
            if (deviceId is not null && request.KnownDeviceIds is not null && !request.KnownDeviceIds.Contains(deviceId))
            {
                diagnostics.Add(new("PLAN_UNKNOWN_DEVICE", $"Signal '{symbol}' references unknown device '{deviceId}'.", $"{path}.deviceId", DiagnosticSeverity.Error));
            }

            var requirementIds = PlanningHelpers.NormalizeSortedStrings(spec.SourceRequirementIds);
            if (request.KnownRequirementIds is not null)
            {
                foreach (var reqId in requirementIds)
                {
                    if (!request.KnownRequirementIds.Contains(reqId))
                    {
                        diagnostics.Add(new("PLAN_UNKNOWN_REQUIREMENT", $"Signal '{symbol}' traces to unknown requirement '{reqId}'.", $"{path}.sourceRequirementIds", DiagnosticSeverity.Error));
                    }
                }
            }

            var normalized = new NormalizedSignal(
                Index: index,
                Symbol: symbol,
                DataType: spec.DataType,
                Direction: spec.Direction,
                DisplayName: PlanningHelpers.Clean(spec.DisplayName),
                Description: PlanningHelpers.Clean(spec.Description),
                DeviceId: deviceId,
                InitialValue: spec.InitialValue,
                Retain: spec.Retain,
                Comment: PlanningHelpers.Clean(spec.Comment),
                SourceRequirementIds: requirementIds,
                SafetyClassification: PlanningHelpers.Clean(spec.SafetyClassification) ?? "普通控制");

            if (signalsBySymbol.TryGetValue(symbol, out var existing))
            {
                var conflicts = existing.DataType != normalized.DataType ||
                                existing.Direction != normalized.Direction ||
                                !string.Equals(existing.DeviceId, normalized.DeviceId, StringComparison.OrdinalIgnoreCase);
                diagnostics.Add(new(
                    conflicts ? "PLAN_CONFLICTING_SIGNAL_DEFINITION" : "PLAN_DUPLICATE_SYMBOL",
                    conflicts
                        ? $"Signal symbol '{symbol}' is defined multiple times with conflicting data type, direction, or device."
                        : $"Signal symbol '{symbol}' is duplicated.",
                    $"{path}.symbol",
                    DiagnosticSeverity.Error));
                continue;
            }

            signalsBySymbol[symbol] = normalized;
            validSignals.Add(normalized);
        }

        var validatedBindings = ValidateConfirmedBindings(
            request.ConfirmedAddresses,
            signalsBySymbol,
            diagnostics);

        var sortedSignals = validSignals
            .OrderBy(s => DirectionSortOrder(s.Direction))
            .ThenBy(s => s.Symbol, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Symbol, StringComparer.Ordinal)
            .ToArray();

        var variables = new List<EngineeringVariable>(sortedSignals.Length);
        var suggestions = new List<IoSuggestionItem>(sortedSignals.Length);
        var unassignedIoSymbols = new List<string>();

        foreach (var signal in sortedSignals)
        {
            validatedBindings.TryGetValue(signal.Symbol, out var confirmedAddress);
            var isIoDirection = IsPhysicalIoDirection(signal.Direction);

            if (isIoDirection && confirmedAddress is null)
            {
                unassignedIoSymbols.Add(signal.Symbol);
                diagnostics.Add(new(
                    "PLAN_UNCONFIRMED_IO_ADDRESS",
                    $"I/O variable '{signal.Symbol}' ({signal.Direction}, {signal.DataType}) has no confirmed physical address; address kept null.",
                    $"variables[{signal.Symbol}].address",
                    DiagnosticSeverity.Info));
                questions.Add($"Confirm physical address for I/O variable '{signal.Symbol}' ({signal.Direction}, {signal.DataType}).");
            }

            variables.Add(new EngineeringVariable
            {
                Symbol = signal.Symbol,
                DisplayName = signal.DisplayName,
                Description = signal.Description,
                DataType = signal.DataType,
                Direction = signal.Direction,
                Address = confirmedAddress,
                DeviceId = signal.DeviceId,
                InitialValue = signal.InitialValue,
                Retain = signal.Retain,
                Comment = signal.Comment,
                SourceRequirementIds = signal.SourceRequirementIds,
                VendorMapping = new Dictionary<string, string>(StringComparer.Ordinal),
                SafetyClassification = signal.SafetyClassification
            });

            suggestions.Add(new IoSuggestionItem(
                Symbol: signal.Symbol,
                DataType: signal.DataType,
                Direction: signal.Direction,
                Address: confirmedAddress,
                IsAddressConfirmed: confirmedAddress is not null,
                DeviceId: signal.DeviceId,
                SourceRequirementIds: signal.SourceRequirementIds,
                SafetyClassification: signal.SafetyClassification));
        }

        return new IoPlanningResult(
            Variables: variables,
            Suggestions: suggestions,
            UnassignedIoSymbols: unassignedIoSymbols,
            ClarificationQuestions: PlanningHelpers.SortDistinctQuestions(questions),
            Diagnostics: PlanningHelpers.SortDiagnostics(diagnostics));
    }

    private static Dictionary<string, string> ValidateConfirmedBindings(
        IReadOnlyList<ConfirmedIoBinding>? rawBindings,
        IReadOnlyDictionary<string, NormalizedSignal> signalsBySymbol,
        ICollection<EngineeringDiagnostic> diagnostics)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (rawBindings is null || rawBindings.Count == 0)
        {
            return result;
        }

        var groupedBySymbol = new Dictionary<string, List<(int Index, string Symbol, string Address, PlcDataType? ExpectedDataType, EngineeringVariableDirection? ExpectedDirection)>>(StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < rawBindings.Count; index++)
        {
            var binding = rawBindings[index];
            var path = $"confirmedAddresses[{index}]";
            if (binding is null)
            {
                diagnostics.Add(new("PLAN_NULL_ENTRY", "Confirmed address binding entry must not be null.", path, DiagnosticSeverity.Error));
                continue;
            }

            var symbol = PlanningHelpers.Clean(binding.Symbol);
            var address = PlanningHelpers.Clean(binding.Address);
            if (symbol is null || address is null)
            {
                diagnostics.Add(new("PLAN_INVALID_CONFIRMED_BINDING", "Confirmed address binding must provide both a non-empty symbol and physical address.", path, DiagnosticSeverity.Error));
                continue;
            }

            if (binding.ExpectedDataType is { } expectedType && !Enum.IsDefined(expectedType))
            {
                diagnostics.Add(new("PLAN_INVALID_DATA_TYPE", $"Confirmed binding for '{symbol}' has undefined expected data type '{expectedType}'.", $"{path}.expectedDataType", DiagnosticSeverity.Error));
                continue;
            }

            if (binding.ExpectedDirection is { } expectedDir && !Enum.IsDefined(expectedDir))
            {
                diagnostics.Add(new("PLAN_INVALID_DIRECTION", $"Confirmed binding for '{symbol}' has undefined expected direction '{expectedDir}'.", $"{path}.expectedDirection", DiagnosticSeverity.Error));
                continue;
            }

            if (!groupedBySymbol.TryGetValue(symbol, out var entries))
            {
                entries = new List<(int, string, string, PlcDataType?, EngineeringVariableDirection?)>();
                groupedBySymbol[symbol] = entries;
            }
            entries.Add((index, symbol, address, binding.ExpectedDataType, binding.ExpectedDirection));
        }

        var candidateBySymbol = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var symbolsByAddress = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var pair in groupedBySymbol.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var entries = pair.Value;
            var first = entries[0];
            var hasSymbolConflict = false;

            if (entries.Count > 1)
            {
                var distinctAddresses = entries.Select(e => e.Address).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var distinctTypes = entries.Where(e => e.ExpectedDataType.HasValue).Select(e => e.ExpectedDataType!.Value).Distinct().ToArray();
                var distinctDirections = entries.Where(e => e.ExpectedDirection.HasValue).Select(e => e.ExpectedDirection!.Value).Distinct().ToArray();

                if (distinctAddresses.Length > 1 || distinctTypes.Length > 1 || distinctDirections.Length > 1)
                {
                    hasSymbolConflict = true;
                    diagnostics.Add(new(
                        "PLAN_CONFLICTING_CONFIRMED_BINDING",
                        $"Confirmed bindings for symbol '{first.Symbol}' conflict on address, data type, or direction; address was left unassigned.",
                        $"confirmedAddresses[{first.Symbol}]",
                        DiagnosticSeverity.Error));
                }
                else
                {
                    diagnostics.Add(new(
                        "PLAN_DUPLICATE_CONFIRMED_BINDING",
                        $"Confirmed binding for symbol '{first.Symbol}' was supplied multiple times with identical values.",
                        $"confirmedAddresses[{first.Symbol}]",
                        DiagnosticSeverity.Warning));
                }
            }

            if (!signalsBySymbol.TryGetValue(first.Symbol, out var signal))
            {
                diagnostics.Add(new(
                    "PLAN_UNUSED_CONFIRMED_ADDRESS",
                    $"Confirmed address '{first.Address}' for '{first.Symbol}' did not match any planned signal symbol.",
                    $"confirmedAddresses[{first.Symbol}]",
                    DiagnosticSeverity.Warning));
                continue;
            }

            var typeMismatch = entries.Any(e => e.ExpectedDataType.HasValue && e.ExpectedDataType.Value != signal.DataType);
            if (typeMismatch)
            {
                hasSymbolConflict = true;
                diagnostics.Add(new(
                    "PLAN_CONFIRMED_TYPE_CONFLICT",
                    $"Confirmed binding for '{signal.Symbol}' expects a different data type than planned signal type '{signal.DataType}'.",
                    $"confirmedAddresses[{signal.Symbol}].expectedDataType",
                    DiagnosticSeverity.Error));
            }

            var directionMismatch = entries.Any(e => e.ExpectedDirection.HasValue && e.ExpectedDirection.Value != signal.Direction);
            if (directionMismatch)
            {
                hasSymbolConflict = true;
                diagnostics.Add(new(
                    "PLAN_CONFIRMED_DIRECTION_CONFLICT",
                    $"Confirmed binding for '{signal.Symbol}' expects a different direction than planned signal direction '{signal.Direction}'.",
                    $"confirmedAddresses[{signal.Symbol}].expectedDirection",
                    DiagnosticSeverity.Error));
            }

            if (hasSymbolConflict)
            {
                continue;
            }

            candidateBySymbol[signal.Symbol] = first.Address;
            if (!symbolsByAddress.TryGetValue(first.Address, out var mappedSymbols))
            {
                mappedSymbols = new List<string>();
                symbolsByAddress[first.Address] = mappedSymbols;
            }
            mappedSymbols.Add(signal.Symbol);
        }

        foreach (var pair in symbolsByAddress.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (pair.Value.Count > 1)
            {
                var orderedSymbols = pair.Value.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ThenBy(s => s, StringComparer.Ordinal).ToArray();
                diagnostics.Add(new(
                    "PLAN_DUPLICATE_PHYSICAL_ADDRESS",
                    $"Physical address '{pair.Key}' is assigned to multiple symbols ({string.Join(", ", orderedSymbols)}); conflicted bindings were left unassigned.",
                    $"confirmedAddresses[{pair.Key}]",
                    DiagnosticSeverity.Error));
                continue;
            }

            var symbol = pair.Value[0];
            result[symbol] = pair.Key;
        }

        return result;
    }

    internal static int DirectionSortOrder(EngineeringVariableDirection direction) => direction switch
    {
        EngineeringVariableDirection.Input => 0,
        EngineeringVariableDirection.Output => 1,
        EngineeringVariableDirection.InOut => 2,
        EngineeringVariableDirection.Internal => 3,
        _ => 4
    };

    internal static bool IsPhysicalIoDirection(EngineeringVariableDirection direction) =>
        direction is EngineeringVariableDirection.Input or EngineeringVariableDirection.Output or EngineeringVariableDirection.InOut;

    private sealed record NormalizedSignal(
        int Index,
        string Symbol,
        PlcDataType DataType,
        EngineeringVariableDirection Direction,
        string? DisplayName,
        string? Description,
        string? DeviceId,
        JsonElement? InitialValue,
        bool Retain,
        string? Comment,
        IReadOnlyList<string> SourceRequirementIds,
        string SafetyClassification);
}

internal static class PlanningHelpers
{
    public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static IReadOnlyList<string> NormalizeSortedStrings(IEnumerable<string>? values)
    {
        if (values is null) return Array.Empty<string>();
        return values
            .Select(Clean)
            .Where(x => x is not null)
            .Select(x => x!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x, StringComparer.Ordinal)
            .ToArray();
    }

    public static IReadOnlyList<string> SortDistinctQuestions(IEnumerable<string> questions) =>
        questions
            .Select(Clean)
            .Where(x => x is not null)
            .Select(x => x!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

    public static IReadOnlyList<EngineeringDiagnostic> SortDiagnostics(IEnumerable<EngineeringDiagnostic> diagnostics) =>
        diagnostics
            .OrderByDescending(d => d.Severity)
            .ThenBy(d => d.Code, StringComparer.Ordinal)
            .ThenBy(d => d.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Message, StringComparer.Ordinal)
            .ToArray();
}
