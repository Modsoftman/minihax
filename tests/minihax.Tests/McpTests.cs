// SPDX-License-Identifier: MIT
//
// MCP servers: reading ~/.minihax/mcp.json, the handshake, the servers' tools in requests, and
// tool calls going to the server and their results back to the model, over both transports.
// The HTTP server is FakeMcpServer, reached through the same fake network as the model. The
// stdio server is a PowerShell script, a real process speaking MCP on its standard streams.

using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

public class McpTests
{
    static JsonObject FakeHttpServer(JsonObject headers = null) => new JsonObject {
        ["fake"] = new JsonObject {
            ["type"] = "http",
            ["url"] = FakeMcpServer.Url,
            ["headers"] = headers ?? new JsonObject(),
        },
    };

    // The model is offered the server's tool, named for the server, with the server's schema.
    // When the model calls it, the server runs it, and the model reads its result. The
    // handshake comes first, and later requests carry the session id and protocol version
    // the server gave, and the headers from mcp.json with ${NAME} expanded.
    [Fact]
    public void HttpServer_ToolIsOfferedCalledAndAnswered()
    {
        using var t = new TestSetup();
        Environment.SetEnvironmentVariable("MINIHAX_TEST_MCP_KEY", "secret-key");
        t.WriteMcpConfig(FakeHttpServer(new JsonObject {
            ["Authorization"] = "Bearer ${MINIHAX_TEST_MCP_KEY}",
        }));
        t.Server.Reply(Sse.ToolCall("call_1", "mcp__fake__echo", """{"text":"hello"}"""))
                .Reply(Sse.Message("It said hello."));

        Agent agent = t.CreateAgent();
        string answer = agent.Ask("Echo hello");

        Assert.Equal("It said hello.\n", answer);
        FakeMcpServer mcp = t.Server.Mcp;
        Assert.Equal(new[] { "initialize", "notifications/initialized", "tools/list",
                             "tools/call" },
                     mcp.Received.Select(r => (string)r.Message["method"]));
        Assert.Equal("2025-06-18",
                     (string)mcp.Requests("initialize").Single()["params"]["protocolVersion"]);
        JsonObject call = mcp.Requests("tools/call").Single();
        Assert.Equal("echo", (string)call["params"]["name"]); // the server's own name
        Assert.Equal("hello", (string)call["params"]["arguments"]["text"]);
        var callHeaders = mcp.Received.Last().Headers;
        Assert.Equal(FakeMcpServer.SessionId, callHeaders["Mcp-Session-Id"]);
        Assert.Equal("2025-06-18", callHeaders["MCP-Protocol-Version"]);
        Assert.Equal("Bearer secret-key", callHeaders["Authorization"]);
        Assert.False(mcp.Received[0].Headers.ContainsKey("Mcp-Session-Id"));

        // The tool is in every request, after minihax's own, with the server's schema.
        JsonArray tools = t.Server.Requests[0].Body["tools"].AsArray();
        JsonNode echo = tools.Last();
        Assert.Equal("mcp__fake__echo", (string)echo["name"]);
        Assert.True(JsonNode.DeepEquals(FakeMcpServer.EchoSchema, echo["parameters"]));
        // The server's instructions are a part of the system prompt.
        PromptPart part =
            Assert.Single(agent.InstructionParts, p => p.Name == SystemContext.McpToolsPart);
        Assert.Contains(FakeMcpServer.Instructions, part.Text);
        Assert.Contains(FakeMcpServer.Instructions, agent.Instructions);
        // The result went back to the model, linked to its call.
        JsonNode result = t.Server.Requests[1].Body["input"].AsArray()
            .Single(item => (string)item["type"] == "function_call_output");
        Assert.Equal("call_1", (string)result["call_id"]);
        Assert.Equal("echo: hello", (string)result["output"]);
        Assert.Contains(t.Log, entry => entry.Summary.StartsWith("MCP fake: sent tools/call"));

        // A server that gave a session id is told when it ends.
        agent.Dispose();
        Assert.Equal("DELETE", (string)mcp.Received.Last().Message["method"]);
        Environment.SetEnvironmentVariable("MINIHAX_TEST_MCP_KEY", null);
    }

