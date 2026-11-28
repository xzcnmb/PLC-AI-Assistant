# Third-party notices

This file records the direct dependencies and referenced projects currently used by PLC-MCP. Each dependency's license must be retained when distributing binaries or source. Transitive dependency notices should be generated from the locked restore graph before a release.

## Direct runtime dependency

### JsonSchema.Net 8.0.5

- Package: `JsonSchema.Net` 8.0.5
- Project: <https://github.com/json-everything/json-everything>
- License: MIT (the 8.0.5 NuGet nuspec declares `license type="expression">MIT</license`).
- Usage here: Draft 2020-12 validation of PLC engineering project, Ladder IR, and requirement-analysis proposal JSON.
- Transitive `net8.0` dependencies: `JsonPointer.Net` 6.0.1 (MIT), `Json.More.Net` 2.2.0 (MIT), and `Humanizer.Core` 2.14.1 (MIT); retain their upstream license/copyright notices when distributing.
- Version 9.7.0 was not selected: its package includes an Open Source Maintenance Fee Agreement for binary releases. Version 8.0.5 is pinned to retain the clearly declared MIT package license.

### S7netplus 0.20.0

- Package: `S7netplus` 0.20.0
- Project: <https://github.com/killnine/s7netplus>
- Repository metadata in the restored package identifies the project as a continuation of the S7.Net library and the repository is MIT licensed.
- License text: <https://github.com/S7NetPlus/s7netplus/blob/main/License.txt>
- Usage here: S7comm session/read adapter and isolated parameter-only Write Var code exercised against localhost fixtures. The physical `IPlcProtocolAdapter` and MCP configuration still do not expose physical writes; production use needs an independent approval/lease/readback path and device qualification.

## PLCopen TC6 XML v2.01 XSD (optional local build input)

- Publisher: PLCopen; namespace `http://www.plcopen.org/xml/tc6_0201`.
- Official source: <https://www.plcopen.org/downloads/>, “PLCopen XML version 2.01 xsd file”. The exact archive URL, hashes, lengths and legal-source observations are recorded in `src/PlcMcp.Engineering/Plcopen/Schemas/provenance.json`.
- The unmodified XSD is downloaded locally by `scripts/Initialize-PlcopenTc6Schema.ps1` and is ignored by Git. It is not distributed as repository source. The Engineering build embeds it only when locally present.
- Redistribution clearance is **not confirmed**. The official archive has no standalone license; the v2.01 specification states Copyright 2003–2009 PLCopen, all rights reserved. Project membership or another applicable grant has not been established. Do not label it MIT, GPL, public domain or unrestricted open source.
- Obtain applicable redistribution rights before publishing the schema **or a binary embedding it**. CI initializes the schema for build/test and uploads no such binary artifact. Local initialization does not grant redistribution permission.
- Setup and offline verification: [docs/plcopen-schema-setup.md](docs/plcopen-schema-setup.md).

## Reference projects and protocol specifications

These are research references, not copied source in this repository. Before copying code, pin a commit and import its license notice.

- `plctap`: <https://github.com/ymxc152/plctap>. LICENSE checked on 2026-09-23: MIT License, Copyright (c) 2026 plctap contributors. Used as an architectural reference for deterministic codecs, protocol adapters, target locks, diagnostics, and gated tools.
- S7NetPlus upstream: <https://github.com/S7NetPlus/s7netplus>. Used for API and S7comm reference; direct runtime package is listed above.
- OPC UA for PLCopen: <https://opcfoundation.cn/guifan/60_44>. Specification/reference material only.
- IronPLC: <https://github.com/ironplc/ironplc>. Compiler/MCP architecture reference only.
- Beremiz: <https://github.com/beremiz/beremiz>. IEC 61131-3/open tooling reference only.
- OpenPLC: <https://github.com/thiagoralves/OpenPLC_v3>. Soft PLC/testbed reference only.
- Mitsubishi GX Works3 bridge: <https://github.com/coder007rahul/gxworks3-mcp-bridge>. UI automation safety/versioning reference only; not a dependency.

## Optional local SMART engineering bridge

- The optional `SiemensSmartBridge` invokes a separately installed `smart200_mcp` Python package and STEP 7-MicroWIN SMART from a protected project workcopy. The Python package and native Siemens engine/injector binaries are **not** included in this repository or release output.
- Users must install and license the Siemens software and separately review the installed package's own license and security posture before enabling `--smart-project-root`.
- The bridge does not call PLC download, RUN/STOP or force operations. Its MicroWIN process may need an interactive Windows desktop even though it does not attach to an existing user window.

## Vendor software and documentation

Siemens TIA Portal/Openness, Siemens Micro/WIN SMART, Omron Sysmac Studio/CX tools, Mitsubishi GX Works/MX Component, Inovance AutoShop/InoProShop, CODESYS and any OPC UA/CIP/fieldbus device packages are external commercial software. Their licenses, SDK terms, profile versions and runtime authorizations are not granted by this repository. A production worker must run only when the customer has installed and licensed the relevant software.

## Release checklist

Before publishing a binary or source release:

1. Run `dotnet list PlcMcp.slnx package --include-transitive` and archive the restore graph.
2. Include the exact license files for direct and transitive dependencies.
3. Keep this notice and upstream copyright text in source/binary distribution packages.
4. Re-run the protocol and MCP tests in an isolated network; no test should target a production IP.
