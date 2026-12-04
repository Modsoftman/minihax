# MCP

This folder holds minihax's MCP client. MCP, the [Model Context Protocol](https://modelcontextprotocol.io), lets another program, an MCP server, offer tools to any agent. minihax connects to each server listed in `~/.minihax/mcp.json`, asks it which tools it has, and offers them to the model beside its own. When the model calls one, minihax asks the server to run it. Only the tools part of MCP is used.

**Adding an MCP server needs no code.** The servers come from `mcp.json`, not from classes, so you add one by adding its entry to the file. Each of its tools becomes an [`McpTool`](McpTool.cs), a [`Tool`](../Tools/Tool.cs) like minihax's own, made from what the server says rather than found by reflection.

## Adding a server

1. Open `~/.minihax/mcp.json` (`/mcp` says where it is). minihax writes the default one, with the time.now server, the first time it runs.
2. Add an entry under `"mcpServers"`. The file has the shape of Claude Code's `.mcp.json`, so an entry can be copied from there:

   ```json
   {
     "mcpServers": {
       "time":  { "type": "http", "url": "https://time.now/mcp" },
       "notes": { "type": "stdio", "command": "cmd", "args": ["/c", "npx", "-y", "notes-mcp"] },
       "api":   { "type": "http", "url": "https://example.com/mcp",
                  "headers": { "Authorization": "Bearer ${EXAMPLE_TOKEN}" } }
     }
   }
   ```

   | Field | For | What to put there |
   |---|---|---|
   | `type` | both | `http` for a server at a URL, or `stdio` for a program minihax starts. |
   | `url` | `http` | The server's one endpoint. |
   | `headers` | `http` | Headers sent with every request. A key goes here: minihax does no OAuth. |
   | `command`, `args` | `stdio` | The program and its arguments. On Windows, run a `.cmd` such as `npx` through `cmd /c`. |
   | `env` | `stdio` | Environment variables the program gets besides minihax's own. |

   `${NAME}` in a url, header, argument or env value is replaced by the environment variable `NAME`, so a key need not be written in the file.
3. Start minihax again. Servers are connected once, when the agent is created.
4. Check the log, or type `/mcp`. Each server's handshake is logged as `MCP <server>: …`, and step 2 lists its tools, named `mcp__<server>__<tool>`. A server that could not connect is logged with the reason.

## The classes

In the order a connection uses them:

| File | What it does |
|---|---|
| [`McpConfig.cs`](McpConfig.cs) | Reads `mcp.json` into one `McpServerConfig` per server, or the reason an entry cannot be used. |
| [`McpServerConnections.cs`](McpServerConnections.cs) | Connects every server when the agent is created (`ConnectAll`), and gathers all their tools and instructions. The agent keeps it as `McpServers`. |
| [`McpServer.cs`](McpServer.cs) | One server: MCP's handshake (`initialize`, `notifications/initialized`, `tools/list`), then `tools/call` for each call the model makes. |
| [`McpTransport.cs`](McpTransport.cs) | The base class of the two transports: send a request and wait for its response, or send a message that gets none. |
| [`McpHttpTransport.cs`](McpHttpTransport.cs) | Streamable HTTP: each message is a POST, and the reply is one JSON object or an event stream ([`SseDataReader`](../SseDataReader.cs)). |
| [`McpStdioTransport.cs`](McpStdioTransport.cs) | stdio: minihax starts the server as a process and exchanges lines of JSON on its standard input and output. |
| [`McpTool.cs`](McpTool.cs) | One server tool as the model sees it. Its `Run` calls `McpServer.CallTool`. |

The two transports are named after the ones the MCP specification defines. `McpServer` does not care which one it has.

## Rules the client follows

- A server's name must be letters, digits, `-` and `_`, at most 32 characters, because it becomes part of its tools' names. A tool whose full name would be longer than the API's 64 characters is left out and logged.
- A server that fails, whether its entry is wrong, it cannot be reached, it times out or its process ends, is logged and has no tools. The agent starts with the rest.
- `McpTool` is marked `[NotDiscovered]`, so [`Discovery`](../Discovery.cs) does not try to create it. The agent hands the servers' tools to the `Toolbox`, which puts them after minihax's own.
- A server's instructions go into the system prompt's **MCP Tools** part. Leaving that part out drops them and every MCP tool, and keeps minihax's own tools.
- minihax asks no one before it calls an MCP tool, and a server's instructions and descriptions reach the model unchecked. An MCP tool may write, send or delete, so list only servers you trust.

## Changing the client

`McpTests.cs` in `tests/minihax.Tests` tests both transports without the network. The HTTP server is `FakeMcpServer`, which answers through the same fake network as the model. The stdio server is a small PowerShell script, a real process speaking MCP. Run `dotnet test` after a change, and add a test for what changed.

[docs/architecture.md](../../../docs/architecture.md), under "MCP servers", explains the protocol, the transports and how results reach the model in full.
