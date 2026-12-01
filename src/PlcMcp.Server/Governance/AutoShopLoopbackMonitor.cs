using System.Net.Sockets;
using System.Text.RegularExpressions;
using PlcMcp.Adapters.Protocols;
using PlcMcp.Contracts.Models;

namespace PlcMcp.Server.Governance;

/// <summary>
/// Explicit read-only alternative to the vendor call-receipt path. Reuses the existing
/// Inovance adapter; does not claim that the injected DLL delivered these values.
/// </summary>
internal static class AutoShopLoopbackMonitor
{
    internal static async Task<IReadOnlyList<TagValue>> ReadAsync(
        string addresses, int port, CancellationToken cancellationToken)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentException("Loopback Modbus port must be 1..65535.");
        IReadOnlyList<TagDefinition> tags = BuildTags(addresses);
        var target = new TargetProfile(
            "autoshop-loopback-monitor", PlcVendor.Inovance, "H5U", "H5U", null,
            new EndpointProfile("127.0.0.1", port, TransportKind.ModbusTcp, Unit: 1, TimeoutMs: 3000),
            [TransportKind.ModbusTcp], null, new CapabilitySet([]), "local-loopback", IsSimulation: false);
        // ReadAsync validates mapping and Modbus transaction/function/length and applies
        // a total batch deadline. It never routes to a write method or memory simulator.
        try
        {
            return await new InovanceModbusTcpAdapter().ReadAsync(target, tags, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or TimeoutException)
        {
            // A failed or malformed protocol exchange must not manufacture Good values.
            // Caller cancellation still propagates, and the adapter disposes its connection.
            DateTimeOffset timestamp = DateTimeOffset.UtcNow;
            return tags.Select(tag => new TagValue(tag.Name, null, tag.DataType, tag.Unit,
                QualityCode.Bad, timestamp, tag.NativeAddress, ex.Message)).ToArray();
        }
    }

    private static IReadOnlyList<TagDefinition> BuildTags(string addresses)
    {
        if (string.IsNullOrWhiteSpace(addresses) || addresses.Length > 1024)
            throw new ArgumentException("addresses must contain 1..32 comma-separated addresses (at most 1024 characters).");
        string[] items = addresses.Split(',', StringSplitOptions.TrimEntries);
        if (items.Length is < 1 or > 32 || items.Any(string.IsNullOrEmpty))
            throw new ArgumentException("addresses must contain 1..32 non-empty addresses.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<TagDefinition>();
        foreach (string item in items)
        {
            string name = item.ToUpperInvariant();
            if (!names.Add(name)) throw new ArgumentException($"Duplicate address '{item}'.");
            var match = Regex.Match(name, @"^(D|R|X|Y|M|S|T|C|HR|IR|DI)[0-9]+$", RegexOptions.CultureInvariant);
            if (!match.Success)
                throw new ArgumentException($"Unsupported monitor address '{item}'. This source reads Bool bits or UInt16 words only; use typed plc_read_tags for multi-word values.");
            string device = match.Groups[1].Value;
            bool bit = device is "X" or "Y" or "M" or "S" or "T" or "C" or "DI";
            var tag = new TagDefinition(name, name, bit ? PlcDataType.Bool : PlcDataType.UInt16, CanWrite: false);
            // Validate the complete request before any network I/O. H5U mapping is the
            // existing experimental table, not a newly inferred hardware address map.
            InovanceSoftAddress.Map("H5U", tag);
            result.Add(tag);
        }
        return result;
    }
}
