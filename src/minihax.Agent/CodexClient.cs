// SPDX-License-Identifier: MIT
// STYLE: Literate
//
// minihax: the smallest possible agentic coding harness, for teaching.
// Copyright (c) 2026 David Penny.
//
// Derived from hax, https://github.com/OleksandrChekhovskyi/hax,
// copyright (c) 2026 Oleksandr Chekhovskyi. See LICENSE.
//
// This file is how minihax talks to the model, and it is meant to be read from top to bottom.
//
// The agent loop [see Agent.cs] decides what to send and what the reply means. This class only
// carries it out: it finds the login, adds the headers, sends the request and reads the reply.
// It knows nothing about tools, turns or the context. To it, a request is a string of JSON to
// post, and a reply is a string of text that comes back. Keeping it that ignorant is
// deliberate: everything that is about agents stays in Agent.cs, and everything that is about
// HTTP stays here.
//
// The model is reached through your ChatGPT account, not an API key. minihax borrows the login
// that the codex CLI saved in ~/.codex/auth.json, and calls the endpoint that the codex CLI
// calls, saying in its headers that it is the codex CLI. hax does the same with the codex CLI's
// credentials (src/providers/codex_auth.c). This endpoint is not publicly documented, and it
// could change at any time.
//
// There are two kinds of request:
//
//   POST .../codex/responses       A request to the model: the agent loop's steps 4 and 5.
//                                  The body is the system prompt, the tools and the context,
//                                  in the OpenAI Responses format. The reply is streamed.
//
//   GET  .../codex/models          The catalog of models this client may use, fetched once
//                                  when the agent starts. The reply is one JSON object.
//
// A model may take minutes to write a long answer, so the endpoint does not wait until it is
// finished. It streams the reply as "server-sent events" (SSE), a standard way, part of the
// HTML Living Standard, for a server to send many small messages down one HTTP response. Each
// event is a few lines of text ending in a blank line, and its data is a small JSON object
// saying what just happened: a few more words of text, a finished output item, and at the very
// end the completed response with its token counts. SseDataReader reads the event format
// [see SseDataReader.cs].
//
// This file does two things with the events. As they arrive, it hands each to whoever wants to
// show the reply being written. And when the stream has ended, it pieces them back together
// into the one response object a non-streaming API would have returned, which is all that the
// agent loop needs.
//
// Every call here is synchronous: it returns when the whole reply is in. The caller picks the
// thread. Like the agent, this file needs nothing beyond .NET itself.


using System;                      // Environment, TimeSpan, Action, and the exceptions thrown
using System.IO;                   // File and Path for the login; streams and readers for replies
using System.Net.Http;             // HttpClient and its requests, responses and handlers
using System.Text;                 // Encoding for the body; StringBuilder for the whole reply
using System.Text.Json;            // JsonException, when the login file is not JSON
using System.Text.Json.Nodes;      // JsonNode and JsonArray: the login, events and responses
using System.Threading;            // CancellationTokenSource, the time limit on a whole reply


// CODEX CLIENT
// The Codex endpoint, reached with the codex CLI's saved login. The agent creates one and
// keeps it for as long as it runs. What it offers:
//
//   CodexClient(log, ...)    Reads the login, and logs where it came from and where requests
//                            go. Throws if there is no login.
//   Post(body, ...)          Steps 4 and 5: sends a request to the model, hands each event of
//                            the reply on as it arrives, and returns the whole reply.
//   SseToResponse(sse)       Step 5: turns a whole streamed reply back into one response.
//   GetModels()              Gets the catalog of models.
//
//   DefaultApiUrl, ApiUrl    Where requests go: the endpoint, unless MINIHAX_API_URL says else.
//   ModelsUrl                Where the catalog is.
//   AuthPath                 The file the login was read from.
//   CodexClientVersion       The codex CLI version minihax claims to be.
//   LoginExpired             What to tell the user when the endpoint answers 401.
//
// Only the constructor logs, and never the login itself. The headers hold the login, so they
// are never logged, and the agent logs what is sent and received, so there is nothing more
// for this class to say.
//
public class CodexClient {
    // Where requests go unless the environment variable MINIHAX_API_URL says otherwise. The
    // smoke tests use that to point minihax at a fake server.
    public const string DefaultApiUrl = "https://chatgpt.com/backend-api/codex/responses";

