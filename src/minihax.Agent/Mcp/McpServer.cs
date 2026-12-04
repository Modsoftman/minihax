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
// These numbers are MCP's, not the loop's. Connecting is done when the agent is created
// (McpServerConnections.ConnectAll), before step 1, so that the servers' instructions can be
// in the system prompt and their tools in step 2's list. Every message sent and received is
// logged, as "MCP <server>: ...".

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;


// MCP SERVER
// One server from mcp.json: its connection, what it said in the handshake, and its tools.
// Dispose ends the connection, and the process if minihax started one.
//
public class McpServer: IDisposable {
    // The version of MCP minihax speaks. A server may answer with another; minihax uses only
    // tools, which every version since the first has had in the same shape.
    public const string ProtocolVersion = "2025-06-18";

    // How long the handshake and the tool list may take, and how long one tool call may.
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan CallTimeout    = TimeSpan.FromSeconds(120);

    // A server's instructions go into every request's system prompt, so a long one is cut.
    public const int MaxInstructions = 2048;

    readonly Logger log;

    McpTransport transport; // null until connected, and again if connecting failed

    int nextId = 1; // JSON-RPC ids, so that each response can be matched to its request

    public McpServerConfig Config { get; }

    public string Name => Config.Name;

    // True once the handshake is done and the tools are listed.
    public bool Connected => transport is not null;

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


    // CONSTRUCTOR
    // Keeps "config", the server's entry in mcp.json, and "log", where every message is
    // reported. It does not connect yet: Connect does.
    //
    public McpServer(McpServerConfig config, Logger log) {
        Config   = config;
        this.log = log;
    }


    // CONNECT
    // Starts the server or opens its URL, does the handshake and lists the tools. Tests pass
    // "httpHandler", which answers in place of the network; otherwise it is null. Never
    // throws: if anything fails, Error says why and the server has no tools, because minihax
    // works without MCP servers.
    //
    public void Connect(HttpMessageHandler httpHandler) {
        if(Config.Error is not null) {
            Fail(Config.Error);
            return;
        }
        try {
            log($"MCP {Name}: connecting to {Config.Where} ({Config.Type})");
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
            if(transport is McpHttpTransport http) http.ProtocolVersion = AgreedVersion;
            ServerInfo = $"{(string)result["serverInfo"]?["name"]} " +
                         $"{(string)result["serverInfo"]?["version"]}".Trim();
            Instructions = Cut((string)result["instructions"]);

            // 2. The handshake is done; only now may minihax send other requests.
            Notify("notifications/initialized");

            // 3. tools/list, unless the server says it has no tools.
            if(result["capabilities"]?["tools"] is not null) Tools = ListTools();
            log($"MCP {Name}: connected to {ServerInfo} (protocol {AgreedVersion}), " +
                $"{Tools.Count} tool(s): {string.Join(", ", Tools.Select(tool => tool.Name))}",
                Instructions is null ? null : "Instructions:\n" + Instructions);
        } catch(Exception ex) when(ex is InvalidOperationException || ex is TimeoutException ||
                                   ex is HttpRequestException || ex is IOException ||
                                   ex is Win32Exception) {
            Fail(ex.Message, ex.ToString());
        }
    }


    // FAIL
    // Closes any connection and forgets the tools and instructions, so the server is left
    // unused, and keeps "message" as Error. Logs "message", with "detail", such as the
    // exception, or null.
    //
    void Fail(string message, string detail = null) {
        transport?.Dispose();
        transport = null;
        Tools = new McpTool[0];
        Instructions = null;
        Error = message;
        log($"MCP {Name}: not connected: {message}", detail);
    }


    // LIST TOOLS
    // MCP's step 3, tools/list. A server can have more tools than fit in one reply, and then
    // gives a cursor for the next page, so this asks for page after page, at most 100. Returns
    // the tools that can be offered; one that cannot is logged and left out. Throws if a
    // request fails or times out.
    //
    List<McpTool> ListTools() {
        var tools = new List<McpTool>();
        string cursor = null;
        for(int page = 0; page < 100; page++) {
            var parameters = new JsonObject();
            if(cursor is not null) parameters["cursor"] = cursor;
            JsonObject result = Call("tools/list", parameters, ConnectTimeout);
            foreach(JsonNode definition in result["tools"] as JsonArray ?? new JsonArray()) {
                McpTool tool = McpTool.From(this, definition.AsObject(), out string problem);
                if(tool is null) {
                    log($"MCP {Name}: tool left out: {problem}", definition.ToJsonString());
                } else {
                    tools.Add(tool);
                }
            }
            cursor = (string)result["nextCursor"];
            if(cursor is null) break;
        }
        return tools;
    }


