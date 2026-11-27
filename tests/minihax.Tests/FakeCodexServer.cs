// SPDX-License-Identifier: MIT
//
// A stand-in for the Codex endpoint. The agent sends its requests through an HttpClient built
// on this handler, so nothing leaves the process. Each request is recorded, and each is answered
// with the next canned reply, in order.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

// One request as the agent sent it.
record RecordedRequest(string Url, Dictionary<string, string> Headers, JsonNode Body);

class FakeCodexServer : HttpMessageHandler
{
    readonly Queue<(HttpStatusCode Status, string Body)> replies = new();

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

    // Agent.Post uses the synchronous HttpClient.Send, which calls this. The base class's
    // version throws NotSupportedException.
    protected override HttpResponseMessage Send(HttpRequestMessage request,
                                                CancellationToken cancellationToken)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        string body = request.Content.ReadAsStringAsync(cancellationToken).Result;
        Requests.Add(new RecordedRequest(request.RequestUri.ToString(), headers,
                                         JsonNode.Parse(body)));
        if(replies.Count == 0) {
            throw new InvalidOperationException("The test queued no reply for this request.");
        }
        var (status, replyBody) = replies.Dequeue();
        return new HttpResponseMessage(status) {
            Content = new StringContent(replyBody, Encoding.UTF8, "text/event-stream"),
        };
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                                                           CancellationToken cancellationToken)
    {
        return Task.FromResult(Send(request, cancellationToken));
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