    // The codex CLI version minihax says it is, in the User-Agent header and when it asks for
    // the model catalog. The catalog lists only the models a client of that version can use,
    // so an old version here hides newer models. If the catalog seems to be missing a model,
    // this is the number to raise.
    public const string CodexClientVersion = "0.173.0";

    // What to tell the user when the endpoint answers 401, which means the login has expired.
    // It is the one failure the user can fix at once, so it gets its own message; both the
    // agent and ModelSettings use it.
    public const string LoginExpired =
        "The ChatGPT login has expired. Open the ChatGPT app to refresh it.";

    // The HTTP client every request goes through. Tests give it a handler that answers in
    // place of the network.
    readonly HttpClient http;

    // The login, read once by the constructor: a bearer token, and the ChatGPT account it
    // belongs to. Both go in the headers of every request, and nowhere else.
    readonly string accessToken;
    readonly string accountId;

    // Where requests go, and the file the login was read from. The constructor logs both.
    public string ApiUrl { get; }
    public string AuthPath { get; }

    // Where the model catalog is, worked out from ApiUrl: the same address with "responses"
    // replaced by "models", and the version asked about. So a fake server named by
    // MINIHAX_API_URL serves the catalog too.
    public string ModelsUrl => ApiUrl.Substring(0, ApiUrl.LastIndexOf('/')) +
                               "/models?client_version=" + CodexClientVersion;


