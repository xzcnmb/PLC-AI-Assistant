using System.Globalization;
using System.Net.Sockets;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using PlcMcp.Contracts.Models;

namespace PlcMcp.Adapters.Protocols;

/// <summary>
/// Read-only OPC UA client for PLCs that expose a configured OPC UA endpoint.
/// Sessions are anonymous and every batch opens its own session, matching the other
/// physical adapters (no shared connection pool, no consistent-snapshot promise).
/// Trust model: server certificates must already be present in the local trusted store.
/// Certificates are never accepted automatically, so an unknown server certificate fails
/// the read with OPCUA_CERTIFICATE_UNTRUSTED rather than silently downgrading security.
/// The PKI root defaults to %LOCALAPPDATA%\PlcMcp\opcua-pki and can be redirected with
/// PLCMCP_OPCUA_PKI_ROOT for offline or service-account deployments.
/// </summary>
public sealed class OpcUaReadAdapter : IPlcProtocolAdapter
{
    public const int MaxBatchSize = 128;
    public const int DefaultPort = 4840;
    public const string PkiRootVariable = "PLCMCP_OPCUA_PKI_ROOT";

    // Bounded browse budgets. A browse never expands past MaxBrowseDepth levels or
    // MaxBrowseMaxNodes rows, so a hostile or huge address space cannot exhaust the server.
    public const int DefaultBrowseDepth = 1;
    public const int MaxBrowseDepth = 4;
    public const int DefaultBrowseMaxNodes = 100;
    public const int MaxBrowseMaxNodes = 500;

    private const string SessionName = "PlcMcpReadOnly";
    private static readonly SemaphoreSlim CertificateGate = new(1, 1);

    public string AdapterId => "opcua-readonly";
    public PlcVendor Vendor => PlcVendor.Generic;
    public IReadOnlyList<TransportKind> Transports => [TransportKind.OpcUa];
    public IReadOnlyList<CapabilityDescriptor> Capabilities { get; } =
    [
        new("read_tags", CapabilityStatus.Experimental, "OPC UA Value reads with configured NodeIds; endpoint security and hardware qualification are per target."),
        new("browse_symbols", CapabilityStatus.Supported, "Manifest-only: lists the tags configured in the profile; it does not browse the server address space."),
        new("browse_address_space", CapabilityStatus.Experimental, "Bounded read-only address-space browse (default ObjectsFolder i=85, depth<=4, nodes<=500). Loopback evidence only; hardware unverified."),
        new("diagnostics", CapabilityStatus.Experimental, "OPC UA session handshake; does not report PLC RUN/STOP."),
        new("write_tags", CapabilityStatus.Unsupported, "This adapter is read-only."),
        new("compile", CapabilityStatus.Unsupported, "Vendor engineering worker is not installed."),
        new("download", CapabilityStatus.Unsupported, "Vendor engineering worker is not installed.")
    ];

    /// <summary>
    /// One node discovered by a bounded browse. <see cref="NodeId"/> and <see cref="Parent"/> are
    /// canonical OPC UA NodeId strings (always "ns=&lt;index&gt;;&lt;id&gt;", round-trippable by
    /// <see cref="ParseNodeId"/>), so they can be pasted straight into a profile tag's
    /// nativeAddress. <see cref="BrowseName"/> is the browse name text and
    /// <see cref="BrowseNameNamespaceIndex"/> its namespace index, kept as separate scalars because
    /// a QualifiedName does not JSON-serialize cleanly for MCP clients. <see cref="Depth"/> is
    /// 1-based from the browse root, <see cref="DataType"/> is the type name for a Variable (null
    /// for folders), and <see cref="Truncated"/> is set when this node's children were cut by the
    /// node budget.
    /// </summary>
    public sealed record BrowseNode(
        string NodeId,
        string Parent,
        string BrowseName,
        int BrowseNameNamespaceIndex,
        string DisplayName,
        NodeClass NodeClass,
        int Depth,
        string? DataType,
        bool Truncated);

    /// <summary>
    /// Result of a bounded browse. <see cref="Truncated"/> is true when the node budget (or a
    /// server continuation point) stopped the walk before the requested depth was exhausted.
    /// </summary>
    public sealed record BrowseResult(IReadOnlyList<BrowseNode> Nodes, bool Truncated);

