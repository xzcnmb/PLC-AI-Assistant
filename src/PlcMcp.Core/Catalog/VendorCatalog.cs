using PlcMcp.Contracts.Models;

namespace PlcMcp.Core.Catalog;

public static class VendorCatalog
{
    public static IReadOnlyList<ProtocolDescriptor> Protocols { get; } =
    [
        new("s7comm", PlcVendor.Siemens, 102, "DB/M/I/Q byte and bit addresses", true, false,
            "Read-only S7comm; TIA Openness applies to supported TIA families, Micro/WIN SMART is separate. No engineering worker is installed."),
        new("fins", PlcVendor.Omron, 9600, "CIO/W/H/A/DM word addresses", true, false,
            "Runtime FINS profile for CP/CJ/CS families; NJ/NX may use CIP or OPC UA."),
        new("slmp", PlcVendor.Mitsubishi, 5000, "MC device addresses such as D/M/X/Y", true, false,
            "Runtime MC Protocol/SLMP profile; GX Works engineering bridge is experimental."),
        new("modbus-tcp", PlcVendor.Generic, 502, "0-based coils and holding registers", true, false,
            "Vendor-neutral Modbus TCP runtime profile; physical configurations remain read-only."),
        new("inovance-h-easy", PlcVendor.Inovance, 502, "H5U/H3U soft elements X/Y/M/S/T/C, D/R, DD via an explicit Modbus mapping table", true, false,
            "Runtime read profile for Inovance H5U/H3U over Modbus TCP (adapter 'inovance-modbus-tcp'); soft-element to Modbus mapping is an explicit per-model table, not verified on hardware; Experimental: loopback fixtures pass, hardware qualification pending; read-only."),
        new("kv-comm-tcp", PlcVendor.Keyence, 8500, "DM word addresses (D100)", true, false,
            "Runtime read profile for KEYENCE KV series over ACL/TCP (adapter keyence-acl-tcp); frame format reverse-engineered from KV STUDIO 12G 12.42.0.0 binaries (10-byte BE header + ACL body, checksum -(sum)&0xFFFF); loopback fixtures pass, hardware qualification pending; read-only."),
        new("kv-hostlink-tcp", PlcVendor.Keyence, 8501, "DM word addresses (DM100)", true, false,
            "Runtime read profile for KEYENCE KV series over HostLink ASCII; WR is not exposed through the physical runtime write interface."),
        new("opcua", PlcVendor.Generic, 4840, "OPC UA NodeId", true, false,
            "Read-only OPC UA client; endpoint security and NodeId mapping are configured per target."),
        new("ethernet-ip", PlcVendor.Rockwell, 44818, "CIP symbolic tag addresses", false, false,
            "Planned Rockwell EtherNet/IP adapter; no CIP client is installed."),
        new("ads", PlcVendor.Beckhoff, 48898, "ADS symbolic variable names", false, false,
            "Planned Beckhoff ADS adapter; no ADS client is installed."),
        new("mewtocol-tcp", PlcVendor.Panasonic, 9094, "MEWTOCOL-COM device addresses", false, false,
            "Planned Panasonic MEWTOCOL TCP adapter; no client is installed."),
        new("simulation", PlcVendor.Generic, 0, "semantic tag names", true, true,
            "In-memory simulator for tests and offline development only.")
    ];

    public static IReadOnlyList<TargetProfile> CreateDefaultTargets() =>
    [
        CreateSiemensSimulation(),
        CreateOmronSimulation(),
        CreateMitsubishiSimulation(),
        CreateInovanceSimulation(),
        CreateKeyenceSimulation()
    ];

    private static TargetProfile CreateSiemensSimulation() => new(
        "sim-siemens", PlcVendor.Siemens, "S7-200 SMART", "simulation", null,
        new("127.0.0.1", 0, TransportKind.Simulation, 0, 1),
        [TransportKind.Simulation], null,
        SimulationCapabilities("S7-200 SMART simulation"), "default", true);

    private static TargetProfile CreateOmronSimulation() => new(
        "sim-omron", PlcVendor.Omron, "CJ/NJ", "simulation", null,
        new("127.0.0.1", 0, TransportKind.Simulation, Unit: 0),
        [TransportKind.Simulation], null,
        SimulationCapabilities("Omron runtime simulation"), "default", true);

    private static TargetProfile CreateMitsubishiSimulation() => new(
        "sim-mitsubishi", PlcVendor.Mitsubishi, "iQ-F/iQ-R", "simulation", null,
        new("127.0.0.1", 0, TransportKind.Simulation),
        [TransportKind.Simulation], null,
        SimulationCapabilities("Mitsubishi runtime simulation"), "default", true);

    private static TargetProfile CreateInovanceSimulation() => new(
        "sim-inovance", PlcVendor.Inovance, "H5U/AM", "simulation", null,
        new("127.0.0.1", 0, TransportKind.Simulation),
        [TransportKind.Simulation], null,
        SimulationCapabilities("Inovance runtime simulation"), "default", true);

    private static TargetProfile CreateKeyenceSimulation() => new(
        "sim-keyence", PlcVendor.Keyence, "KV-8000", "simulation", null,
        new("127.0.0.1", 0, TransportKind.Simulation),
        [TransportKind.Simulation], null,
        SimulationCapabilities("Keyence KV-8000 runtime simulation"), "default", true);

    private static CapabilitySet SimulationCapabilities(string note) => new(
    [
        new("read_tags", CapabilityStatus.Supported, note),
        new("write_tags", CapabilityStatus.Supported, "Simulator only; production adapters remain read-only in MVP."),
        new("browse_symbols", CapabilityStatus.Supported, "Manifest-backed symbols."),
        new("diagnostics", CapabilityStatus.Supported, "Connection and simulator diagnostics."),
        new("parse_program", CapabilityStatus.Unsupported, "Planned after program IR is defined."),
        new("edit_program", CapabilityStatus.Unsupported, "Requires vendor engineering backend."),
        new("compile", CapabilityStatus.Unsupported, "Requires vendor compiler or IEC toolchain."),
        new("download", CapabilityStatus.Unsupported, "Disabled in MVP."),
        new("set_run_mode", CapabilityStatus.Unsupported, "Disabled in MVP."),
        new("force_io", CapabilityStatus.Unsupported, "Disabled in MVP."),
        new("subscribe", CapabilityStatus.Unsupported, "Planned monitoring channel.")
    ]);
}
