// SPDX-License-Identifier: MIT
//
// minihax: the smallest possible agentic coding harness, for teaching.
// Copyright (c) 2026 David Penny.
//
// Derived from hax, https://github.com/OleksandrChekhovskyi/hax,
// copyright (c) 2026 Oleksandr Chekhovskyi. See LICENSE.
//
// This file is how minihax talks to the model's endpoint: the login, the headers, sending a
// request and reading the reply. The agent loop (Agent.cs) decides what to send and what the
// reply means; this class only carries it out.
//
// The model is reached through your ChatGPT account, not an API key. minihax borrows the
// login that the codex CLI saved in ~/.codex/auth.json and calls the endpoint the codex CLI
// uses. hax does the same for codex CLI credentials (src/providers/codex_auth.c). This
// endpoint is not publicly documented and could change.

using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;


// CODEX CLIENT
// The Codex endpoint, reached with the codex CLI's saved login. Every call is synchronous.
// Only the constructor logs, and never the login itself: the headers hold the login, and the
// agent logs what it sends and receives.
//
public class CodexClient {
    // Override with MINIHAX_API_URL.
    public const string DefaultApiUrl = "https://chatgpt.com/backend-api/codex/responses";

    // The codex CLI version minihax says it is, in the User-Agent header and when it asks for
    // the model catalog. The catalog lists only the models a client of that version can use,
    // so an old version here hides newer models.
    public const string CodexClientVersion = "0.173.0";

    // What to tell the user when the endpoint answers 401.
    public const string LoginExpired = "The ChatGPT login has expired. Open the ChatGPT app to refresh it.";

    readonly HttpClient http;
    readonly string accessToken;
    readonly string accountId;

    // Where requests go, and the file the login was read from.
    public string ApiUrl { get; }
    public string AuthPath { get; }

    // Where the model catalog is: next to the responses URL.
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
        // The smoke tests point the built apps at a fake server on localhost with this.
        ApiUrl = Environment.GetEnvironmentVariable("MINIHAX_API_URL") ?? DefaultApiUrl;

        // Long answers take minutes, and the whole body is read before Send returns.
        http = new HttpClient(httpHandler ?? new HttpClientHandler()) {
            Timeout = TimeSpan.FromMinutes(10),
        };