    // MCP Tools and Local Tools are separate: MCP Tools is the servers' instructions and
    // tools, Local Tools minihax's read-only tools. Either can be left out without the other.
    [Fact]
    public void McpToolsPart_AndToolDefinitions_AreLeftOutSeparately()
    {
        using var t = new TestSetup();
        t.WriteMcpConfig(FakeHttpServer());
        t.Server.Reply(Sse.Message("One.")).Reply(Sse.Message("Two."));
        Agent agent = t.CreateAgent();
        string[] Offered(int request) => t.Server.Requests[request].Body["tools"]?.AsArray()
            .Select(tool => (string)tool["name"]).ToArray();

        // Only the MCP servers' tools.
        agent.IncludePart(SystemContext.ToolDefinitionsPart, false);
        agent.IncludePart(SystemContext.MemoryPart, false);
        agent.Ask("Hi");
        Assert.Equal(new[] { "mcp__fake__echo" }, Offered(0));
        Assert.Contains(FakeMcpServer.Instructions, agent.Instructions);
        Assert.Contains("mcp__fake__echo", agent.ToolDefinitions);
        Assert.DoesNotContain("\"read\"", agent.ToolDefinitions);

        // Only minihax's own: no MCP instructions and no MCP tool.
        agent.Clear();
        agent.IncludePart(SystemContext.ToolDefinitionsPart, true);
        agent.IncludePart(SystemContext.MemoryPart, true);
        agent.IncludePart(SystemContext.McpToolsPart, false);
        agent.Ask("Hi");
        Assert.DoesNotContain("mcp__fake__echo", Offered(1));
        Assert.Contains("read", Offered(1));
        Assert.DoesNotContain(FakeMcpServer.Instructions, agent.Instructions);
        Assert.DoesNotContain(agent.InstructionParts, p => p.Name == SystemContext.McpToolsPart);
        Assert.Contains("MCP Tools is left out", Commands.Run(agent, "/mcp").Reply);
        Assert.Contains(t.Log, entry => entry.Summary ==
            "2. MCP Tools omitted: requests leave out the MCP servers' tools");
    }

    // A server may answer with an event stream, and ask the client something before its
    // response. The client answers a ping, and still finds the response.
    [Fact]
    public void HttpServer_EventStream_PingIsAnswered()
    {
        using var t = new TestSetup();
        t.WriteMcpConfig(FakeHttpServer());
        t.Server.Mcp.UseEventStream = true;

        Agent agent = t.CreateAgent();

        Assert.True(agent.McpServers.Single().Connected);
        Assert.Contains("mcp__fake__echo", agent.ToolDefinitions);
        JsonObject pong = t.Server.Mcp.Received.Select(r => r.Message)
            .First(message => message["id"]?.ToString() == "ping-1");
        Assert.NotNull(pong["result"]);
    }

    // A tool that fails tells the model so, as minihax's own tools do: the server's isError,
    // and a JSON-RPC error such as an unknown tool, both come back as "error: ...".
    [Fact]
    public void HttpServer_Errors_AreToldToTheModel()
    {
        using var t = new TestSetup();
        t.WriteMcpConfig(FakeHttpServer());
        t.Server.Mcp.CallResult = new JsonObject {
            ["content"] = new JsonArray(new JsonObject {
                ["type"] = "text", ["text"] = "Unknown IANA timezone",
            }),
            ["isError"] = true,
        };
        McpServer server = t.CreateAgent().McpServers.Single();
        McpTool echo = server.Tools.Single();

        Assert.Equal("error: Unknown IANA timezone", echo.Execute("""{"text":"x"}"""));
        // A tool the server does not have gets a JSON-RPC error, not a result.
        McpTool nonesuch = McpTool.From(server, new JsonObject { ["name"] = "nonesuch" }, out _);
        Assert.StartsWith("error: tools/call failed: No such tool or method",
                          nonesuch.Execute("{}"));
    }

    // MCP servers are extras: one that cannot be reached, or whose entry cannot be used, is
    // logged and left out, and the agent starts with the rest. /mcp says why.
    [Fact]
    public void BrokenServers_AreLeftOut_AndTheAgentStillStarts()
    {
        using var t = new TestSetup();
        t.WriteMcpConfig(new JsonObject {
            ["nokey"] = new JsonObject {
                ["type"] = "http",
                ["url"] = FakeMcpServer.Url,
                ["headers"] = new JsonObject { ["X-Key"] = "${MINIHAX_TEST_UNSET_VARIABLE}" },
            },
            ["missing"] = new JsonObject { ["command"] = "minihax-no-such-command" },
            ["fake"] = FakeHttpServer()["fake"].DeepClone(),
        });

        Agent agent = t.CreateAgent();

        Assert.Equal(new[] { false, false, true }, agent.McpServers.Select(s => s.Connected));
        Assert.Contains("MINIHAX_TEST_UNSET_VARIABLE", agent.McpServers[0].Error);
        Assert.Equal("stdio", agent.McpServers[1].Config.Type);
        Assert.Contains(t.Log, entry => entry.Summary.StartsWith("MCP missing: not connected"));
        Assert.Contains("mcp__fake__echo", agent.ToolDefinitions);
        string reply = Commands.Run(agent, "/mcp").Reply;
        Assert.Contains("nokey: ~/.minihax/mcp.json\n  not connected:", reply);
        Assert.Contains("mcp__fake__echo: Returns its text.", reply);
    }

