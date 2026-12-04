// SPDX-License-Identifier: MIT
//
// A stand-in for the Codex endpoint. Each request is recorded, and each is answered with the
// next canned reply, in order. A GET for the model catalog is answered apart from those, with
// ModelsBody. It can be reached two ways:
//
// - In process: the agent loop tests build the Agent's HttpClient on this handler, so nothing
//   leaves the process.
// - Over HTTP: the smoke tests run the apps as separate processes, which cannot be handed a
//   handler. Listen() serves the same replies on a localhost port, and MINIHAX_API_URL points
//   an app at it.
//
// In process, it also passes any request for FakeMcpServer.Url to Mcp, a fake MCP server, so
// that one handler stands in for the whole network, and it answers PublicIp.Url itself.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

// One request as the agent sent it.
record RecordedRequest(string Url, Dictionary<string, string> Headers, JsonNode Body);

class FakeCodexServer: HttpMessageHandler {
    readonly Queue<(HttpStatusCode Status, string Body)> replies = new();
    HttpListener listener; // only once Listen() is called

    // Every request to the model received, oldest first.
    public List<RecordedRequest> Requests { get; } = new();

    // Every GET for the model catalog, oldest first, and what each is answered with.
    public List<RecordedRequest> ModelRequests { get; } = new();
    public HttpStatusCode ModelsStatus { get; set; } = HttpStatusCode.OK;
    public string ModelsBody { get; set; } = Sse.Catalog();

    // The fake MCP server at FakeMcpServer.Url, which a test's mcp.json can point at.
    public FakeMcpServer Mcp { get; } = new FakeMcpServer();

    // What a GET to PublicIp.Url is answered with: an address kept for documentation.
    public const string PublicIpAddress = "203.0.113.7";

    // Queues a successful reply: a server-sent-event stream that delivers these output items,
    // then reports the response as completed.
    public FakeCodexServer Reply(params JsonObject[] outputItems) {
        return ReplyRaw(HttpStatusCode.OK, Sse.Stream("completed", outputItems));
    }

    // Queues a successful reply whose completed response also carries these fields, such as
    // "usage" or "reasoning".
    public FakeCodexServer ReplyWith(JsonObject responseFields, params JsonObject[] outputItems) {
        return ReplyRaw(HttpStatusCode.OK, Sse.Stream("completed", responseFields, outputItems));
    }

    // Queues a reply with any status and body.
    public FakeCodexServer ReplyRaw(HttpStatusCode status, string body) {
        replies.Enqueue((status, body));
        return this;
    }

    // Both ways in end here: record the request and take the next reply. A GET is a request
    // for the model catalog.
    (HttpStatusCode Status, string Body) Answer(string method, string url,
                                                Dictionary<string, string> headers, string body) {
        if(method == "GET") {
            ModelRequests.Add(new RecordedRequest(url, headers, null));
            return (ModelsStatus, ModelsBody);
        }
        Requests.Add(new RecordedRequest(url, headers, JsonNode.Parse(body)));
        if(replies.Count == 0) {
            throw new InvalidOperationException("The test queued no reply for this request.");
        }
        return replies.Dequeue();
    }

    // In process. Agent.Post uses the synchronous HttpClient.Send, which calls this. The base
    // class's version throws NotSupportedException.
    protected override HttpResponseMessage Send(HttpRequestMessage request,
                                                CancellationToken cancellationToken) {
        if(request.RequestUri.ToString().StartsWith(FakeMcpServer.Url)) {
            return Mcp.Handle(request);
        }
        if(request.RequestUri.ToString().StartsWith(PublicIp.Url)) {
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(PublicIpAddress + "\n"),
            };
        }
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        string body = request.Content?.ReadAsStringAsync(cancellationToken).Result;
        var (status, replyBody) = Answer(request.Method.Method, request.RequestUri.ToString(),
                                         headers, body);
        return new HttpResponseMessage(status) {
            Content = new StringContent(replyBody, Encoding.UTF8, "text/event-stream"),
        };
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                                                           CancellationToken cancellationToken) {
        return Task.FromResult(Send(request, cancellationToken));
    }

    // Over HTTP. Starts answering on a free localhost port and returns the URL to put in
    // MINIHAX_API_URL. HttpListener needs no administrator rights for a localhost address.
    public string Listen() {
        // Ask the OS for a port nothing is listening on, then let it go for HttpListener.
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        new Thread(Serve) { IsBackground = true }.Start();
        return $"http://localhost:{port}/backend-api/codex/responses";
    }

    // Answers HTTP requests one at a time until the listener is closed.
    void Serve() {
        while(true) {
            HttpListenerContext context;
            try {
                context = listener.GetContext();
            } catch(Exception e) when(e is HttpListenerException || e is ObjectDisposedException) {
                return;
            }
            HttpListenerRequest request = context.Request;
            var headers = request.Headers.AllKeys.ToDictionary(name => name,
                                                               name => request.Headers[name]);
            string body = new StreamReader(request.InputStream).ReadToEnd();
            try {
                var (status, replyBody) = Answer(request.HttpMethod, request.Url.ToString(),
                                                 headers, body);
                context.Response.StatusCode = (int)status;
                context.Response.ContentType = "text/event-stream";
                byte[] bytes = Encoding.UTF8.GetBytes(replyBody);
                context.Response.OutputStream.Write(bytes);
            } catch(InvalidOperationException) {
                // The test queued too few replies. The app sees an HTTP error.
                context.Response.StatusCode = 500;
            }
            context.Response.Close();
        }
    }

    protected override void Dispose(bool disposing) {
        listener?.Close();
        base.Dispose(disposing);
    }
}