        // Credentials: the codex CLI's saved login. minihax never refreshes it; the ChatGPT
        // app does. Like codex, look in $CODEX_HOME if it is set, else ~/.codex.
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
        if(accessToken is null || accountId is null) {
            throw LoginError(log,
                $"No ChatGPT login in {AuthPath}. Sign in to the ChatGPT app first.");
        }
        log($"Credentials read from {AuthPath}; requests go to {ApiUrl}");
    }


    // LOGIN ERROR
    // Logs "message", why there is no login, to "log", and returns it as the error for the
    // constructor to throw.
    //
    static InvalidOperationException LoginError(Logger log, string message) {
        log(message);
        return new InvalidOperationException(message);
    }


    // POST
    // 4. Sends "body", the request's JSON, and 5. receives the reply. Returns the entire
    //    response body, once its last event has arrived, and sets "status" to the HTTP
    //    status. Along the way, each server-sent event of a successful reply is parsed and
    //    passed to "onEvent" (if not null) as soon as it is complete, so a front end can
    //    show the reply while it is still being written. "sessionId" goes in the session-id
    //    header: the same id as the body's prompt_cache_key, as hax and the codex CLI send
    //    it. An error status is returned, not thrown; this throws if the endpoint cannot be
    //    reached or the reply takes longer than the timeout set above.
    //
    public string Post(string body, string sessionId, Action<JsonNode> onEvent, out int status) {
        var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl);
        AddHeaders(request);
        request.Headers.Add("session-id", sessionId);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        // ResponseHeadersRead makes Send return as soon as the headers arrive, so the body can
        // be read as it streams in. HttpClient.Timeout then covers only the wait for the headers,
        // so this new local "timeout" token keeps the same ten-minute limit on the whole reply.
        using var timeout = new CancellationTokenSource(http.Timeout);
        HttpResponseMessage response = http.Send(request, HttpCompletionOption.ResponseHeadersRead,
                                                 timeout.Token); // throws on no connection
        status = (int)response.StatusCode;

        // A blocking read cannot be cancelled, but it fails once the response is disposed.
        // Hence, cause the expiry of the cumulative timeout to call Dispose() on it.
        // The "usings" below cause Dispose() to be called on exit from this routine.
        using CancellationTokenRegistration abort = timeout.Token.Register(response.Dispose);
        using Stream stream = response.Content.ReadAsStream(timeout.Token);
        using var reader = new StreamReader(stream);

        // Every line goes into the whole body, as it came, for the log and SseToResponse. Each
        // event is also handed to "onEvent" as soon as the blank line that ends it arrives.
        var whole = new StringBuilder();
        var sseData = new SseDataReader();
        string line;
        while((line = reader.ReadLine()) is not null) {
            // "whole" gets every line returned.
            whole.Append(line).Append('\n');

            // sseData accumulates data lines and returns when one is complete
            // (by the standard, completion is signalled by a blank line, which does not include an
            //  an end-of-stream)
            string data = sseData.TakeLine(line);
            if(data is not null && onEvent is not null && status == 200) {
                JsonNode sseEvent = DataAsJsonObject(data);
                if(sseEvent is not null) onEvent(sseEvent);
            }
        }
        return whole.ToString();
    }


    // GET MODELS
    // Gets the model catalog (ModelsUrl). Returns the entire response body, and sets "status"
    // to the HTTP status. A model list is small, so this gives up after 30 seconds rather
    // than the ten minutes a model's answer may take. An error status is returned, not
    // thrown; this throws if the endpoint cannot be reached in time.
    //
    public string GetModels(out int status) {
        var request = new HttpRequestMessage(HttpMethod.Get, ModelsUrl);
        AddHeaders(request);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        HttpResponseMessage response = http.Send(request, timeout.Token);
        status = (int)response.StatusCode;
        return new StreamReader(response.Content.ReadAsStream()).ReadToEnd();
    }


    // ADD HEADERS
    // Adds to "request" the headers hax sends to the Codex endpoint (codex_auth_headers in
    // src/providers/codex_auth.c, plus the codex entry in src/providers/registry.c). They hold
    // the login, so they are never logged.
    //
    void AddHeaders(HttpRequestMessage request) {
        request.Headers.Add("Authorization", "Bearer " + accessToken);
        request.Headers.Add("chatgpt-account-id", accountId);
        request.Headers.Add("OpenAI-Beta", "responses=experimental");
        request.Headers.Add("originator", "codex_cli_rs");
        request.Headers.Add("User-Agent", $"codex_cli_rs/{CodexClientVersion} minihax");
    }


    // SSE TO RESPONSE
    // 5. Turns "sse", a buffered server-sent-event stream, back into the single response
    //    object a non-streaming API would have returned. SseDataReader finds each event's data,
    //    which is a JSON object. "response.output_item.done" events carry finished output
    //    items. The last "response.completed" (or failed/incomplete) event carries the
    //    response's status, its settings and its token usage. Every other event is an
    //    incremental piece of an item that a done event repeats in full, reasoning summary
    //    text included. Returns the response, or null if the stream has no final event.
    //    Throws if an event's data looks like a JSON object but is not JSON.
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

            string type = (string)sseEvent["type"];
            if(type == "response.output_item.done") {
                output.Add(sseEvent["item"].DeepClone());
            } else if(type == "response.completed" || type == "response.failed" ||
                      type == "response.incomplete") {
                response = sseEvent["response"];
            }
        }
        response?["output"] = output;
        return response;
    }


    // DATA AS JSON OBJECT
    // Returns "data", one event's data, as JSON, or null if it is not a JSON object, such as
    // the "[DONE]" that some endpoints send last. Throws if it starts like a JSON object but
    // is not JSON, since that means the stream is broken.
    //
    static JsonNode DataAsJsonObject(string data) {
        return data.TrimStart().StartsWith('{') ? JsonNode.Parse(data) : null;
    }
}
