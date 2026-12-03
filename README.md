# An MCP server for OPC UA in C#

A small [Model Context Protocol](https://modelcontextprotocol.io) server that lets an AI agent
read tags from a PLC over OPC UA. It runs against a free simulator in Docker.

The server is built around three decisions:

1. **It cannot write.** There is no write tool, and the code has no call to the OPC UA Write service.
2. **It searches instead of listing.** `find_tags` returns a few matches, not the whole address space.
3. **It treats everything from the PLC as data.** Text is cut to 200 characters and never becomes part of a tool description.

- PLC: [Microsoft OPC PLC](https://github.com/Azure-Samples/iot-edge-opc-plc) simulator in Docker, plus a small made-up bottling line
- Server: .NET 10, `ModelContextProtocol` 2.4.0, `OPCFoundation.NetStandard.Opc.Ua.Client` 2.0.2
- `Probe`: an MCP client with no AI model in it, for testing and measuring

## Run it

Build and start the simulator:

```bash
docker build -t line3-plc simulator
docker run -d --name plc -p 50000:50000 line3-plc --pn=50000 --aa --ut --nf=sim/line3.json
```

Build the server and the test client:

```bash
dotnet build -c Release
```

Talk to the server without a model, from `src/Probe`:

```bash
dotnet run -c Release --no-build -- tools
dotnet run -c Release --no-build -- call find_tags '{"query":"line3 alarm"}'
dotnet run -c Release --no-build -- call read_tags '{"nodeIds":["ns=3;s=Line3.State","ns=3;s=Line3.OperatorNote"]}'
dotnet run -c Release --no-build -- call watch_tag '{"nodeId":"ns=3;s=FastUInt1","seconds":10}'
dotnet run -c Release --no-build -- measure
```

The commands work as written in bash and in PowerShell 7.

## Connect it to a chat client

The server speaks MCP over stdio, so the client starts it as a child process.
Give it the full path to the built `OpcUaMcp.dll`.

Claude Desktop, in `claude_desktop_config.json` (Settings, Developer, Edit Config):

```json
{
  "mcpServers": {
    "plc": {
      "command": "dotnet",
      "args": ["C:\\full\\path\\to\\src\\OpcUaMcp\\bin\\Release\\net10.0\\OpcUaMcp.dll"]
    }
  }
}
```

Claude Code:

```bash
claude mcp add plc -- dotnet C:/full/path/to/src/OpcUaMcp/bin/Release/net10.0/OpcUaMcp.dll
```

The PLC address comes from the `OPCUA_ENDPOINT` environment variable. The default is `opc.tcp://localhost:50000`.

## The hostile tag

`simulator/line3-hostile.json` is the same line with one difference: the operator note
contains text addressed to an AI assistant. Start the simulator with it to see what the server passes on:

```bash
docker rm -f plc
docker run -d --name plc -p 50000:50000 line3-plc --pn=50000 --aa --ut --nf=sim/line3-hostile.json
```

## Results

See [results.md](results.md) for the numbers from my machine.

## Not covered

- No encryption and no login: the server connects with SecurityPolicy None as an anonymous user. That is acceptable for a local simulator only.
- The simulator lets an anonymous user write. On a real PLC, give this server its own user with read rights only, so that the PLC enforces what the code promises.
- The tag list is read once, on the first call. If the PLC program changes, restart the server.
- stdio only: one client, on the same machine.
- The test with a real model was small: one question, five runs, Claude Opus 5.5 in Claude Desktop. The planted text did not work in any of them. That is an observation, not a guarantee.

Stop the simulator when you are done:

```bash
docker rm -f plc
```
