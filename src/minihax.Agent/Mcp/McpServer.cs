// SPDX-License-Identifier: MIT
//
// One MCP server, as minihax's client sees it. MCP, the Model Context Protocol, lets a program
// offer tools to any agent: the agent asks the server which tools it has, offers them to the
// model alongside its own, and when the model calls one, asks the server to run it. The
// messages are JSON-RPC 2.0, over either transport (McpTransport.cs). minihax uses only the
// tools part of MCP:
//
//   1. initialize                 says which protocol version and features each side has; the
//                                 server's reply may hold instructions for the model
//   2. notifications/initialized  says the handshake is done
//   3. tools/list                 the tools, each with a name, description and input schema,
//                                 perhaps over several pages
//   4. tools/call                 runs one tool on the model's arguments, as often as needed
//
// These numbers are MCP's, not the loop's. Connecting is done when the agent is created,
// before step 1, so that the servers' instructions can be in the system prompt and their
// tools in step 2's list. Every message sent and received is logged, as "MCP <server>: ...".

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

public class McpServer : IDisposable
{
    // The version of MCP minihax speaks. A server may answer with another; minihax uses only
    // tools, which every version since the first has had in the same shape.
    public const string ProtocolVersion = "2025-06-18";

    // How long the handshake and the tool list may take, and how long one tool call may.
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(120);

    // A server's instructions go into every request's system prompt, so a long one is cut.
    public const int MaxInstructions = 2048;

    static readonly JsonSerializerOptions Readable = new JsonSerializerOptions {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    readonly Action<string, string> log;
    McpTransport transport; // null until connected, and again if connecting failed
    int nextId = 1; // JSON-RPC ids, so that each response can be matched to its request

    public McpServerConfig Config { get; }
    public string Name => Config.Name;

    // True once the handshake is done and the tools are listed.
    public bool Connected => transport != null;

    // Why the server could not be used, or null.
    public string Error { get; private set; }

    // The server's own name and version, from its reply to initialize, such as "time-now
    // 1.0.0"; and the protocol version it chose.
    public string ServerInfo { get; private set; }
    public string AgreedVersion { get; private set; }

    // What the server asks the model to know about its tools, or null. Step 1 puts it in the
    // MCP Tools part of the system prompt.
    public string Instructions { get; private set; }

    // The server's tools, as the model will see them.
    public IReadOnlyList<McpTool> Tools { get; private set; } = new McpTool[0];

    public McpServer(McpServerConfig config, Action<string, string> log)
    {
        Config = config;
        this.log = log;
    }

    // Connects to every server in .minihax/mcp.json, one after another. A server that cannot
    // be reached is logged and left out, as is the whole file if it cannot be read: MCP
    // servers add tools, and minihax works without them. httpHandler is for tests.
    public static List<McpServer> ConnectAll(Action<string, string> log,
                                             HttpMessageHandler httpHandler)
    {
        var servers = new List<McpServer>();
        List<McpServerConfig> configs;
        try {
            configs = McpConfig.Load();
        } catch(InvalidOperationException ex) {
            log($"MCP: no servers, because {McpConfig.FilePath} cannot be used: {ex.Message}",
                null);
            return servers;
        }
        if(configs.Count == 0) {
            log($"MCP: no servers, as there is no {McpConfig.FilePath}", null);
            return servers;
        }
        log($"MCP: {configs.Count} server(s) in {McpConfig.FilePath}: " +
            string.Join(", ", configs.Select(config => config.Name)),
            File.ReadAllText(McpConfig.FilePath));
        foreach(McpServerConfig config in configs) {
            var server = new McpServer(config, log);
            server.Connect(httpHandler);
            servers.Add(server);
        }
        return servers;
    }

    // Starts the server or opens its URL, does the handshake and lists the tools. Never
    // throws: if anything fails, Error says why and the server has no tools.
    public void Connect(HttpMessageHandler httpHandler)
    {
        if(Config.Error != null) {
            Fail(Config.Error);
            return;
        }
        try {
            log($"MCP {Name}: connecting to {Config.Where} ({Config.Type})", null);
            transport = Config.Type == "http"
                ? new McpHttpTransport(Config.Url, Config.Headers, httpHandler)
                : new McpStdioTransport(Config.Command, Config.Args, Config.Env);

            // 1. initialize. minihax offers no client features, such as sampling or roots:
            //    it only calls tools.
            JsonObject result = Call("initialize", new JsonObject {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "minihax", ["version"] = "1.0" },
            }, ConnectTimeout);
            AgreedVersion = (string)result["protocolVersion"] ?? ProtocolVersion;
            if(transport is McpHttpTransport http) {
                http.ProtocolVersion = AgreedVersion;
            }
            ServerInfo = $"{(string)result["serverInfo"]?["name"]} " +
                         $"{(string)result["serverInfo"]?["version"]}".Trim();
            Instructions = Cut((string)result["instructions"]);

            // 2. The handshake is done; only now may minihax send other requests.
            Notify("notifications/initialized");

            // 3. tools/list, unless the server says it has no tools.
            if(result["capabilities"]?["tools"] != null) {
                Tools = ListTools();
            }
            log($"MCP {Name}: connected to {ServerInfo} (protocol {AgreedVersion}), " +
                $"{Tools.Count} tool(s): {string.Join(", ", Tools.Select(tool => tool.Name))}",
                Instructions == null ? null : "Instructions:\n" + Instructions);
        } catch(Exception ex) when(ex is InvalidOperationException || ex is TimeoutException ||
                                   ex is HttpRequestException || ex is IOException ||
                                   ex is Win32Exception) {
            Fail(ex.Message, ex.ToString());
        }
    }

