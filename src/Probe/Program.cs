using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

// A small MCP client with no AI model in it. It starts the server the same way a chat client
// would (as a child process on stdio) and shows exactly what a model would be given.
//
//   Probe tools [--naive]                  list the tools the server offers
//   Probe call <tool> <json> [--naive]     call one tool and print its answer
//   Probe measure                          compare the size of list_all_tags with find_tags

string command = args.Length > 0 ? args[0] : "tools";
bool naive = args.Contains("--naive") || command == "measure";

// Both projects build into src/<name>/bin/<configuration>/<framework>.
string serverDll = Path.GetFullPath(Path.Combine(
    AppContext.BaseDirectory, "..", "..", "..", "..", "OpcUaMcp", "bin",
    new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name,
    new DirectoryInfo(AppContext.BaseDirectory).Name, "OpcUaMcp.dll"));
if (!File.Exists(serverDll))
{
    Console.WriteLine($"Server not found at {serverDll}. Build the solution first.");
    return;
}

await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
{
    Name = "opcua-plc-reader",
    Command = "dotnet",
    Arguments = naive ? [serverDll, "--naive"] : [serverDll]
}));

switch (command)
{
    case "tools":
        Console.WriteLine($"Server: {client.ServerInfo?.Name} {client.ServerInfo?.Version}");
        Console.WriteLine($"Instructions: {client.ServerInstructions}");
        Console.WriteLine();
        foreach (McpClientTool tool in await client.ListToolsAsync())
        {
            ToolAnnotations? hints = tool.ProtocolTool.Annotations;
            Console.WriteLine($"{tool.Name}  (readOnlyHint: {hints?.ReadOnlyHint}, destructiveHint: {hints?.DestructiveHint})");
            Console.WriteLine($"  {tool.Description}");
            Console.WriteLine($"  input: {tool.JsonSchema.GetProperty("properties")}");
        }
        break;

    case "call":
        (string text, bool isError, double ms) = await CallAsync(args[1], args.Length > 2 && args[2] != "--naive" ? args[2] : "{}");
        Console.WriteLine(text);
        Console.WriteLine();
        Console.WriteLine($"{(isError ? "error" : "ok")}, {text.Length} characters, {ms:F0} ms");
        break;

    case "measure":
        // The first call also connects to the PLC and builds the tag index, so it is timed separately.
        (_, _, double firstMs) = await CallAsync("find_tags", """{"query":"warm-up"}""");
        Console.WriteLine($"First call (connect and index the address space): {firstMs:F0} ms");
        Console.WriteLine();
        Console.WriteLine("| Call | Tags returned | Characters | UTF-8 bytes | Time, ms |");
        Console.WriteLine("|---|---:|---:|---:|---:|");
        await RowAsync("list_all_tags", "{}");
        await RowAsync("find_tags", """{"query":"temperature"}""");
        await RowAsync("find_tags", """{"query":"line3"}""");
        await RowAsync("find_tags", """{"query":"scalar"}""");
        await RowAsync("find_tags", """{"query":"scalar","limit":50}""");
        break;

    default:
        Console.WriteLine($"Unknown command '{command}'");
        break;
}

async Task RowAsync(string tool, string json)
{
    (string text, _, double ms) = await CallAsync(tool, json);
    using JsonDocument document = JsonDocument.Parse(text);
    JsonElement tags = document.RootElement.ValueKind == JsonValueKind.Array
        ? document.RootElement
        : document.RootElement.GetProperty("tags");
    Console.WriteLine($"| {tool} {(json == "{}" ? "" : json)} | {tags.GetArrayLength()} | {text.Length} | {Encoding.UTF8.GetByteCount(text)} | {ms:F0} |");
}

async Task<(string Text, bool IsError, double Ms)> CallAsync(string tool, string json)
{
    var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!
        .ToDictionary(pair => pair.Key, pair => (object?)pair.Value);

    long start = Stopwatch.GetTimestamp();
    CallToolResult result = await client.CallToolAsync(tool, arguments);
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    string text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
    return (text, result.IsError == true, ms);
}