    // CONSTRUCTOR
    // Reads the codex CLI's saved login, and logs to "log" where it came from and where
    // requests go. Tests pass the last two arguments: "httpHandler" answers requests in place
    // of the network, and "authPath" replaces the codex login file. Null means the real ones.
    // Logs and throws if there is no login, or it cannot be read: minihax cannot work without
    // one.
    //
    public CodexClient(Logger log, HttpMessageHandler httpHandler, string authPath) {
        // First, where requests go. The smoke tests point the built apps at a fake server on
        // localhost with this variable.
        ApiUrl = Environment.GetEnvironmentVariable("MINIHAX_API_URL") ?? DefaultApiUrl;

        // Then the HTTP client. Long answers take minutes, and Post reads the whole reply
        // before it returns, so the limit is a generous ten minutes. (How Post makes that limit
        // cover the whole reply, and not just its start, is a story of its own, told there.)
        http = new HttpClient(httpHandler ?? new HttpClientHandler()) {
            Timeout = TimeSpan.FromMinutes(10),
        };

        // Then the credentials: the codex CLI's saved login. minihax never refreshes it; the
        // ChatGPT app does. Like codex, look in $CODEX_HOME if it is set, else in ~/.codex.
        // The file is JSON, and the two values minihax needs are in its "tokens" object,
        // shaped like this (an example, with the values shortened):
        //
        //   { "tokens": { "access_token": "eyJhbGciOi...", "account_id": "6f1c...", ... }, ... }
        string codexHome = Environment.GetEnvironmentVariable("CODEX_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                         ".codex");
        AuthPath = authPath ?? Path.Combine(codexHome, "auth.json");
        try {
            JsonNode tokens = File.Exists(AuthPath)
                ? JsonNode.Parse(File.ReadAllText(AuthPath))?["tokens"]
                : null;
            accessToken = (string)tokens?["access_token"];
            accountId = (string)tokens?["account_id"];
        } catch(Exception ex) when(ex is JsonException || ex is InvalidOperationException) {
            // Not JSON, or not in the shape the codex CLI writes.
            throw LoginError(log, $"The ChatGPT login in {AuthPath} cannot be read: " +
                                  $"{ex.Message} Sign in to the ChatGPT app again.");
        }

        // A missing file, and a file without the two values, are the same problem to the
        // user: there is no login. Nothing else can work, so this is where the agent stops.
        // Otherwise, the one line this class ever logs says where the login came from and where
        // requests will go.
        if(accessToken is null || accountId is null) {
            throw LoginError(log,
                $"No ChatGPT login in {AuthPath}. Sign in to the ChatGPT app first.");
        }
        log($"Credentials read from {AuthPath}; requests go to {ApiUrl}");
    }


    // LOGIN ERROR
    // Logs "message", why there is no login, to "log", and returns it as the error for the
    // constructor to throw. It is logged as well as thrown so that the window, which shows the
    // log, can say why there is no agent.
    //
    static InvalidOperationException LoginError(Logger log, string message) {
        log(message);
        return new InvalidOperationException(message);
    }


    // ADD HEADERS
    // Adds to "request" the headers hax sends to the Codex endpoint (codex_auth_headers in
    // src/providers/codex_auth.c, plus the codex entry in src/providers/registry.c). Both kinds
    // of request carry them. The first two are the login: the token, and the account it is
    // for. The others say that this is the codex CLI, at version CodexClientVersion, and ask
    // for the Responses API. They hold the login, so they are never logged.
    //
    void AddHeaders(HttpRequestMessage request) {
        request.Headers.Add("Authorization", "Bearer " + accessToken);
        request.Headers.Add("chatgpt-account-id", accountId);
        request.Headers.Add("OpenAI-Beta", "responses=experimental");
        request.Headers.Add("originator", "codex_cli_rs");
        request.Headers.Add("User-Agent", $"codex_cli_rs/{CodexClientVersion} minihax");
    }


    // POST
    // 4. Sends "body", the request's JSON, and 5. receives the reply. Returns the entire
    //    response body, once its last event has arrived, and sets "status" to the HTTP
    //    status. Along the way, each server-sent event of a successful reply is parsed and
    //    passed to "onEvent" (if not null) as soon as it is complete, so a front end can
    //    show the reply while it is still being written. "sessionId" goes in the session-id
    //    header: the same id as the body's prompt_cache_key, as hax and the codex CLI send
    //    it. An error status is returned, not thrown; this throws only if the endpoint cannot
    //    be reached, or the reply takes longer than the ten minutes set in the constructor.
    //
    public string Post(string body, string sessionId, Action<JsonNode> onEvent, out int status) {
        // First, the request: the address, the headers, the session id, and the body.
        var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl);
        AddHeaders(request);
        request.Headers.Add("session-id", sessionId);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        // Now the send. ResponseHeadersRead makes Send return as soon as the headers arrive, so
        // that the body can be read as it streams in. Without it, Send would wait for the whole
        // body, and nothing could be shown until the model had finished. But there is a catch.
        // HttpClient.Timeout then covers only the wait for the headers, which arrive at once,
        // and not the minutes the body may take. So a new local "timeout" keeps the same
        // ten-minute limit on the whole reply.
        using var timeout = new CancellationTokenSource(http.Timeout);
        HttpResponseMessage response = http.Send(request, HttpCompletionOption.ResponseHeadersRead,
                                                 timeout.Token); // throws on no connection
        status = (int)response.StatusCode;

        // A blocking read cannot be cancelled, but it fails once the response is disposed. So
        // the expiry of the whole-reply timeout is made to call Dispose() on the response, and
        // the read that is waiting fails with an exception, which reaches the caller. The
        // "using" declarations make sure that the registration, the stream and the reader are
        // all disposed when Post returns, whichever way it does.
        using CancellationTokenRegistration abort = timeout.Token.Register(response.Dispose);
        using Stream stream = response.Content.ReadAsStream(timeout.Token);
        using var reader = new StreamReader(stream);

        // Now the reading. Every line goes into "whole", the entire body as it came, for the log
        // and for SseToResponse. Each event is also handed to "onEvent" as soon as the blank line
        // that ends it arrives. SseDataReader collects an event's data lines and hands back the
        // data when the event is complete [see SseDataReader.cs]. By the standard, only a blank
        // line completes an event; the end of the stream does not.
        var whole = new StringBuilder();
        var sseData = new SseDataReader();
        string line;
        while((line = reader.ReadLine()) is not null) {
            whole.Append(line).Append('\n');

            // Only the events of a successful reply (HTTP 200) are handed on: an error's body is
            // not a stream of events, and the agent reports it from the whole body instead. Data
            // that is not a JSON object is skipped (see DataAsJsonObject).
            string data = sseData.TakeLine(line);
            if(data is not null && onEvent is not null && status == 200) {
                JsonNode sseEvent = DataAsJsonObject(data);
                if(sseEvent is not null) onEvent(sseEvent);
            }
        }
        return whole.ToString();
    }