// Builders for the pieces of a Responses API stream.
static class Sse {
    // A complete stream. Like the real endpoint, it sends an incremental delta event before
    // each finished item; the agent should ignore the deltas.
    public static string Stream(string status, params JsonObject[] outputItems) {
        return Stream(status, null, outputItems);
    }

    // The same, with more fields in the final response, such as "usage" and "reasoning".
    public static string Stream(string status, JsonObject responseFields,
                                params JsonObject[] outputItems) {
        var text = new StringBuilder();
        text.Append(Event(new JsonObject { ["type"] = "response.created" }));
        foreach(JsonObject item in outputItems) {
            text.Append(Event(new JsonObject {
                ["type"] = "response.output_text.delta",
                ["delta"] = "partial text that a done event repeats",
            }));
            text.Append(Event(new JsonObject {
                ["type"] = "response.output_item.done",
                ["item"] = item,
            }));
        }
        var response = new JsonObject { ["status"] = status, ["output"] = new JsonArray() };
        foreach(var field in responseFields ?? new JsonObject()) {
            response[field.Key] = field.Value?.DeepClone();
        }
        text.Append(Event(new JsonObject {
            ["type"] = "response." + status,
            ["response"] = response,
        }));
        return text.ToString();
    }

    // A "usage" object as the endpoint reports it. A null count is left out, as if the API had
    // not reported it.
    public static JsonObject Usage(long? input, long? cached, long? output, long? reasoning) {
        var usage = new JsonObject();
        if(input != null) {
            usage["input_tokens"] = input;
        }
        if(cached != null) {
            usage["input_tokens_details"] = new JsonObject { ["cached_tokens"] = cached };
        }
        if(output != null) {
            usage["output_tokens"] = output;
        }
        if(reasoning != null) {
            usage["output_tokens_details"] = new JsonObject { ["reasoning_tokens"] = reasoning };
        }
        if(input != null && output != null) {
            usage["total_tokens"] = input + output;
        }
        return usage;
    }

    // A model catalog like the endpoint's, cut down to the fields minihax reads plus one it
    // does not. gpt-6-luna is minihax's default; gpt-6-sol also accepts ultra; gpt-hidden is
    // left out of model pickers and is the only one without guidance (ModelGuidanceFor).
    public static string Catalog() {
        static JsonObject Model(string slug, string visibility, string defaultEffort,
                                params string[] efforts) {
            var levels = new JsonArray();
            foreach(string effort in efforts) {
                levels.Add(new JsonObject { ["effort"] = effort, ["description"] = effort });
            }
            var model = new JsonObject {
                ["slug"] = slug,
                ["display_name"] = slug.ToUpperInvariant(),
                ["description"] = $"The {slug} model.",
                ["visibility"] = visibility,
                ["default_reasoning_level"] = defaultEffort,
                ["supported_reasoning_levels"] = levels,
                ["context_window"] = 272000,
            };
            if(visibility == "list") {
                model["base_instructions"] = ModelGuidanceFor(slug);
            } else {
                model["upgrade"] = new JsonObject {
                    ["model"] = "gpt-6-sol",
                    ["migration_markdown"] = "Retires soon.\n\nSwitch to gpt-6-sol.",
                };
            }
            return model;
        }
        return new JsonObject {
            ["models"] = new JsonArray(
                Model("gpt-6-sol", "list", "low", "low", "medium", "high", "xhigh", "max", "ultra"),
                Model("gpt-6-luna", "list", "medium", "low", "medium", "high", "xhigh", "max"),
                Model("gpt-hidden", "hide", "low", "low")),
        }.ToJsonString();
    }

    // The base_instructions Catalog gives a listed model.
    public static string ModelGuidanceFor(string slug) => $"You are {slug}, guided by its maker.";

    // A finished assistant message holding one piece of text.
    public static JsonObject Message(string text) {
        return new JsonObject {
            ["id"] = "msg_" + Guid.NewGuid().ToString("N"),
            ["type"] = "message",
            ["role"] = "assistant",
            ["content"] = new JsonArray(new JsonObject {
                ["type"] = "output_text",
                ["text"] = text,
            }),
        };
    }

    // A finished reasoning item. With store:false the server returns the reasoning encrypted,
    // and the agent must send it back unchanged. Each summary is one readable summary_text
    // part, as the server writes when a request asks for a reasoning summary.
    public static JsonObject Reasoning(string encryptedContent, params string[] summaries) {
        var summary = new JsonArray();
        foreach(string text in summaries) {
            summary.Add(new JsonObject { ["type"] = "summary_text", ["text"] = text });
        }
        return new JsonObject {
            ["id"] = "rs_" + Guid.NewGuid().ToString("N"),
            ["type"] = "reasoning",
            ["summary"] = summary,
            ["encrypted_content"] = encryptedContent,
        };
    }

    // A finished tool call. arguments is the JSON text the model would send.
    public static JsonObject ToolCall(string callId, string name, string arguments) {
        return new JsonObject {
            ["id"] = "fc_" + Guid.NewGuid().ToString("N"),
            ["type"] = "function_call",
            ["call_id"] = callId,
            ["name"] = name,
            ["arguments"] = arguments,
        };
    }

    // A call to the read tool for one whole file.
    public static JsonObject Read(string callId, string path) {
        return ToolCall(callId, "read", new JsonObject { ["path"] = path }.ToJsonString());
    }

    static string Event(JsonObject data) {
        return $"event: {(string)data["type"]}\ndata: {data.ToJsonString()}\n\n";
    }
}
