namespace OpcUaMcp;

/// <summary>
/// Everything the MCP tools can do with the PLC. There is no write method here,
/// so a tool cannot change the plant, whatever the model asks for.
/// </summary>
public interface ITagReader
{
    /// <summary>Tags whose path or description contains every word of the query.</summary>
    Task<TagSearchResult> FindAsync(string query, int limit, CancellationToken ct);

    /// <summary>Every tag the PLC has. Used only by the naive tool that the article measures against.</summary>
    Task<IReadOnlyList<TagInfo>> ListAllAsync(CancellationToken ct);

    /// <summary>Current values of the given tags.</summary>
    Task<IReadOnlyList<TagValue>> ReadAsync(IReadOnlyList<string> nodeIds, CancellationToken ct);

    /// <summary>Subscribes to one tag for a while and returns a summary of what changed.</summary>
    Task<WatchResult> WatchAsync(string nodeId, int seconds, CancellationToken ct);
}

public sealed record TagInfo(string NodeId, string Path, string DataType, string? Description);

public sealed record TagSearchResult(int TotalMatches, IReadOnlyList<TagInfo> Tags);

public sealed record TagValue(
    string NodeId, string? Value, string Status, DateTime? SourceTimestamp, bool? Truncated = null);

public sealed record WatchResult(
    string NodeId, int Seconds, int Changes, string? FirstValue, string? LastValue, double? Min, double? Max);