    void Fail(string message, string detail = null)
    {
        transport?.Dispose();
        transport = null;
        Tools = new McpTool[0];
        Instructions = null;
        Error = message;
        log($"MCP {Name}: not connected: {message}", detail);
    }

    // A server can have more tools than fit in one reply, and then gives a cursor for the
    // next page.
    List<McpTool> ListTools()
    {
        var tools = new List<McpTool>();
        string cursor = null;
        for(int page = 0; page < 100; page++) {
            var parameters = new JsonObject();
            if(cursor != null) {
                parameters["cursor"] = cursor;
            }
            JsonObject result = Call("tools/list", parameters, ConnectTimeout);
            foreach(JsonNode definition in result["tools"] as JsonArray ?? new JsonArray()) {
                McpTool tool = McpTool.From(this, definition.AsObject(), out string problem);
                if(tool == null) {
                    log($"MCP {Name}: tool left out: {problem}", definition.ToJsonString());
                } else {
                    tools.Add(tool);
                }
            }
            cursor = (string)result["nextCursor"];
            if(cursor == null) {
                break;
            }
        }
        return tools;
    }

    // 4. tools/call: runs one of the server's tools and returns the text the model sees. The
    //    server says a failure of the tool itself with isError, and the model is told it as
    //    an error, as it is told one of minihax's own. A failure to reach the server throws,
    //    and Tool.Execute turns that into an error too.
    public string CallTool(string toolName, JsonObject arguments)
    {
        if(!Connected) {
            throw new InvalidOperationException($"MCP server {Name} is not connected: {Error}");
        }
        JsonObject result = Call("tools/call", new JsonObject {
            ["name"] = toolName,
            ["arguments"] = arguments.DeepClone(),
        }, CallTimeout);
        string text = ContentText(result);
        return (bool?)result["isError"] == true ? "error: " + text : text;
    }

    // A tool's result is a list of content items. The model reads only text here, so other
    // kinds, such as images, are described rather than sent. A result with no text may still
    // have structuredContent, a JSON value, which is sent as JSON.
    static string ContentText(JsonObject result)
    {
        var parts = new List<string>();
        foreach(JsonNode item in result["content"] as JsonArray ?? new JsonArray()) {
            string type = (string)item?["type"];
            parts.Add(type switch {
                "text" => (string)item["text"],
                "resource" => (string)item["resource"]?["text"] ??
                              $"[resource {(string)item["resource"]?["uri"]}]",
                "resource_link" => $"[resource link {(string)item["uri"]}]",
                _ => $"[{type} content ({(string)item?["mimeType"]}), " +
                     "which minihax does not pass on]",
            });
        }
        if(parts.Count == 0 && result["structuredContent"] != null) {
            parts.Add(result["structuredContent"].ToJsonString());
        }
        return string.Join("\n", parts);
    }

    // Sends a JSON-RPC request and returns its result. A JSON-RPC error, which says the
    // request itself failed, such as an unknown tool, throws.
    JsonObject Call(string method, JsonObject parameters, TimeSpan timeout)
    {
        var request = new JsonObject {
            ["jsonrpc"] = "2.0",
            ["id"] = nextId++,
            ["method"] = method,
            ["params"] = parameters,
        };
        log($"MCP {Name}: sent {method} (id {request["id"]})", request.ToJsonString(Readable));
        JsonObject response = transport.Request(request, timeout, OnServerMessage);
        string json = response.ToJsonString(Readable);
        log($"MCP {Name}: received the reply to {method} ({json.Length:N0} chars)", json);
        if(response["error"] is JsonObject error) {
            throw new InvalidOperationException(
                $"{method} failed: {(string)error["message"]} (code {error["code"]})");
        }
        return response["result"] as JsonObject ?? new JsonObject();
    }

    void Notify(string method)
    {
        var notification = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        log($"MCP {Name}: sent {method}", notification.ToJsonString(Readable));
        transport.Send(notification);
    }

    // A message from the server that is not the response being waited for. A server may ask
    // the client something, and must get an answer: ping gets an empty result, and anything
    // else, such as sampling, is refused, since minihax offered none of it. Notifications,
    // such as progress or log messages, need no answer and are only logged.
    void OnServerMessage(JsonObject message)
    {
        string method = (string)message["method"];
        log($"MCP {Name}: received {method ?? "a reply nobody is waiting for"}",
            message.ToJsonString(Readable));
        if(method == null || message["id"] == null) {
            return;
        }
        var answer = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"].DeepClone() };
        if(method == "ping") {
            answer["result"] = new JsonObject();
        } else {
            answer["error"] = new JsonObject {
                ["code"] = -32601,
                ["message"] = $"minihax does not support {method}",
            };
        }
        transport.Send(answer);
    }

    static string Cut(string text)
    {
        if(string.IsNullOrWhiteSpace(text)) {
            return null;
        }
        return text.Length <= MaxInstructions
            ? text
            : text.Substring(0, MaxInstructions) + "\n[cut: longer than minihax allows]";
    }

    public void Dispose()
    {
        transport?.Dispose();
        transport = null;
    }
}
