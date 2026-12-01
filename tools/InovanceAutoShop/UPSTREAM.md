# Upstream Provenance

## Repository

- **URL**: https://github.com/JonathanChan-geek/autoshop-mcp
- **Commit**: `3b511a9be8b7b814223d96f1a84feb73181977a4`
- **License**: MIT (Copyright (c) 2026 JonathanChan-geek)
- **Version**: 0.4.0

## Import Policy

- Source-only import for offline project tools via constrained CLI wrapper.
- No prebuilt binaries (exe/dll) are included.
- No vendor DLLs are distributed; fingerprint gate is preserved.
- No MCP SDK dependency is imported at runtime.
- `native_compile_probe` operation is NOT exposed by the wrapper.
- `serve` mode is NOT exposed by the wrapper.

## File Manifest (SHA256, lowercase hex)

All files are under `upstream/` relative to this directory.

| Relative Path | Size | SHA256 |
|---|---|---|
| pyproject.toml | 809 | 36e5dd5e313d3b3b0dd84a3f19aa3b41d59f8007255e87463deef1b351a6c448 |
| src/autoshop_mcp/__init__.py | 121 | 69c84ef4b9eeddd353c79831bbd3aca689cd6cc42246cae0c7a1f3b49ab6b614 |
| src/autoshop_mcp/__main__.py | 1025 | 9f9f4f59c8bf9ba0e38efc46db227f4c7a76a5b367a34a074ae6f1c29f55e617 |
| src/autoshop_mcp/analysis.py | 11035 | dbe91b1886df5bdd390265a71c744c525cd11fc543b8c78ccc2a73dba1da2aef |
| src/autoshop_mcp/compiler.py | 22822 | e2ee114a4ff1d0b8e17e14cde25d4686ca66d897f2e9c50e7a87775b51bf5434 |
| src/autoshop_mcp/core.py | 40978 | cb8850245c966ba9ed073db480619343675929ac48bec57bc85eb4188e4474bd |
| src/autoshop_mcp/errors.py | 1662 | 67cc6a46e340f596200ffc9fdfb30350b24a7a904ec8bf46a738222844b55986 |
| src/autoshop_mcp/extensions.py | 4635 | d63d04f2bbb7597baa2a28b56673ec03e772d80c7ee85a8e21b70694c494f1a7 |
| src/autoshop_mcp/hcp.py | 8016 | ee531ce6ddfc5bff2c17be957b13001f1dfc597964d3c596aa93576188930358 |
| src/autoshop_mcp/il.py | 7211 | 0b58347a1e4df9c1cabcf630ea5fd86e5e3660f1e16e2d8744cb771113eeacfb |
| src/autoshop_mcp/probe.py | 10083 | e646b485e20d2bfbebf1d0afe89dc8483cf617c13a1ceae81c387dac971a9aa3 |
| src/autoshop_mcp/project.py | 24185 | 8cf58f759be805179cfd623ed6f75e61a6fe01b35c6e21fc289a7b25573cc855 |
| src/autoshop_mcp/server.py | 1921 | 6a58ebe6bbe0de59cb3dd1cee86dc229d0a38815f265182de9a38c94b146e2ee |
| src/autoshop_mcp/symbols.py | 10726 | 9609d6eb8b3e80bcb004ba79a1b2add13a32ad568236c9670dc5e1d699c07651 |
| src/autoshop_mcp/workflows.py | 10664 | e4f66cb0faba44adb5ac4faeae8a174408471dfaf29ae5083ea5c4d465a5ceb5 |
| src/autoshop_mcp/native/autoshop-native.manifest | 1104 | 17a74bb05badc90b17ef3825a10c71f1bd6cf4c22653e9a5875f27ec36fd141a |
| src/autoshop_mcp/native/build.cmd | 665 | 54fd297a495194d605ad8109d6e4ab35e52d47edc80694b269af8311ab47a162 |
| src/autoshop_mcp/native/host.cpp | 12614 | c67393cd4a4f857d574ce155e52cb860e3730307b4da0b276161c36ac98b65de |
| src/autoshop_mcp/native/profile.h | 505 | 51f2eff273a5dbb11bfff00fc74ea8b9116236be63afcf7993bb4d5026e5f4b1 |
| src/autoshop_mcp/native/profile.json | 492 | 156ccb3094b2fa59f148a8af54b2eaa5a9dab3e32e6893c9c29b10a19318d7f0 |
| src/autoshop_mcp/native/symbols.h | 3532 | b4afb68ab1f5403ea7990ed2417e1a19199c480414fa13dd313452bd2b5b7877 |

## Verification

The upstream archive was obtained by a prior session (network unavailable during this task)
and extracted to `scratch/autoshop-pinned/autoshop-mcp-3b511a9be8b7b814223d96f1a84feb73181977a4/`.
Directory name matches the commit SHA. Files were verified against this extraction; no modifications
were made to upstream source.

## Non-Imported Items

The following upstream files are intentionally excluded:
- `tests/` — upstream test files (we write independent tests in `tests/` here)
- `docs/` — upstream documentation (available at GitHub)
- `examples/` — upstream example configs
- `.github/` — CI workflows
- `.gitignore`, `AGENTS.md`, `CHANGELOG.md`, `CONTRIBUTING.md`, `README.md` — project metadata
- No compiled binaries (`.exe`, `.dll`) are present or distributed.
