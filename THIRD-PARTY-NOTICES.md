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

## InoVance offline engineering reuse (INV-REUSE-20261130)

This section records the two community projects whose offline engineering behaviour is reused by
`tools/InovanceAutoShop/**` and `tools/InoProShopReuse/**`. Both are MIT; their licence texts are
retained verbatim inside this repository. Nothing here is a dependency of the released binaries and
no upstream binary, MCP server or vendor DLL is redistributed.

### 1. `JonathanChan-geek/autoshop-mcp` — imported source (AutoShop/H3U)

- Repository: <https://github.com/JonathanChan-geek/autoshop-mcp>
- Pinned revision: `3b511a9be8b7b814223d96f1a84feb73181977a4` (project version 0.4.0)
- Licence: MIT — `Copyright (c) 2026 JonathanChan-geek`
- Local licence text: `tools/InovanceAutoShop/LICENSE`
- Local provenance + per-file manifest: `tools/InovanceAutoShop/UPSTREAM.md`
- Imported files: 21 files under `tools/InovanceAutoShop/upstream/**` (`pyproject.toml` and
  `src/autoshop_mcp/**`, including `native/profile.json`, `native/host.cpp`, `native/build.cmd`).
  Verified byte-for-byte against the manifest: 21/21 files match on size and SHA-256.
- Modifications: **none** to the imported files. `tools/InovanceAutoShop/autoshop_worker.py` is
  original code added by this project; it imports the pinned package by absolute path and exposes a
  reduced operation whitelist only (`serve`, native probe and arbitrary code are not reachable).
- Not imported: upstream `tests/`, `docs/`, `examples/`, `.github/`, project metadata, and any
  compiled `.exe`/`.dll`.
- Vendor software: the AutoShop native backend calls the customer's own installed AutoShop x86 DLLs.
  Those DLLs are **not** covered by the upstream MIT licence, are not redistributed here, and remain
  subject to the vendor's terms. The fingerprint gate compares the pinned profile
  (`h3u-4.10.2.4-local-1`, `tools/InovanceAutoShop/upstream/src/autoshop_mcp/native/profile.json`,
  SHA-256 `156ccb3094b2fa59f148a8af54b2eaa5a9dab3e32e6893c9c29b10a19318d7f0`) against the local
  installation and fails closed when it does not match.

### 2. `x2124824695-stack/inoproshop-mcp` — behavioural reuse (InoProShop)

- Repository: <https://github.com/x2124824695-stack/inoproshop-mcp>
  (public title "InoProShop MCP Improved 1.1"; `package.json` version `1.1.2`)
- Pinned revision: `78a8f0caaabd63c4a73e3820f7c9006bffb61b8b`
- Licence: MIT — `Copyright (c) 2025` (the upstream licence text carries the year only)
- Local licence text: `tools/InoProShopReuse/LICENSE`
- Local notice (verbatim upstream `NOTICE.md` plus the reused-behaviour table):
  `tools/InoProShopReuse/NOTICE.md`
- Upstream derivation chain that must be preserved: the upstream work states it derives from a
  source package supplied as `inoproshop-mcp` (package metadata `codesys-mcp-persistent` 0.6.3,
  author `luke-harriman`, repository `luke-harriman/Codesys-MCP`) and reviewed behaviour from
  `LIMIT-LMT/InoProShop_LIMIT_MCP`. That notice is retained verbatim; the MIT condition requires it
  to stay in any redistribution.
- Modifications: `tools/InoProShopReuse/offline_driver.py` is a **reimplementation**, not a copy.
  No upstream file is reproduced verbatim; no upstream test, fixture, bundle or build output is
  included. The reused behaviours (object-path traversal, hash-gated POU write with readback and
  rollback, compile diagnostics collection, archive export probing, atomic result publication,
  "timeout is not cancellation, never replay") are itemised in `tools/InoProShopReuse/NOTICE.md`.
  Current driver SHA-256: `fcfbd821f74000a260f1ae18f1634b949da75a5be6d30b4c40a94aff59f581b0`
  (the configured `inoProShopDriverSha256` must equal the deployed file).
- Deliberately excluded upstream capabilities: all online/device tools, session attach/persistent
  watcher, arbitrary script submission, and any vendor software.

### 3. `LIMIT-LMT/InoProShop_LIMIT_MCP` — reviewed, not copied

- Repository: <https://github.com/LIMIT-LMT/InoProShop_LIMIT_MCP>
- Reviewed revision: `292bd557dbd39d89acbc6913a49967dcecf348ce`
- Licence: **no open-source licence** is published (the README "License" section names only
  `LIMINGTONG`). The repository exposes only a README and a `bundle.min.js`; no separate licence file
  or unobfuscated source was found.
- Therefore: **no file, code fragment or bundle from this repository is copied into this project.**
  Its behaviour is referenced only second-hand, as disclosed by the upstream notice above. This
  project makes no claim of endorsement, validation or compatibility with that repository.

### 4. Status of this reuse

Neither reuse has been validated against a real InoProShop/CODESYS ScriptEngine or a matching
AutoShop installation on this machine. On the development host the four pinned AutoShop DLL
fingerprints (`Global.dll`, `Converter.dll`, `Parser.dll`, `device/H3U.dll`) do **not** match the
installed AutoShop 4.12.0.2, and no InoProShop installation was confirmed, so every native operation
is expected to report `unsupported`. Upstream validation claims are not treated as reproduced here.
Names and trademarks (Inovance, AutoShop, InoProShop, CODESYS) belong to their respective owners.
