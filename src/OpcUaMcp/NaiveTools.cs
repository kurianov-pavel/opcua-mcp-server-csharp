using System.ComponentModel;
using ModelContextProtocol.Server;

namespace OpcUaMcp;

/// <summary>
/// The tool most first versions start with: return every tag at once.
/// It is registered only with --naive, so its answer can be measured against find_tags.
/// </summary>
[McpServerToolType]
public sealed class NaiveTools(ITagReader plc)
{
    [McpServerTool(Name = "list_all_tags", Title = "List all PLC tags", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns every tag the PLC has, with node id, path, data type and description.")]
    public Task<IReadOnlyList<TagInfo>> ListAllTags(CancellationToken ct = default) => plc.ListAllAsync(ct);
}