    // With no servers in mcp.json there is no MCP part and no extra tools; a file that is not
    // JSON is the same, and the log says why.
    [Fact]
    public void EmptyOrBadConfig_MeansNoServers()
    {
        using var t = new TestSetup();
        Agent agent = t.CreateAgent();
        Assert.Empty(agent.McpServers);
        Assert.Contains(t.Log, entry => entry.Summary == "MCP: no servers in ~/.minihax/mcp.json");
        Assert.Contains(t.Log, entry => entry.Summary.StartsWith(
            "1. No MCP Tools part"));
        Assert.Contains("No MCP servers", Commands.Run(agent, "/mcp").Reply);

        File.WriteAllText(Path.Combine(t.Home, "mcp.json"), "{ not json");
        Assert.Empty(t.CreateAgent().McpServers);
        Assert.Contains(t.Log, entry => entry.Summary.StartsWith(
            "MCP: no servers, because ~/.minihax/mcp.json cannot be used"));
    }

    // With no mcp.json at all, the agent writes the default one, built into minihax, before
    // it connects, so the very first run already has the time server.
    [Fact]
    public void NoConfig_WritesTheDefault_AndConnectsToIt()
    {
        using var t = new TestSetup();
        string path = Path.Combine(t.Home, "mcp.json");
        File.Delete(path);

        Agent agent = t.CreateAgent();

        Assert.Equal(File.ReadAllText(Path.Combine(RepoRoot(), "src", "minihax.Agent",
                                                   "default-mcp.json")).Replace("\r\n", "\n"),
                     File.ReadAllText(path).Replace("\r\n", "\n"));
        Assert.Contains(t.Log, entry => entry.Summary ==
                                        "MCP: wrote the default ~/.minihax/mcp.json");
        Assert.Equal(new[] { "time" }, agent.McpServers.Select(s => s.Config.Name));
        Assert.Equal("https://time.now/mcp", agent.McpServers[0].Config.Url);
    }

    // An mcp.json that is there is never changed: a server taken out of it stays out.
    [Fact]
    public void ExistingConfig_IsLeftAsItIs()
    {
        using var t = new TestSetup();
        string path = Path.Combine(t.Home, "mcp.json");
        const string mine = "{ \"mcpServers\": {} }  ";
        File.WriteAllText(path, mine);

        Agent agent = t.CreateAgent();

        Assert.Equal(mine, File.ReadAllText(path));
        Assert.Empty(agent.McpServers);
        Assert.DoesNotContain(t.Log, entry => entry.Summary.StartsWith("MCP: wrote"));
    }

