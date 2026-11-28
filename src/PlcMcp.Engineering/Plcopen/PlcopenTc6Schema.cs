using System.Reflection;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Schema;
using PlcMcp.Engineering.Domain;

namespace PlcMcp.Engineering.Plcopen;

/// <summary>Offline validation against the unchanged, SHA-pinned official PLCopen v2.01 XSD.</summary>
public static class PlcopenTc6Schema
{
    public const string Namespace = "http://www.plcopen.org/xml/tc6_0201";
    public const string ResourceName = "PlcMcp.Engineering.Plcopen.Schemas.tc6_xml_v201.xsd";
    public const string SchemaSha256 = "591b92ba65018a77c32ab9e606abf27bd810cb1f7761d972a85689531c51e20f";
    private static readonly Lazy<SchemaState> State = new(Load);

    /// <summary>
    /// Validates syntax and XSD structure only. This does not prove valid LD topology or IEC
    /// semantics; use <see cref="PlcopenLdExporter"/> for checked IR conversion. No external
    /// DTD, entity, schema location, include, import, file or network resolution is permitted.
    /// </summary>
    public static IReadOnlyList<EngineeringDiagnostic> Validate(string? xml)
    {
        if (xml is null || xml.Length == 0)
            return new[] { new EngineeringDiagnostic("E_PLCOPEN_REQUIRED", "XML is required.", "xml") };
        if (xml.Length > PlcopenLdExportLimits.MaxXmlLength)
            return new[] { new EngineeringDiagnostic("E_PLCOPEN_LIMIT", "XML exceeds the offline validation limit.", "xml") };
        var state = State.Value;
        if (state.Error is not null) return new[] { state.Error };
        var diagnostics = new List<EngineeringDiagnostic>();
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = PlcopenLdExportLimits.MaxXmlLength,
            ValidationType = ValidationType.Schema,
            Schemas = state.Schemas!,
            // In particular, ProcessSchemaLocation and ProcessInlineSchema stay disabled.
            ValidationFlags = XmlSchemaValidationFlags.None
        };
        settings.ValidationEventHandler += (_, e) =>
        {
            if (diagnostics.Count < PlcopenLdExportLimits.MaxDiagnostics)
                diagnostics.Add(new("E_PLCOPEN_XSD", e.Message, $"xml[{e.Exception?.LineNumber ?? 0}:{e.Exception?.LinePosition ?? 0}]"));
        };
        try
        {
            using var source = new StringReader(xml);
            using var reader = XmlReader.Create(source, settings);
            while (reader.Read())
            {
                // XmlReader reports an entirely unknown namespace only as a warning. Do not
                // let that turn an arbitrary well-formed document into a validated project.
                if (reader.NodeType == XmlNodeType.Element && reader.Depth == 0
                    && (reader.LocalName != "project" || reader.NamespaceURI != Namespace))
                {
                    if (diagnostics.Count < PlcopenLdExportLimits.MaxDiagnostics)
                        diagnostics.Add(new("E_PLCOPEN_XSD", "Expected the PLCopen TC6 v2.01 project root and namespace.", "xml"));
                }
                if (reader.Depth > 128)
                {
                    if (diagnostics.Count < PlcopenLdExportLimits.MaxDiagnostics)
                        diagnostics.Add(new("E_PLCOPEN_LIMIT", "XML nesting exceeds the offline validation limit of 128.", "xml"));
                    break;
                }
            }
        }
        catch (XmlException e)
        {
            if (diagnostics.Count < PlcopenLdExportLimits.MaxDiagnostics)
                diagnostics.Add(new("E_PLCOPEN_XML", e.Message, $"xml[{e.LineNumber}:{e.LinePosition}]"));
        }
        catch (XmlSchemaException e)
        {
            if (diagnostics.Count < PlcopenLdExportLimits.MaxDiagnostics)
                diagnostics.Add(new("E_PLCOPEN_XSD", e.Message, "xml"));
        }
        return diagnostics.ToArray();
    }

    private static SchemaState Load()
    {
        using var source = typeof(PlcopenTc6Schema).GetTypeInfo().Assembly.GetManifestResourceStream(ResourceName);
        if (source is null)
            return new(null, new("E_PLCOPEN_SCHEMA_MISSING", $"Embed the official XSD as '{ResourceName}'; export is blocked without it.", "schema"));
        try
        {
            using var bytes = new MemoryStream();
            // Exactly one authoritative resource is accepted, not a caller-supplied replacement schema.
            var buffer = new byte[4096];
            int count;
            while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                bytes.Write(buffer, 0, count);
                if (bytes.Length > 100000) return IntegrityFailure();
            }
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes.ToArray())), SchemaSha256, StringComparison.OrdinalIgnoreCase))
                return IntegrityFailure();
            bytes.Position = 0;
            using var reader = XmlReader.Create(bytes, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 100000
            });
            var schemas = new XmlSchemaSet { XmlResolver = null };
            schemas.Add(Namespace, reader);
            schemas.Compile();
            return new(schemas, null);
        }
        catch (Exception e) when (e is XmlException or XmlSchemaException or IOException)
        {
            return new(null, new("E_PLCOPEN_SCHEMA_INVALID", "The embedded official schema could not be compiled offline: " + e.Message, "schema"));
        }
    }

    private static SchemaState IntegrityFailure() => new(null, new("E_PLCOPEN_SCHEMA_INTEGRITY", "The schema does not match the verified official v2.01 SHA-256; export is blocked.", "schema"));
    private sealed record SchemaState(XmlSchemaSet? Schemas, EngineeringDiagnostic? Error);
}