    /// <summary>
    /// Builds the absolute opc.tcp URI for a target. An explicit endpointUrl keeps its path,
    /// which is required by gateways that host a server under a suffix such as /UA/Server.
    /// </summary>
    public static Uri ResolveEndpointUrl(EndpointProfile endpoint)
    {
        if (endpoint is null)
            throw new ArgumentException("An OPC UA endpoint profile is required.");
        string value = string.IsNullOrWhiteSpace(endpoint.EndpointUrl)
            ? $"opc.tcp://{endpoint.Host}:{endpoint.Port}"
            : endpoint.EndpointUrl.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, "opc.tcp", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) || uri.UserInfo.Length != 0 ||
            uri.Fragment.Length != 0 || uri.Query.Length != 0)
        {
            throw new ArgumentException("OPC UA endpointUrl must be an absolute opc.tcp URI without embedded credentials, query or fragment.");
        }

        int port = uri.IsDefaultPort || uri.Port <= 0
            ? endpoint.Port is > 0 and <= 65535 ? endpoint.Port : DefaultPort
            : uri.Port;
        if (port is < 1 or > 65535 || endpoint.Port is < 1 or > 65535)
            throw new ArgumentException($"OPC UA endpoint '{value}' has an invalid port.");

        // Rebuild so a port-less endpointUrl still carries the profile port. Userinfo, query and
        // fragment were already rejected above, so only the port needs normalizing.
        var builder = new UriBuilder(uri) { Port = port };
        return builder.Uri;
    }

    /// <summary>
    /// Validates a tag's NativeAddress as an OPC UA NodeId before any socket is opened.
    /// </summary>
    public static NodeId ParseNodeId(TagDefinition tag)
    {
        if (string.IsNullOrWhiteSpace(tag.NativeAddress))
            throw new ArgumentException($"Tag '{tag.Name}' requires an OPC UA NodeId in NativeAddress.");
        if (!NodeId.TryParse(tag.NativeAddress, out var nodeId) || NodeId.IsNull(nodeId))
            throw new ArgumentException($"Tag '{tag.Name}' has an invalid OPC UA NodeId '{tag.NativeAddress}'.");
        return nodeId;
    }

    public async Task<ProbeResult> ProbeAsync(TargetProfile target, CancellationToken cancellationToken = default)
    {
        ValidateTarget(target);
        ISession? session = null;
        try
        {
            session = await OpenSessionAsync(target.Endpoint, cancellationToken).ConfigureAwait(false);
            return new(target.Id, true, false, "OPCUA_SESSION_CONNECTED",
                "OPC UA session established. Controller run state is not inferred.", DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(target.Id, false, false, "TIMEOUT", "OPC UA session establishment timed out.", DateTimeOffset.UtcNow);
        }
        catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadTimeout)
        {
            return new(target.Id, false, false, "TIMEOUT", "OPC UA session establishment timed out.", DateTimeOffset.UtcNow);
        }
        catch (ServiceResultException ex) when (IsCertificateTrustFailure(ex.StatusCode))
        {
            return new(target.Id, false, false, "OPCUA_CERTIFICATE_UNTRUSTED",
                $"Server certificate is not trusted: {ex.Message}. Import it into the local trusted store ({ResolvePkiRoot()}).",
                DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is ServiceResultException or IOException or SocketException or InvalidOperationException)
        {
            return new(target.Id, false, false, "OPCUA_SESSION_FAILED", ex.Message, DateTimeOffset.UtcNow);
        }
        finally
        {
            await CloseAsync(session, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<TagValue>> ReadAsync(
        TargetProfile target,
        IReadOnlyList<TagDefinition> tags,
        CancellationToken cancellationToken = default)
    {
        ValidateTarget(target);
        if (tags is null || tags.Count is < 1 or > MaxBatchSize)
            throw new ArgumentException($"Read batches must contain 1 to {MaxBatchSize} tags.");
        foreach (var tag in tags)
        {
            if (!tag.CanRead)
                throw new InvalidOperationException($"Tag '{tag.Name}' is not readable.");
            _ = ParseNodeId(tag);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(target.Endpoint.TimeoutMs);
        var now = DateTimeOffset.UtcNow;
        ISession? session = null;
        try
        {
            session = await OpenSessionAsync(target.Endpoint, deadline.Token).ConfigureAwait(false);
            var nodes = new ReadValueIdCollection(tags.Select(tag => new ReadValueId
            {
                NodeId = ParseNodeId(tag),
                AttributeId = Attributes.Value
            }));
            var response = await session.ReadAsync(null, 0, TimestampsToReturn.Both, nodes, deadline.Token)
                .ConfigureAwait(false);
            if (response.Results is null || response.Results.Count != tags.Count)
                throw new InvalidDataException("OPC UA read returned a result count that does not match the request.");

            var values = new TagValue[tags.Count];
            for (int i = 0; i < tags.Count; i++)
                values[i] = MapValue(tags[i], response.Results[i], now);
            return values;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"OPC UA read timed out after {target.Endpoint.TimeoutMs} ms; the session was closed.");
        }
        catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadTimeout && !cancellationToken.IsCancellationRequested)
        {
            // The transport can hit its own quota before the linked deadline does; both are timeouts.
            throw new TimeoutException($"OPC UA read timed out after {target.Endpoint.TimeoutMs} ms; the session was closed.", ex);
        }
        catch (ServiceResultException ex) when (IsCertificateTrustFailure(ex.StatusCode))
        {
            throw new InvalidOperationException(
                $"OPC UA read refused: the server certificate is not trusted ({ex.Code}). Import it into {Path.Combine(ResolvePkiRoot(), "trusted")}.", ex);
        }
        finally
        {
            await CloseAsync(session, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Bounded, read-only OPC UA browse. Starting from <paramref name="startNode"/> (default
    /// ObjectsFolder, i=85) it walks forward hierarchical references at most <paramref name="depth"/>
    /// levels deep (hard cap <see cref="MaxBrowseDepth"/>) and returns at most
    /// <paramref name="maxNodes"/> rows (hard cap <see cref="MaxBrowseMaxNodes"/>). It reuses the
    /// same anonymous, certificate-rejecting session and timeout/cancel/close lifecycle as
    /// <see cref="ReadAsync"/> and never writes to the server.
    /// </summary>
    public async Task<BrowseResult> BrowseAsync(
        TargetProfile target,
        NodeId? startNode = null,
        int depth = DefaultBrowseDepth,
        int maxNodes = DefaultBrowseMaxNodes,
        CancellationToken cancellationToken = default)
    {
        ValidateTarget(target);
        if (depth is < 1 or > MaxBrowseDepth)
            throw new ArgumentException($"Browse depth must be between 1 and {MaxBrowseDepth}.");
        if (maxNodes is < 1 or > MaxBrowseMaxNodes)
            throw new ArgumentException($"Browse maxNodes must be between 1 and {MaxBrowseMaxNodes}.");

        NodeId root = startNode ?? NodeId.Null;
        if (NodeId.IsNull(root))
            root = ObjectIds.ObjectsFolder;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(target.Endpoint.TimeoutMs);

        ISession? session = null;
        try
        {
            session = await OpenSessionAsync(target.Endpoint, deadline.Token).ConfigureAwait(false);

            var nodes = new List<BrowseNode>();
            var seen = new HashSet<NodeId> { root };
            var queue = new Queue<(NodeId NodeId, int Depth)>();
            queue.Enqueue((root, 0));
            bool truncated = false;

            while (queue.Count > 0)
            {
                var (currentId, currentDepth) = queue.Dequeue();
                if (currentDepth >= depth)
                    continue;

                // Cap each Browse request to the remaining budget so the server cannot return far
                // more references than we will keep; a continuation point then flags truncation.
                int remaining = maxNodes - nodes.Count;
                if (remaining <= 0)
                {
                    // Budget is spent: this queued node (and every other expandable node still in the
                    // queue) cannot be expanded, so flag each owner row it is safe to flag and stop.
                    truncated = true;
                    MarkOwnerTruncated(nodes, currentDepth, currentId);
                    while (queue.Count > 0)
                    {
                        var (queuedId, queuedDepth) = queue.Dequeue();
                        if (queuedDepth < depth)
                            MarkOwnerTruncated(nodes, queuedDepth, queuedId);
                    }
                    break;
                }

                var step = await BrowseChildrenAsync(session, currentId, (uint)remaining, target.Endpoint.TimeoutMs, deadline.Token)
                    .ConfigureAwait(false);
                if (!step.Valid)
                {
                    // A bad status on the requested start node means it does not exist here.
                    if (currentDepth == 0)
                        throw new InvalidOperationException(
                            $"OPC UA browse failed for NodeId '{currentId}': {step.Error}.");
                    continue; // a child vanished between lookups; keep the rest of the walk.
                }

                // The owning row (if the current node is already in the result) is flagged when a
                // budget stop prevents enumerating all of its children.
                int ownerIndex = CurrentOwnerIndex(nodes, currentDepth, currentId);
                foreach (var child in step.Children)
                {
                    if (!seen.Add(child.NodeId))
                        continue; // duplicate reference target; BFS already visited it.
                    if (nodes.Count >= maxNodes)
                    {
                        truncated = true;
                        if (ownerIndex >= 0)
                            nodes[ownerIndex] = nodes[ownerIndex] with { Truncated = true };
                        break;
                    }

                    nodes.Add(new BrowseNode(
                        FormatNodeId(child.NodeId), FormatNodeId(currentId),
                        child.BrowseName.Name ?? string.Empty, child.BrowseName.NamespaceIndex,
                        child.DisplayName, child.NodeClass, currentDepth + 1, child.DataType, false));

                    if (child.NodeClass is NodeClass.Object or NodeClass.View)
                        queue.Enqueue((child.NodeId, currentDepth + 1));
                }

                // A server continuation point means more references than the page we asked for; we
                // stop rather than follow it so the walk stays bounded, release the server-side
                // handle explicitly (independent bounded cleanup token), and flag truncation.
                if (step.ContinuationPoint is not null)
                {
                    await ReleaseContinuationPointAsync(session, step.ContinuationPoint, target.Endpoint.TimeoutMs)
                        .ConfigureAwait(false);
                    truncated = true;
                    if (ownerIndex >= 0)
                        nodes[ownerIndex] = nodes[ownerIndex] with { Truncated = true };
                }

                if (truncated)
                    break;
            }

            return new BrowseResult(nodes, truncated);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"OPC UA browse timed out after {target.Endpoint.TimeoutMs} ms; the session was closed.");
        }
        catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadTimeout && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"OPC UA browse timed out after {target.Endpoint.TimeoutMs} ms; the session was closed.", ex);
        }
        catch (ServiceResultException ex) when (IsCertificateTrustFailure(ex.StatusCode))
        {
            throw new InvalidOperationException(
                $"OPC UA browse refused: the server certificate is not trusted ({ex.Code}). Import it into {Path.Combine(ResolvePkiRoot(), "trusted")}.", ex);
        }
        finally
        {
            await CloseAsync(session, cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly record struct BrowseChild(
        NodeId NodeId, QualifiedName BrowseName, string DisplayName, NodeClass NodeClass, string? DataType);

    private readonly record struct BrowseStep(
        bool Valid, string? Error, IReadOnlyList<BrowseChild> Children, byte[]? ContinuationPoint);

    private static async Task<BrowseStep> BrowseChildrenAsync(
        ISession session, NodeId nodeId, uint maxReferencesPerNode, int timeoutMs, CancellationToken cancellationToken)
    {
        // The single-node BrowseAsync helper returns (header, continuationPoint, references) and
        // raises ServiceResultException when the target node itself has a bad status. The request
        // is bounded to maxReferencesPerNode so the server never returns more rows than the budget.
        ReferenceDescriptionCollection references;
        byte[]? continuationPoint;
        try
        {
            var browse = await session.BrowseAsync(null, null, nodeId, maxReferencesPerNode, BrowseDirection.Forward,
                    ReferenceTypeIds.HierarchicalReferences, true, 0u, cancellationToken)
                .ConfigureAwait(false);
            continuationPoint = browse.Item2;
            references = browse.Item3;
        }
        catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadNodeIdUnknown
            || ex.StatusCode == StatusCodes.BadNodeIdInvalid
            || ex.StatusCode == StatusCodes.BadNoMatch
            || ex.StatusCode == StatusCodes.BadReferenceTypeIdInvalid)
        {
            return new BrowseStep(false, $"status {ex.StatusCode}", Array.Empty<BrowseChild>(), null);
        }

        if (references is null)
        {
            // No references: still release any continuation point defensively before returning.
            if (continuationPoint is { Length: > 0 })
                await ReleaseContinuationPointAsync(session, continuationPoint, timeoutMs).ConfigureAwait(false);
            return new BrowseStep(true, null, Array.Empty<BrowseChild>(), null);
        }

        try
        {
            var children = new List<BrowseChild>(references.Count);
            foreach (var reference in references)
            {
                var target = ResolveBrowseNodeId(reference.NodeId, session.NamespaceUris);
                if (NodeId.IsNull(target))
                    continue;
                children.Add(new BrowseChild(
                    target,
                    reference.BrowseName ?? new QualifiedName(string.Empty),
                    reference.DisplayName?.Text ?? string.Empty,
                    reference.NodeClass,
                    null));
            }

            // ReferenceDescription carries no DataType, so resolve it for Variable children in sharded
            // reads of the DataType attribute. A failed batch degrades to DataType = null but never
            // drops the structural row.
            var variableRefs = new List<(int Index, NodeId NodeId)>();
            for (int i = 0; i < children.Count; i++)
                if (children[i].NodeClass == NodeClass.Variable)
                    variableRefs.Add((i, children[i].NodeId));
            await ReadDataTypeAttributesAsync(session, variableRefs, children, cancellationToken).ConfigureAwait(false);

            return new BrowseStep(true, null, children,
                continuationPoint is { Length: > 0 } ? continuationPoint : null);
        }
        catch
        {
            // If building rows or resolving DataTypes fails (cancel/timeout), still try to free the
            // server-side continuation point before the exception unwinds. The caller's finally
            // (session close) remains the final guarantee.
            if (continuationPoint is { Length: > 0 })
                await ReleaseContinuationPointAsync(session, continuationPoint, timeoutMs).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Resolves the DataType attribute for Variable children. Reads are sharded to
    /// <see cref="MaxBatchSize"/> per request; a service-level failure (e.g. BadTooManyOperations)
    /// splits the batch and retries so every row survives, and a single still-failing item simply
    /// keeps DataType = null. Cancellation and timeouts always propagate.
    /// </summary>
    private static async Task ReadDataTypeAttributesAsync(
        ISession session, List<(int Index, NodeId NodeId)> variableRefs, List<BrowseChild> children,
        CancellationToken cancellationToken)
    {
        while (variableRefs.Count > MaxBatchSize)
        {
            await ReadDataTypeAttributesAsync(session, variableRefs.GetRange(0, MaxBatchSize), children, cancellationToken)
                .ConfigureAwait(false);
            variableRefs = variableRefs.GetRange(MaxBatchSize, variableRefs.Count - MaxBatchSize);
        }
        if (variableRefs.Count == 0)
            return;

        try
        {
            var readIds = new ReadValueIdCollection(variableRefs.Select(r => new ReadValueId
            {
                NodeId = r.NodeId,
                AttributeId = Attributes.DataType
            }));
            var read = await session.ReadAsync(null, 0, TimestampsToReturn.Neither, readIds, cancellationToken)
                .ConfigureAwait(false);
            if (read.Results is not null && read.Results.Count == variableRefs.Count)
            {
                for (int i = 0; i < variableRefs.Count; i++)
                {
                    var data = read.Results[i];
                    if (!StatusCode.IsBad(data.StatusCode) && data.Value is NodeId dataType)
                        children[variableRefs[i].Index] = children[variableRefs[i].Index] with { DataType = DataTypeName(dataType) };
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadTimeout) { throw; }
        catch (Exception) when (variableRefs.Count > 1)
        {
            // Service-level failure for a page: halve and retry so the rest of the rows keep their types.
            int mid = variableRefs.Count / 2;
            await ReadDataTypeAttributesAsync(session, variableRefs.GetRange(0, mid), children, cancellationToken).ConfigureAwait(false);
            await ReadDataTypeAttributesAsync(session, variableRefs.GetRange(mid, variableRefs.Count - mid), children, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A single item still fails: keep the structural row with DataType = null.
        }
    }

    /// <summary>
    /// Resolves a Browse reference target to a plain NodeId. ReferenceDescription.NodeId is an
    /// ExpandedNodeId: when it carries a NamespaceUri its inner NamespaceIndex is 0, so the URI must
    /// be resolved against the session namespace table (per OPC UA Part 3/4, a URI signals a
    /// remote/aggregated node). A non-zero ServerIndex means another server, which cannot be a local
    /// NodeId, so it is rejected. <see cref="ExpandedNodeId.ToNodeId(ExpandedNodeId, NamespaceTable)"/>
    /// returns null for a URI the table does not know, which also degrades to NodeId.Null.
    /// </summary>
    public static NodeId ResolveBrowseNodeId(ExpandedNodeId expanded, NamespaceTable namespaceUris)
    {
        if (expanded is null || expanded.Identifier is null)
            return NodeId.Null;
        // A target hosted on another server (ServerIndex != 0) cannot be represented locally.
        if (expanded.ServerIndex != 0)
            return NodeId.Null;
        if (namespaceUris is null && !string.IsNullOrEmpty(expanded.NamespaceUri))
            return NodeId.Null; // a URI needs the session table; never silently fall back to ns=0.
        return ExpandedNodeId.ToNodeId(expanded, namespaceUris) ?? NodeId.Null;
    }

    private static string DataTypeName(NodeId dataType)
    {
        if (dataType.NamespaceIndex == 0 && dataType.Identifier is uint id && BuiltInTypeNames.TryGetValue(id, out var name))
            return name;
        // Custom / unknown data type: keep the canonical form, but always include the ns= prefix.
        return FormatNodeId(dataType);
    }

    /// <summary>
    /// Canonical OPC UA NodeId text for a browse row so an engineer can paste it into a profile
    /// tag's nativeAddress. NodeId.ToString already renders and escapes the interchange form; a
    /// namespace-0 id drops the "ns=" prefix, so normalize it to always carry the index.
    /// </summary>
    private static string FormatNodeId(NodeId nodeId)
    {
        string text = nodeId.ToString();
        return text.StartsWith("ns=", StringComparison.Ordinal) ? text : $"ns=0;{text}";
    }

    private static int CurrentOwnerIndex(List<BrowseNode> nodes, int currentDepth, NodeId currentId)
        => currentDepth == 0 ? -1 : nodes.FindLastIndex(n => n.NodeId == FormatNodeId(currentId));

    private static void MarkOwnerTruncated(List<BrowseNode> nodes, int currentDepth, NodeId currentId)
    {
        int index = CurrentOwnerIndex(nodes, currentDepth, currentId);
        if (index >= 0)
            nodes[index] = nodes[index] with { Truncated = true };
    }

    /// <summary>
    /// Releases a server-side continuation point early via BrowseNext(release=true) on its own
    /// bounded cleanup token. The token is intentionally independent of the caller's cancellation
    /// so cleanup still runs while an exception is unwinding from a cancelled or timed-out browse.
    /// Per the OPC UA spec, closing the session also releases every outstanding continuation point
    /// (the caller's finally block does this), so this is best-effort and never masks the result.
    /// </summary>
    private static async Task ReleaseContinuationPointAsync(
        ISession session, byte[] continuationPoint, int timeoutMs)
    {
        using var cleanup = new CancellationTokenSource();
        cleanup.CancelAfter(Math.Clamp(timeoutMs, 250, 2000));
        try
        {
            await session.BrowseNextAsync(null, true, continuationPoint, cleanup.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Ignored on purpose: the session close in the caller's finally releases it regardless.
        }
    }

    private static readonly IReadOnlyDictionary<uint, string> BuiltInTypeNames = new Dictionary<uint, string>
    {
        [1] = "Boolean", [2] = "SByte", [3] = "Byte", [4] = "Int16", [5] = "UInt16", [6] = "Int32",
        [7] = "UInt32", [8] = "Int64", [9] = "UInt64", [10] = "Float", [11] = "Double", [12] = "String",
        [13] = "DateTime", [14] = "Guid", [15] = "ByteString", [16] = "XmlElement", [17] = "NodeId",
        [18] = "ExpandedNodeId", [19] = "StatusCode", [20] = "QualifiedName", [21] = "LocalizedText",
        [22] = "Structure", [23] = "DataValue", [24] = "BaseDataType", [25] = "DiagnosticInfo",
        [26] = "Number", [27] = "Integer", [28] = "UInteger", [29] = "Enumeration"
    };

    /// <summary>The adapter exposes no write path of any kind.</summary>
    public bool CanWrite(TargetProfile target) => false;

    public Task<TagValue> WriteAsync(TargetProfile target, TagDefinition tag, object value, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Adapter '{AdapterId}' is read-only; writes to '{tag?.Name}' are not implemented.");

    /// <summary>
    /// PKI root used for the client certificate plus the trusted, issued and rejected stores.
    /// PLCMCP_OPCUA_PKI_ROOT only relocates the stores; it never relaxes validation.
    /// </summary>
    public static string ResolvePkiRoot()
    {
        string configured = Environment.GetEnvironmentVariable(PkiRootVariable) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!Path.IsPathRooted(configured))
                throw new InvalidOperationException($"{PkiRootVariable} must be an absolute path.");
            return configured;
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            local = Path.GetTempPath();
        return Path.Combine(local, "PlcMcp", "opcua-pki");
    }

    private static TagValue MapValue(TagDefinition tag, DataValue data, DateTimeOffset now)
    {
        // OPC UA statuses map onto the shared quality codes. Uncertain keeps its value because
        // servers use it for a retained last usable reading; Bad is never surfaced as a value.
        string? address = tag.NativeAddress;
        if (StatusCode.IsBad(data.StatusCode))
            return new TagValue(tag.Name, null, tag.DataType, tag.Unit, QualityCode.Bad, now, address,
                $"OPC UA status {data.StatusCode} for NodeId '{address}'.");

        if (data.Value is null)
            return new TagValue(tag.Name, null, tag.DataType, tag.Unit, QualityCode.Bad, now, address,
                $"OPC UA NodeId '{address}' returned a null Value with status {data.StatusCode}.");

        object? value;
        try
        {
            value = ConvertValue(tag, data.Value);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return new TagValue(tag.Name, null, tag.DataType, tag.Unit, QualityCode.Bad, now, address,
                $"OPC UA NodeId '{address}' returned a value incompatible with '{tag.DataType}'.");
        }

        var quality = StatusCode.IsGood(data.StatusCode) ? QualityCode.Good : QualityCode.Uncertain;
        return new TagValue(tag.Name, value, tag.DataType, tag.Unit, quality,
            ResolveTimestamp(data, now), address);
    }

    /// <summary>
    /// OPC UA timestamps are UTC. A decoded DateTime can arrive with Kind Unspecified, which
    /// ToUniversalTime would otherwise shift by the local offset.
    /// </summary>
    private static DateTimeOffset ResolveTimestamp(DataValue data, DateTimeOffset fallback)
    {
        DateTime source = data.SourceTimestamp == DateTime.MinValue ? data.ServerTimestamp : data.SourceTimestamp;
        if (source == DateTime.MinValue)
            return fallback;
        return source.Kind switch
        {
            DateTimeKind.Utc => new DateTimeOffset(source, TimeSpan.Zero),
            DateTimeKind.Local => new DateTimeOffset(source.ToUniversalTime()),
            _ => new DateTimeOffset(DateTime.SpecifyKind(source, DateTimeKind.Utc))
        };
    }

    private static bool IsCertificateTrustFailure(StatusCode code) =>
        code == StatusCodes.BadCertificateUntrusted ||
        code == StatusCodes.BadCertificateInvalid ||
        code == StatusCodes.BadCertificateRevoked ||
        code == StatusCodes.BadCertificateChainIncomplete ||
        code == StatusCodes.BadCertificateUseNotAllowed ||
        code == StatusCodes.BadCertificatePolicyCheckFailed ||
        code == StatusCodes.BadSecurityChecksFailed;

    private static void ValidateTarget(TargetProfile target)
    {
        if (target.IsSimulation || !target.RuntimeProtocols.Contains(TransportKind.OpcUa))
            throw new ArgumentException("Target transport does not match the OPC UA physical adapter.");
        if (string.IsNullOrWhiteSpace(target.Endpoint.Host) || target.Endpoint.Port is < 1 or > 65535 ||
            target.Endpoint.TimeoutMs is < 100 or > 30000)
            throw new ArgumentException("Invalid OPC UA endpoint or timeout (100 to 30000 ms required).");
        _ = ResolveEndpointUrl(target.Endpoint);
    }

    private static object ConvertValue(TagDefinition tag, object value) => tag.DataType switch
    {
        PlcDataType.Bool => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
        PlcDataType.Int16 => Convert.ToInt16(value, CultureInfo.InvariantCulture),
        PlcDataType.UInt16 => Convert.ToUInt16(value, CultureInfo.InvariantCulture),
        PlcDataType.Int32 => Convert.ToInt32(value, CultureInfo.InvariantCulture),
        PlcDataType.UInt32 => Convert.ToUInt32(value, CultureInfo.InvariantCulture),
        PlcDataType.Real => Convert.ToSingle(value, CultureInfo.InvariantCulture),
        PlcDataType.Double => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        PlcDataType.String => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
        _ => throw new InvalidDataException($"OPC UA NodeId '{tag.NativeAddress}' cannot be mapped to '{tag.DataType}'.")
    };

    private static async Task CloseAsync(ISession? session, CancellationToken cancellationToken)
    {
        if (session is null) return;
        try
        {
            // Graceful close releases the server session slot; cancellation must not leak it.
            await session.CloseAsync(0, true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The channel is already broken; Dispose below still runs.
        }
        catch (Exception)
        {
            // Swallowed on purpose: the read outcome is decided by the caller.
        }
        finally
        {
            session.Dispose();
        }
    }

    private static async Task<ISession> OpenSessionAsync(EndpointProfile endpoint, CancellationToken cancellationToken)
    {
        var configuration = CreateConfiguration(endpoint.TimeoutMs);
        await configuration.ValidateAsync(ApplicationType.Client, cancellationToken).ConfigureAwait(false);

        // The SDK treats a null telemetry context as "no instrumentation".
        var application = new ApplicationInstance(configuration, null!)
        {
            ApplicationType = ApplicationType.Client
        };

        await CertificateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Creates the client application certificate on first use only. Silent so a
            // headless MCP server can never block on an interactive prompt.
            if (!await application.CheckApplicationInstanceCertificatesAsync(true, ct: cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("Could not create or load the OPC UA client application certificate.");
        }
        finally
        {
            CertificateGate.Release();
        }

        // ValidateAsync rebuilds the validator from the configuration; re-assert the defaults so
        // an unexpected configuration change can never turn automatic acceptance back on.
        if (configuration.SecurityConfiguration is not null)
            configuration.SecurityConfiguration.AutoAcceptUntrustedCertificates = false;
        if (configuration.CertificateValidator is not null)
            configuration.CertificateValidator.AutoAcceptUntrustedCertificates = false;

        var endpointUri = ResolveEndpointUrl(endpoint);
        var description = await CoreClientUtils.SelectEndpointAsync(configuration, endpointUri.AbsoluteUri,
                endpoint.OpcUaUseSecurity, null!, cancellationToken).ConfigureAwait(false);
        if (description is null)
            throw new InvalidOperationException($"OPC UA endpoint '{endpointUri}' published no usable endpoint description.");
        if (endpoint.OpcUaUseSecurity &&
            (description.SecurityPolicyUri == SecurityPolicies.None || description.SecurityMode == MessageSecurityMode.None))
        {
            throw new InvalidOperationException(
                $"OPC UA endpoint '{endpointUri}' resolved to an unsecured endpoint while security is required.");
        }

        var configured = new ConfiguredEndpoint(null!, description, EndpointConfiguration.Create(configuration));
        var factory = new DefaultSessionFactory(null!);
        return await factory.CreateAsync(configuration, configured, false, false, SessionName,
                (uint)endpoint.TimeoutMs, new UserIdentity(new AnonymousIdentityToken()), null!, cancellationToken)
            .ConfigureAwait(false);
    }

    private static ApplicationConfiguration CreateConfiguration(int timeoutMs)
    {
        string pkiRoot = ResolvePkiRoot();
        string Store(string name) => Path.Combine(pkiRoot, name);
        var configuration = new ApplicationConfiguration
        {
            ApplicationName = "PlcMcp",
            ApplicationUri = $"urn:{Utils.GetHostName()}:PlcMcp",
            ProductUri = "urn:PlcMcp",
            ApplicationType = ApplicationType.Client,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Store("own"),
                    SubjectName = "CN=PlcMcp OPC UA Client"
                },
                TrustedPeerCertificates = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Store("trusted")
                },
                TrustedIssuerCertificates = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Store("issuers")
                },
                RejectedCertificateStore = new CertificateStoreIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Store("rejected")
                },
                AutoAcceptUntrustedCertificates = false,
                AddAppCertToTrustedStore = true,
                RejectSHA1SignedCertificates = true,
                MinimumCertificateKeySize = 2048
            },
            TransportQuotas = new TransportQuotas { OperationTimeout = timeoutMs },
            ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = timeoutMs }
        };

        return configuration;
    }
}
