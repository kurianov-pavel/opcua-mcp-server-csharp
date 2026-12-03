using System.Globalization;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;

namespace OpcUaMcp;

/// <summary>
/// The only class that talks OPC UA. It browses, reads and subscribes.
/// It never calls the Write or Call services.
/// </summary>
public sealed class OpcUaTagReader(string endpointUrl) : ITagReader, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ISession? _session;
    private List<TagInfo>? _index;

    public Task<TagSearchResult> FindAsync(string query, int limit, CancellationToken ct) =>
        GuardAsync(() => FindCoreAsync(query, limit, ct));

    public Task<IReadOnlyList<TagInfo>> ListAllAsync(CancellationToken ct) =>
        GuardAsync<IReadOnlyList<TagInfo>>(async () => await GetIndexAsync(ct));

    public Task<IReadOnlyList<TagValue>> ReadAsync(IReadOnlyList<string> nodeIds, CancellationToken ct) =>
        GuardAsync(() => ReadCoreAsync(nodeIds, ct));

    public Task<WatchResult> WatchAsync(string nodeId, int seconds, CancellationToken ct) =>
        GuardAsync(() => WatchCoreAsync(nodeId, seconds, ct));

    /// <summary>
    /// Turns an OPC UA failure into a message the model can read,
    /// and forgets the session so that the next call connects again.
    /// </summary>
    private async Task<T> GuardAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (ServiceResultException e)
        {
            _session?.Dispose();
            _session = null;
            throw new McpException($"The PLC at {endpointUrl} did not answer ({e.StatusCode}). Try again in a moment.");
        }
    }

    private async Task<TagSearchResult> FindCoreAsync(string query, int limit, CancellationToken ct)
    {
        List<TagInfo> index = await GetIndexAsync(ct);
        string[] words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        List<TagInfo> matches = [.. index.Where(tag => words.All(word =>
            tag.Path.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            (tag.Description?.Contains(word, StringComparison.OrdinalIgnoreCase) ?? false)))];

        return new TagSearchResult(matches.Count, [.. matches.Take(limit)]);
    }

    private async Task<IReadOnlyList<TagValue>> ReadCoreAsync(IReadOnlyList<string> nodeIds, CancellationToken ct)
    {
        ISession session = await GetSessionAsync(ct);
        ReadValueId[] toRead = [.. nodeIds.Select(id => new ReadValueId { NodeId = Parse(id), AttributeId = Attributes.Value })];

        ReadResponse response = await session.ReadAsync(null, maxAge: 0, TimestampsToReturn.Source, toRead, ct);

        var values = new List<TagValue>();
        for (int i = 0; i < nodeIds.Count; i++)
        {
            DataValue result = response.Results[i];
            if (StatusCode.IsBad(result.StatusCode))
            {
                values.Add(new TagValue(nodeIds[i], null, result.StatusCode.ToString(), null));
                continue;
            }

            string? text = Limits.Clip(Text(result.WrappedValue), out bool truncated);
            values.Add(new TagValue(nodeIds[i], text,
                result.StatusCode.ToString(), (DateTime)result.SourceTimestamp, truncated ? true : null));
        }
        return values;
    }

    private async Task<WatchResult> WatchCoreAsync(string nodeId, int seconds, CancellationToken ct)
    {
        ISession session = await GetSessionAsync(ct);
        var sync = new object();
        var changes = new List<Variant>();

        // The classic Subscription API is marked obsolete in version 2.0 of the stack.
        // It is used here because it maps one to one to the OPC UA services.
#pragma warning disable CS0618
        var subscription = new Subscription(session.DefaultSubscription)
        {
            PublishingInterval = 500,
            PublishingEnabled = true
        };
        var item = new MonitoredItem(subscription.DefaultItem)
        {
            StartNodeId = Parse(nodeId),
            AttributeId = Attributes.Value,
            SamplingInterval = 100,
            QueueSize = 100,
            DiscardOldest = true
        };
        subscription.AddItem(item);
        subscription.FastDataChangeCallback = (_, notification, _) =>
        {
            lock (sync)
            {
                foreach (MonitoredItemNotification change in notification.MonitoredItems)
                    changes.Add(change.Value.WrappedValue);
            }
        };
#pragma warning restore CS0618

        session.AddSubscription(subscription);
        await subscription.CreateAsync(ct);
        try
        {
            if (item.Status.Error is { } error && ServiceResult.IsBad(error))
                throw new McpException($"Cannot watch '{Limits.Clip(nodeId)}': {error.StatusCode}");
            await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
        }
        finally
        {
            await session.RemoveSubscriptionAsync(subscription, CancellationToken.None);
        }

        lock (sync)
        {
            // The first notification is the value at the moment of subscribing, not a change.
            double[] numbers = [.. changes.Select(Number).OfType<double>()];
            return new WatchResult(nodeId, seconds, Math.Max(0, changes.Count - 1),
                Limits.Clip(changes.Count > 0 ? Text(changes[0]) : null),
                Limits.Clip(changes.Count > 0 ? Text(changes[^1]) : null),
                numbers.Length > 0 ? numbers.Min() : null,
                numbers.Length > 0 ? numbers.Max() : null);
        }
    }

    /// <summary>Walks the address space once and keeps the list of variables for the life of the process.</summary>
    private async Task<List<TagInfo>> GetIndexAsync(CancellationToken ct)
    {
        ISession session = await GetSessionAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            if (_index is not null) return _index;

            var found = new List<(NodeId Id, string Path)>();
            var visited = new HashSet<NodeId>();
            var queue = new Queue<(NodeId Id, string Path)>();
            queue.Enqueue((ObjectIds.ObjectsFolder, ""));

            while (queue.Count > 0)
            {
                (NodeId current, string path) = queue.Dequeue();
                if (!visited.Add(current)) continue;

                foreach (ReferenceDescription reference in await session.FetchReferencesAsync(current, ct))
                {
                    if (!reference.IsForward) continue;
                    NodeId child = ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris);
                    if (child.NamespaceIndex == 0) continue; // skip the standard server nodes

                    // The display name is what an HMI shows. The browse name can be a technical id.
                    string name = reference.DisplayName.Text ?? reference.BrowseName.Name ?? "?";
                    string childPath = path.Length == 0 ? name : $"{path}/{name}";
                    if (reference.NodeClass == NodeClass.Variable) found.Add((child, childPath));
                    else if (reference.NodeClass == NodeClass.Object) queue.Enqueue((child, childPath));
                }
            }

            // Browsing gives names only. Data type and description are attributes, read in batches.
            var index = new List<TagInfo>(found.Count);
            foreach ((NodeId Id, string Path)[] batch in found.Chunk(250))
            {
                ReadValueId[] toRead = [.. batch.SelectMany(tag => new[]
                {
                    new ReadValueId { NodeId = tag.Id, AttributeId = Attributes.DataType },
                    new ReadValueId { NodeId = tag.Id, AttributeId = Attributes.Description }
                })];
                ReadResponse response = await session.ReadAsync(null, maxAge: 0, TimestampsToReturn.Neither, toRead, ct);

                for (int i = 0; i < batch.Length; i++)
                {
                    string dataType = TypeName(response.Results[2 * i].WrappedValue);
                    string? description = Limits.Clip(DescriptionText(response.Results[2 * i + 1].WrappedValue));
                    index.Add(new TagInfo(batch[i].Id.ToString(), Limits.Clip(batch[i].Path)!, dataType,
                        string.IsNullOrEmpty(description) ? null : description));
                }
            }

            return _index = [.. index.OrderBy(tag => tag.Path, StringComparer.OrdinalIgnoreCase)];
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ISession> GetSessionAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_session is { Connected: true }) return _session;

            ITelemetryContext telemetry = DefaultTelemetry.Create(b => b.SetMinimumLevel(LogLevel.None));
            var application = new ApplicationInstance(telemetry)
            {
                ApplicationName = "OpcUaMcp",
                ApplicationType = ApplicationType.Client
            };

            string pkiRoot = Path.Combine(AppContext.BaseDirectory, "pki");
            ApplicationConfiguration config = await application
                .Build("urn:localhost:OpcUaMcp", "uri:opcua-mcp-server-csharp")
                .AsClient()
                .AddSecurityConfiguration(
                    ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                        "CN=OpcUaMcp", CertificateStoreType.Directory, Path.Combine(pkiRoot, "own")),
                    pkiRoot)
                .SetAutoAcceptUntrustedCertificates(true)
                .CreateAsync(ct);
            await application.CheckApplicationInstanceCertificatesAsync(silent: true, lifeTimeInMonths: null, ct);

            // useSecurity: false picks the endpoint with SecurityPolicy None. Fine for a local simulator only.
            EndpointDescription description =
                await CoreClientUtils.SelectEndpointAsync(config, endpointUrl, useSecurity: false, telemetry, ct)
                ?? throw new McpException($"No OPC UA endpoint found at {endpointUrl}");
            var endpoint = new ConfiguredEndpoint(null, description, EndpointConfiguration.Create(config));

            return _session = await new DefaultSessionFactory(telemetry).CreateAsync(
                config, endpoint, updateBeforeConnect: false, sessionName: "OpcUaMcp",
                sessionTimeout: 60_000, identity: new UserIdentity(), preferredLocales: default, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static NodeId Parse(string nodeId)
    {
        try
        {
            return NodeId.Parse(nodeId);
        }
        catch (Exception e) when (e is ServiceResultException or ArgumentException or FormatException)
        {
            throw new McpException($"'{Limits.Clip(nodeId)}' is not a node id. Use the nodeId values that find_tags returns.");
        }
    }

    private static string? Text(Variant value) =>
        value.AsBoxedObject() is IFormattable formattable
            ? formattable.ToString(null, CultureInfo.InvariantCulture)
            : value.ToString();

    private static double? Number(Variant value) =>
        value.AsBoxedObject() is IConvertible convertible and not string and not bool and not DateTime
            ? convertible.ToDouble(CultureInfo.InvariantCulture)
            : null;

    private static string TypeName(Variant dataType) =>
        dataType.AsBoxedObject() is NodeId id && TypeInfo.GetBuiltInType(id) is var type and not BuiltInType.Null
            ? type.ToString()
            : "Other"; // structures, enumerations and other types that are not built in

    private static string? DescriptionText(Variant description) =>
        description.AsBoxedObject() is LocalizedText text ? text.Text : null;

    public async ValueTask DisposeAsync()
    {
        if (_session is null) return;
        await _session.CloseAsync(CancellationToken.None);
        _session.Dispose();
    }
}