    // SSE TO RESPONSE
    // 5. Turns "sse", a buffered server-sent-event stream, back into the single response
    //    object a non-streaming API would have returned. SseDataReader finds each event's data,
    //    which is a JSON object. "response.output_item.done" events carry finished output
    //    items: a reasoning item, a message, a tool call. The last "response.completed" (or
    //    failed/incomplete) event carries the response's status, its settings and its token
    //    usage. Every other event is an incremental piece of an item that a done event repeats
    //    in full, reasoning summary text included. Those pieces are what a front end shows as
    //    they arrive, but once the stream is over they add nothing. Returns the response, or
    //    null if the stream has no final event. Throws if an event's data looks like a JSON
    //    object but is not JSON. It reads the stream with a new SseDataReader of its own,
    //    exactly as Post did as the lines arrived.
    //
    public static JsonNode SseToResponse(string sse) {
        var output = new JsonArray();
        JsonNode response = null;
        var sseData = new SseDataReader();
        var lines = new StringReader(sse);
        string line;
        while((line = lines.ReadLine()) is not null) {
            string data = sseData.TakeLine(line);
            JsonNode sseEvent = data is null ? null : DataAsJsonObject(data);
            if(sseEvent is null) continue;

            // Keep each finished item, in order, and the response that the final event carries.
            string type = (string)sseEvent["type"];
            if(type == "response.output_item.done") {
                output.Add(sseEvent["item"].DeepClone());
            } else if(type == "response.completed" || type == "response.failed" ||
                      type == "response.incomplete") {
                response = sseEvent["response"];
            }
        }

        // The finished items become the response's output, as if it had never been streamed.
        // From here on, the agent loop sees just what a non-streaming API would have given it.
        response?["output"] = output;
        return response;
    }


    // DATA AS JSON OBJECT
    // Returns "data", one event's data, as JSON, or null if it is not a JSON object, such as
    // the "[DONE]" that some endpoints send last. Throws if it starts like a JSON object but
    // is not JSON, since that means the stream is broken. Both Post and SseToResponse use it,
    // so they agree on which events there are.
    //
    static JsonNode DataAsJsonObject(string data) {
        return data.TrimStart().StartsWith('{') ? JsonNode.Parse(data) : null;
    }


    // GET MODELS
    // Gets the model catalog (ModelsUrl). Returns the entire response body, and sets "status"
    // to the HTTP status. A model list is small, so this gives up after 30 seconds rather
    // than the ten minutes a model's answer may take. An error status is returned, not
    // thrown; this throws if the endpoint cannot be reached in time. It needs no streaming, so
    // Send waits for the whole body. ModelSettings.cs reads the catalog.
    //
    public string GetModels(out int status) {
        var request = new HttpRequestMessage(HttpMethod.Get, ModelsUrl);
        AddHeaders(request);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        HttpResponseMessage response = http.Send(request, timeout.Token);
        status = (int)response.StatusCode;
        return new StreamReader(response.Content.ReadAsStream()).ReadToEnd();
    }
}
