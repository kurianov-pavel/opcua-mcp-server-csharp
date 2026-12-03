namespace OpcUaMcp;

/// <summary>Upper bounds on what one tool call can ask for and on what it can return.</summary>
public static class Limits
{
    public const int DefaultSearchResults = 20;
    public const int MaxSearchResults = 50;
    public const int MaxTagsPerRead = 50;
    public const int MaxWatchSeconds = 30;

    /// <summary>Longest text taken from the PLC (a name, a description or a string value) that is passed on.</summary>
    public const int MaxTextLength = 200;

    /// <summary>Cuts text that came from the PLC to <see cref="MaxTextLength"/> characters.</summary>
    public static string? Clip(string? text, out bool truncated)
    {
        truncated = text is not null && text.Length > MaxTextLength;
        return truncated ? text![..MaxTextLength] : text;
    }

    public static string? Clip(string? text) => Clip(text, out _);
}
