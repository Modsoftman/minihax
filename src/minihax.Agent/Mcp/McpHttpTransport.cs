// SPDX-License-Identifier: MIT
//
// MCP's Streamable HTTP transport, from the client's side. Every message is a POST to one URL.
// The server answers a request with either a JSON object or a server-sent-event stream that
// ends with the response, and a notification with 202 Accepted.
//
// Two headers carry the connection's state, since HTTP has none of its own. The server may
// give an Mcp-Session-Id in its reply to initialize, which every later request sends back;
// time.now gives none, because it keeps no state. And after initialize every request says
// which protocol version was agreed, in MCP-Protocol-Version.
//
// Left out: the GET stream on which a server can send messages unprompted, resuming a broken
// stream, and OAuth. A server that needs a key takes it in a header from mcp.json.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;


// MCP HTTP TRANSPORT
// The connection to one MCP server over Streamable HTTP.
//
public class McpHttpTransport: McpTransport {
    readonly HttpClient http;
    readonly string url;
    readonly IReadOnlyDictionary<string, string> headers; // from mcp.json, such as a key
    string sessionId; // from the reply to initialize, if the server gave one

    // The version initialize agreed on, sent with every later request. Null until then.
    public string ProtocolVersion { get; set; }


    // CONSTRUCTOR
    // Keeps "url", the server's one URL, and "headers", the ones from mcp.json that every
    // request sends, such as a key. "httpHandler" is for tests, as in CodexClient: it answers
    // in place of the network; otherwise it is null. Nothing is sent yet.
    //
    public McpHttpTransport(string url, IReadOnlyDictionary<string, string> headers,
                            HttpMessageHandler httpHandler) {
        this.url = url;
        this.headers = headers;
        // The agent's other HttpClient shares a test's handler, so this one must not dispose
        // it. Each request has a time limit of its own, so the client needs none.
        http = httpHandler == null ? new HttpClient()
                                   : new HttpClient(httpHandler, disposeHandler: false);
        http.Timeout = Timeout.InfiniteTimeSpan;
    }


    // NEW REQUEST
    // Returns a request to the URL with "method", carrying the headers every request needs:
    // those from mcp.json, the session id and the protocol version, once they are known.
    //
    HttpRequestMessage NewRequest(HttpMethod method) {
        var message = new HttpRequestMessage(method, url);
        foreach(var (name, value) in headers) {
            message.Headers.TryAddWithoutValidation(name, value);
        }
        if(sessionId != null) {
            message.Headers.Add("Mcp-Session-Id", sessionId);
        }
        if(ProtocolVersion != null) {
            message.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        }
        return message;
    }


    // POST
    // POSTs "message", and returns the reply as soon as its headers arrive, so that an event
    // stream can be read as it comes. The client must accept both kinds of reply. Keeps the
    // session id if the server gives one. "token" cancels it when the time is up. Throws if
    // the server cannot be reached or answers with an error status, with a hint when it
    // wants authorization.
    //
    HttpResponseMessage Post(JsonObject message, CancellationToken token) {
        HttpRequestMessage post = NewRequest(HttpMethod.Post);
        post.Content = new StringContent(message.ToJsonString(), Encoding.UTF8,
                                         "application/json");
        post.Headers.Accept.ParseAdd("application/json");
        post.Headers.Accept.ParseAdd("text/event-stream");
        HttpResponseMessage reply = http.Send(post, HttpCompletionOption.ResponseHeadersRead,
                                              token);
        if(!reply.IsSuccessStatusCode) {
            string body = reply.Content.ReadAsStringAsync(token).Result;
            reply.Dispose();
            string hint = reply.StatusCode == HttpStatusCode.Unauthorized ||
                          reply.StatusCode == HttpStatusCode.Forbidden
                ? " The server wants authorization. minihax does no OAuth; if the server " +
                  "accepts a key in a header, give it under \"headers\" in mcp.json."
                : "";
            throw new InvalidOperationException(
                $"HTTP {(int)reply.StatusCode} from {url}: {Shorten(body)}{hint}");
        }
        if(reply.Headers.TryGetValues("Mcp-Session-Id", out IEnumerable<string> ids)) {
            sessionId = ids.First();
        }
        return reply;
    }


    // REQUEST
    // POSTs "request" and reads the reply, one JSON object or an event stream, until the
    // response to it. Other messages in the stream go to "other". Returns the response.
    // Throws if "timeout" passes first, if the server cannot be reached or answers with an
    // error, or if the reply holds no response.
    //
    public override JsonObject Request(JsonObject request, TimeSpan timeout,
                                       Action<JsonObject> other) {
        using var limit = new CancellationTokenSource(timeout);
        try {
            using HttpResponseMessage reply = Post(request, limit.Token);
            using var reader = new System.IO.StreamReader(
                reply.Content.ReadAsStream(limit.Token), Encoding.UTF8);
            if(reply.Content.Headers.ContentType?.MediaType != "text/event-stream") {
                string body = reader.ReadToEndAsync(limit.Token).Result;
                return Parse(body) ?? throw new InvalidOperationException(
                    $"The reply from {url} is not a JSON object: {Shorten(body)}");
            }
            // Server-sent events: "data:" lines, ended by a blank line, make one event, and
            // each event is one message. Read until the response, then stop: the server
            // closes the stream after it anyway.
            var data = new StringBuilder();
            string line;
            while((line = reader.ReadLineAsync(limit.Token).AsTask().Result) != null) {
                if(line.StartsWith("data:")) {
                    data.Append(line.Substring(5).TrimStart()).Append('\n');
                    continue;
                }
                if(line.Length > 0 || data.Length == 0) {
                    continue; // "event:", "id:" and ":" comment lines, or nothing to end
                }
                JsonObject message = Parse(data.ToString());
                data.Clear();
                if(message != null && IsResponseTo(message, request)) {
                    return message;
                }
                if(message != null) {
                    other(message);
                }
            }
            throw new InvalidOperationException(
                $"The event stream from {url} ended without a response.");
        } catch(Exception ex) when(limit.IsCancellationRequested &&
                                   (ex is OperationCanceledException ||
                                    ex.InnerException is OperationCanceledException)) {
            throw new TimeoutException(
                $"{url} did not answer within {timeout.TotalSeconds:0} s.");
        } catch(AggregateException ex) {
            throw ex.InnerException; // .Result wraps what the asynchronous read threw
        }
    }


    // SEND
    // POSTs "message", which gets no reply but 202 Accepted. Throws if the server cannot be
    // reached, answers with an error, or takes longer than 30 seconds.
    //
    public override void Send(JsonObject message) {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Post(message, limit.Token).Dispose(); // 202 Accepted, with no body
    }


    // DISPOSE
    // A server that gave a session id is told the session is over. If it does not answer,
    // or refuses, there is nothing more to do: the session expires on its own.
    //
    public override void Dispose() {
        if(sessionId != null) {
            try {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                http.Send(NewRequest(HttpMethod.Delete), limit.Token).Dispose();
            } catch(Exception ex) when(ex is HttpRequestException ||
                                       ex is OperationCanceledException) {
            }
        }
        http.Dispose();
    }


    // SHORTEN
    // Returns enough of "text", an error reply, to say what went wrong, on one line.
    //
    static string Shorten(string text) {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length <= 300 ? text : text.Substring(0, 300) + "…";
    }
}