    // CALL TOOL
    // MCP's step 4, tools/call, which the loop's step 6 reaches through McpTool. Runs the
    // server's tool "toolName" on "arguments", the model's arguments, and returns the text
    // the model sees. The server says a failure of the tool itself with isError, and the
    // model is told it as an error, as it is told one of minihax's own. Throws if the server
    // is not connected, cannot be reached or does not answer in time; Tool.Execute turns that
    // into an error too.
    //
    public string CallTool(string toolName, JsonObject arguments) {
        if(!Connected) throw new InvalidOperationException(
            $"MCP server {Name} is not connected: {Error}");

        JsonObject result = Call("tools/call",
                                  new JsonObject {
                                      ["name"] = toolName,
                                      ["arguments"] = arguments.DeepClone(),
                                  },
                                  CallTimeout);
        string text = ContentText(result);
        return ((bool?)result["isError"]==true) ? "error: "+text : text;
    }


    // CONTENT TEXT
    // Returns "result", a tool's result, as text for the model. A result is a list of content
    // items. The model reads only text here, so other kinds, such as images, are described
    // rather than sent. A result with no text may still have structuredContent, a JSON value,
    // which is sent as JSON. Does not throw.
    //
    static string ContentText(JsonObject result) {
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
        if(parts.Count == 0 && result["structuredContent"] is not null) {
            parts.Add(result["structuredContent"].ToJsonString());
        }
        return string.Join("\n", parts);
    }


    // CALL
    // Sends a JSON-RPC request for "method" with "parameters", waits up to "timeout" for the
    // response, and logs both. Returns the response's result. Throws if the response is a
    // JSON-RPC error, which says the request itself failed, such as an unknown tool, or if
    // the transport fails or times out.
    //
    JsonObject Call(string method, JsonObject parameters, TimeSpan timeout) {
        var request = new JsonObject {
            ["jsonrpc"] = "2.0",
            ["id"] = nextId++,
            ["method"] = method,
            ["params"] = parameters,
        };
        log($"MCP {Name}: sent {method} (id {request["id"]})", request.ToJsonString(Json.Readable));
        JsonObject response = transport.Request(request, timeout, OnServerMessage);
        string json = response.ToJsonString(Json.Readable);
        log($"MCP {Name}: received the reply to {method} ({json.Length:N0} chars)", json);
        if(response["error"] is JsonObject error) throw new InvalidOperationException(
                    $"{method} failed: {(string)error["message"]} (code {error["code"]})");
        return response["result"] as JsonObject ?? new JsonObject();
    }


    // NOTIFY
    // Sends a JSON-RPC notification for "method", one with no id, which gets no reply, and
    // logs it. Throws if the transport fails.
    //
    void Notify(string method) {
        var notification = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        log($"MCP {Name}: sent {method}", notification.ToJsonString(Json.Readable));
        transport.Send(notification);
    }


    // ON SERVER MESSAGE
    // Handles "message", one from the server that is not the response being waited for. A
    // server may ask the client something, and must get an answer: ping gets an empty
    // result, and anything else, such as sampling, is refused, since minihax offered none of
    // it. Notifications, such as progress or log messages, need no answer and are only
    // logged. Throws if an answer cannot be sent.
    //
    void OnServerMessage(JsonObject message) {
        string method = (string)message["method"];
        log($"MCP {Name}: received {method ?? "a reply nobody is waiting for"}",
            message.ToJsonString(Json.Readable));
        if(method is null || message["id"] is null) return;

        var answer = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"].DeepClone() };

        if(method == "ping") {
            answer["result"] = new JsonObject();
        } else {
            answer["error"] = new JsonObject {
                                                ["code"] = -32601,
                                                ["message"] = $"minihax does not support {method}"
                                             };
        }
        transport.Send(answer);
    }


    // CUT
    // Returns "text", a server's instructions, cut to MaxInstructions characters with a note
    // saying so, or null if there is no text. Every request sends them, so a long one would
    // cost tokens on every request.
    //
    static string Cut(string text) {
        if(string.IsNullOrWhiteSpace(text)) return null;
        return text.Length <= MaxInstructions
            ? text
            : text.Substring(0, MaxInstructions) + "\n[cut: longer than minihax allows]";
    }


    // DISPOSE
    // Closes the connection, which for a stdio server ends its process.
    //
    public void Dispose() {
        transport?.Dispose();
        transport = null;
    }
}
