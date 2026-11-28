# PLCopen TC6 schema setup

Before the first build, run this from the repository root in PowerShell:

```powershell
./scripts/Initialize-PlcopenTc6Schema.ps1
dotnet build PlcMcp.slnx -c Release
```

The initializer downloads the official PLCopen TC6 v2.01 archive over HTTPS, checks its exact length and SHA-256 against the adjacent `Schemas/provenance.json` and pinned script constants, extracts only `tc6_xml_v201.xsd`, then independently verifies its length and SHA-256. Download and extraction are bounded, with a 60-second download deadline. Publisher redirects are restricted to PLCopen HTTPS hosts. The script accepts an already matching local file without network access; it refuses an existing mismatched file without overwriting it. Publication uses a same-directory move without overwrite. Temporary download files are removed on success and failure. CI runs the same initializer before building.

The schema is stored locally at `src/PlcMcp.Engineering/Plcopen/Schemas/tc6_xml_v201.xsd` and ignored by Git. Build embeds that local file for offline runtime validation. A build without the file remains usable for other features, but PLCopen export fails closed with `E_PLCOPEN_SCHEMA_MISSING`; tests expecting successful PLCopen export must initialize the schema before building. Running the initializer after building requires a rebuild to embed it. Neither build nor runtime downloads a schema implicitly.

The pinned official archive is 7,431 bytes with SHA-256 `2e412f478a21fdedaf758cb7da19e333bcbf95e30b56ee24293f09dc32244b99`. Its original XSD is 85,975 bytes with SHA-256 `591b92ba65018a77c32ab9e606abf27bd810cb1f7761d972a85689531c51e20f`. The original archive and source observations are recorded in [provenance.json](../src/PlcMcp.Engineering/Plcopen/Schemas/provenance.json).

The XSD is PLCopen copyrighted material. This repository does not establish permission to redistribute it and does not include it in Git. Downloading it locally does not grant redistribution rights. Establish applicable permission before publishing the schema or binaries embedding it. See [third-party notices](../THIRD-PARTY-NOTICES.md) and [exporter scope](plcopen-ld-export.md). CI builds and tests only; it does not upload binaries containing the schema.

For an offline build machine, obtain the unchanged XSD through an authorized source, place it at the exact local path, and run the initializer to verify it before building. The initializer has an optional `-RepositoryRoot` parameter for controlled build trees. It never changes the recorded provenance or accepts another schema version automatically. A publisher update requires explicit review of provenance, both pinned hashes and lengths, the exporter, and regression tests.
