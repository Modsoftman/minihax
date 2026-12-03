// SPDX-License-Identifier: MIT
//
// A stand-in for an MCP server that speaks Streamable HTTP. FakeCodexServer hands it every
// request whose URL starts with Url, so a test's mcp.json points at Url and the agent's one
// test handler answers both the model's requests and the MCP server's.
//
// It answers initialize, tools/list and tools/call as a real server would, with one tool,
// echo, which returns its text argument. Every message it receives is recorded.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

class FakeMcpServer {
    public const string Url = "http://mcp.test/mcp";
    public const string SessionId = "test-session";
    public const string Instructions = "Echo back what the user asks you to echo.";

    // Each message received, with the headers it came with, oldest first.
    public List<(JsonObject Message, Dictionary<string, string> Headers)> Received { get; } =
        new();

    // True to answer requests with an event stream rather than one JSON object, and, before
    // each response, to ask the client for a ping, which it must answer.
    public bool UseEventStream { get; set; }

    // The result tools/call gives, or null for the echo tool's own.
    public JsonObject CallResult { get; set; }

    public static readonly JsonObject EchoSchema = new JsonObject {
        ["type"] = "object",
        ["properties"] = new JsonObject {
            ["text"] = new JsonObject { ["type"] = "string" },
        },
        ["required"] = new JsonArray("text"),
    };

    public IEnumerable<JsonObject> Requests(string method) =>
        Received.Select(r => r.Message).Where(m => (string)m["method"] == method);

    public HttpResponseMessage Handle(HttpRequestMessage request) {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        if(request.Method == HttpMethod.Delete) {
            Received.Add((new JsonObject { ["method"] = "DELETE" }, headers));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
        JsonObject message = JsonNode.Parse(request.Content.ReadAsStringAsync().Result)
                                     .AsObject();
        Received.Add((message, headers));
        string method = (string)message["method"];
        if(message["id"] == null || method == null) {
            // A notification, or the client's answer to the ping.
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"].DeepClone() };
        JsonNode parameters = message["params"];
        switch(method) {
        case "initialize":
            response["result"] = new JsonObject {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "fake-mcp", ["version"] = "0.1" },
                ["instructions"] = Instructions,
            };
            break;
        case "tools/list":
            response["result"] = new JsonObject {
                ["tools"] = new JsonArray(new JsonObject {
                    ["name"] = "echo",
                    ["description"] = "Returns its text.",
                    ["inputSchema"] = EchoSchema.DeepClone(),
                }),
            };
            break;
        case "tools/call" when(string)parameters["name"] == "echo":
            response["result"] = CallResult?.DeepClone() ?? new JsonObject {
                ["content"] = new JsonArray(new JsonObject {
                    ["type"] = "text",
                    ["text"] = "echo: " + (string)parameters["arguments"]?["text"],
                }),
            };
            break;
        default:
            response["error"] = new JsonObject {
                ["code"] = -32602,
                ["message"] = "No such tool or method",
            };
            break;
        }
        var reply = new HttpResponseMessage(HttpStatusCode.OK);
        if(method == "initialize") {
            reply.Headers.Add("Mcp-Session-Id", SessionId);
        }
        if(!UseEventStream) {
            reply.Content = new StringContent(response.ToJsonString(), Encoding.UTF8,
                                              "application/json");
            return reply;
        }
        var ping = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "ping-1", ["method"] = "ping" };
        string stream = "event: message\ndata: " + ping.ToJsonString() + "\n\n" +
                        ": a comment line, which the client ignores\n\n" +
                        "event: message\ndata: " + response.ToJsonString() + "\n\n";
        reply.Content = new StringContent(stream, Encoding.UTF8, "text/event-stream");
        return reply;
    }
}
