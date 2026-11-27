// SPDX-License-Identifier: MIT
//
// A stand-in for the Codex endpoint. Each request is recorded, and each is answered with the
// next canned reply, in order. It can be reached two ways:
//
// - In process: the agent loop tests build the Agent's HttpClient on this handler, so nothing
//   leaves the process.
// - Over HTTP: the smoke tests run the apps as separate processes, which cannot be handed a
//   handler. Listen() serves the same replies on a localhost port, and MINIHAX_API_URL points
//   an app at it.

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

class FakeCodexServer : HttpMessageHandler
{
    readonly Queue<(HttpStatusCode Status, string Body)> replies = new();
    HttpListener listener; // only once Listen() is called

    // Every request received, oldest first.
    public List<RecordedRequest> Requests { get; } = new();

    // Queues a successful reply: a server-sent-event stream that delivers these output items,
    // then reports the response as completed.
    public FakeCodexServer Reply(params JsonObject[] outputItems)
    {
        return ReplyRaw(HttpStatusCode.OK, Sse.Stream("completed", outputItems));
    }

    // Queues a reply with any status and body.
    public FakeCodexServer ReplyRaw(HttpStatusCode status, string body)
    {
        replies.Enqueue((status, body));
        return this;
    }

    // Both ways in end here: record the request and take the next reply.
    (HttpStatusCode Status, string Body) Answer(string url, Dictionary<string, string> headers,
                                                string body)
    {
        Requests.Add(new RecordedRequest(url, headers, JsonNode.Parse(body)));
        if(replies.Count == 0) {
            throw new InvalidOperationException("The test queued no reply for this request.");
        }
        return replies.Dequeue();
    }

    // In process. Agent.Post uses the synchronous HttpClient.Send, which calls this. The base
    // class's version throws NotSupportedException.
    protected override HttpResponseMessage Send(HttpRequestMessage request,
                                                CancellationToken cancellationToken)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        string body = request.Content.ReadAsStringAsync(cancellationToken).Result;
        var (status, replyBody) = Answer(request.RequestUri.ToString(), headers, body);
        return new HttpResponseMessage(status) {
            Content = new StringContent(replyBody, Encoding.UTF8, "text/event-stream"),
        };
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                                                           CancellationToken cancellationToken)
    {
        return Task.FromResult(Send(request, cancellationToken));
    }

    // Over HTTP. Starts answering on a free localhost port and returns the URL to put in
    // MINIHAX_API_URL. HttpListener needs no administrator rights for a localhost address.
    public string Listen()
    {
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
    void Serve()
    {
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
                var (status, replyBody) = Answer(request.Url.ToString(), headers, body);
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

    protected override void Dispose(bool disposing)
    {
        listener?.Close();
        base.Dispose(disposing);
    }
}

// Builders for the pieces of a Responses API stream.
static class Sse
{
    // A complete stream. Like the real endpoint, it sends an incremental delta event before
    // each finished item; the agent should ignore the deltas.
    public static string Stream(string status, params JsonObject[] outputItems)
    {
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
        text.Append(Event(new JsonObject {
            ["type"] = "response." + status,
            ["response"] = new JsonObject { ["status"] = status, ["output"] = new JsonArray() },
        }));
        return text.ToString();
    }

    // A finished assistant message holding one piece of text.
    public static JsonObject Message(string text)
    {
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
    // and the agent must send it back unchanged.
    public static JsonObject Reasoning(string encryptedContent)
    {
        return new JsonObject {
            ["id"] = "rs_" + Guid.NewGuid().ToString("N"),
            ["type"] = "reasoning",
            ["summary"] = new JsonArray(),
            ["encrypted_content"] = encryptedContent,
        };
    }

    // A finished tool call. arguments is the JSON text the model would send.
    public static JsonObject ToolCall(string callId, string name, string arguments)
    {
        return new JsonObject {
            ["id"] = "fc_" + Guid.NewGuid().ToString("N"),
            ["type"] = "function_call",
            ["call_id"] = callId,
            ["name"] = name,
            ["arguments"] = arguments,
        };
    }

    // A call to the read tool for one file, with optional offset and limit.
    public static JsonObject Read(string callId, string path, int? offset = null,
                                  int? limit = null)
    {
        var args = new JsonObject { ["path"] = path };
        if(offset != null) {
            args["offset"] = offset;
        }
        if(limit != null) {
            args["limit"] = limit;
        }
        return ToolCall(callId, "read", args.ToJsonString());
    }

    static string Event(JsonObject data)
    {
        return $"event: {(string)data["type"]}\ndata: {data.ToJsonString()}\n\n";
    }
}