    // The top folder of the repository: the one holding minihax.slnx.
    static string RepoRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while(!File.Exists(Path.Combine(folder.FullName, "minihax.slnx"))) {
            folder = folder.Parent;
        }
        return folder.FullName;
    }

    // A server minihax starts itself, speaking MCP as lines of JSON on its standard input and
    // output. Dispose ends it.
    [Fact]
    public void StdioServer_ToolIsListedAndCalled()
    {
        using var t = new TestSetup();
        t.WriteMcpConfig(new JsonObject { ["shout"] = StdioServerCommand(t) });

        Agent agent = t.CreateAgent();

        McpServer server = agent.McpServers.Single();
        Assert.True(server.Connected, server.Error);
        Assert.Equal("fake-stdio 1.0", server.ServerInfo);
        McpTool tool = Assert.Single(server.Tools);
        Assert.Equal("mcp__shout__shout", tool.Name);
        Assert.Equal("HELLO", tool.Execute("""{"text":"hello"}"""));
        agent.Dispose();
        Assert.False(server.Connected);
    }

    // A server whose process ends at once fails to connect, and the error gives what it
    // wrote to standard error.
    [Fact]
    public void StdioServer_ThatExits_ReportsItsStandardError()
    {
        using var t = new TestSetup();
        t.WriteMcpConfig(new JsonObject {
            ["dies"] = OperatingSystem.IsWindows()
                ? new JsonObject {
                    ["command"] = "cmd",
                    ["args"] = new JsonArray("/c", "echo cannot start 1>&2 & exit 1"),
                  }
                : new JsonObject {
                    ["command"] = "sh",
                    ["args"] = new JsonArray("-c", "echo cannot start >&2; exit 1"),
                  },
        });

        McpServer server = t.CreateAgent().McpServers.Single();

        Assert.False(server.Connected);
        Assert.Contains("process ended", server.Error);
        Assert.Contains("cannot start", server.Error);
    }

    // The smallest stdio MCP server: answers initialize, tools/list and tools/call for one
    // tool, shout, which upper-cases its text. Notifications get no answer.
    const string StdioServerScript = """
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        [Console]::InputEncoding = $utf8
        [Console]::OutputEncoding = $utf8
        while(($line = [Console]::In.ReadLine()) -ne $null) {
            $message = $line | ConvertFrom-Json
            if($null -eq $message.id) { continue }
            switch($message.method) {
                'initialize' { $result = @{
                    protocolVersion = '2025-06-18'; capabilities = @{ tools = @{} }
                    serverInfo = @{ name = 'fake-stdio'; version = '1.0' } } }
                'tools/list' { $result = @{ tools = @(@{
                    name = 'shout'; description = 'Upper-cases text'
                    inputSchema = @{ type = 'object'
                                     properties = @{ text = @{ type = 'string' } } } }) } }
                'tools/call' { $result = @{ content = @(@{
                    type = 'text'; text = $message.params.arguments.text.ToUpper() }) } }
            }
            [Console]::Error.WriteLine("handled $($message.method)")
            $reply = @{ jsonrpc = '2.0'; id = $message.id; result = $result }
            [Console]::Out.WriteLine(($reply | ConvertTo-Json -Depth 10 -Compress))
            [Console]::Out.Flush()
        }
        """;

    // The command that starts the fake server on this machine. Windows runs the PowerShell
    // above; other systems run the same server as a shell script, since they have no
    // PowerShell on the PATH to run it.
    static JsonObject StdioServerCommand(TestSetup t) =>
        OperatingSystem.IsWindows()
            ? new JsonObject {
                ["command"] = "powershell",
                ["args"] = new JsonArray("-NoProfile", "-ExecutionPolicy", "Bypass",
                                         "-File", t.WriteFile("fake-mcp.ps1", StdioServerScript)),
              }
            : new JsonObject {
                ["command"] = "sh",
                ["args"] = new JsonArray(t.WriteFile("fake-mcp.sh", PosixStdioServerScript)),
              };

    // The same server as a shell script, for systems without PowerShell. Each message is one
    // line, so the method, the id and the arguments are read out of it with sed.
    const string PosixStdioServerScript = """
        while IFS= read -r line; do
            id=$(printf '%s\n' "$line" |
                 sed -n 's/.*"id"[[:space:]]*:[[:space:]]*\([^,}]*\).*/\1/p')
            if [ -z "$id" ]; then
                continue
            fi
            method=$(printf '%s\n' "$line" |
                     sed -n 's/.*"method"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p')
            case "$method" in
                initialize)
                    result='{"protocolVersion":"2025-06-18"'
                    result="$result"',"capabilities":{"tools":{}}'
                    result="$result"',"serverInfo":{"name":"fake-stdio","version":"1.0"}}'
                    ;;
                tools/list)
                    tool='{"name":"shout","description":"Upper-cases text"'
                    tool="$tool"',"inputSchema":{"type":"object"'
                    tool="$tool"',"properties":{"text":{"type":"string"}}}}'
                    result="{\"tools\":[$tool]}"
                    ;;
                tools/call)
                    text=$(printf '%s\n' "$line" |
                           sed -n 's/.*"text"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p')
                    up=$(printf '%s' "$text" | tr '[:lower:]' '[:upper:]')
                    result="{\"content\":[{\"type\":\"text\",\"text\":\"$up\"}]}"
                    ;;
                *)
                    result='{}'
                    ;;
            esac
            printf 'handled %s\n' "$method" >&2
            printf '{"jsonrpc":"2.0","id":%s,"result":%s}\n' "$id" "$result"
        done
        """;
}
