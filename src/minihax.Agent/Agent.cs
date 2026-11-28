// SPDX-License-Identifier: MIT
//
// minihax: the smallest possible agentic coding harness, for teaching.
//
// Derived from hax, https://github.com/OleksandrChekhovskyi/hax
// Copyright (c) 2026 Oleksandr Chekhovskyi. See LICENSE.
//
// This file is the agent itself. It has no user interface code: MainForm.cs shows the
// conversation, and everything the agent does internally is reported through the log
// callback passed to the constructor. The tools it offers the model are classes of their own,
// in the Tools folder.
//
// The constructor does the two one-time steps, and Ask() is the agent loop for one prompt:
//
//   1. construct the system prompt       6. execute the requested tool calls
//   2. define the tools                  7. append the response and tool results to the context
//   3. append the user prompt            8. repeat until a response has no tool calls
//   4. submit the context to the LLM     9. return the final response
//   5. receive and process the response
//
// The "context" is a single JSON array: the `input` of an OpenAI Responses API request.
// Each request resends the whole array. The server stores nothing (store:false), so the
// conversation exists only in this process. A second prompt is simply another user message
// appended to the same array, which is all "chat memory" is.
//
// One prompt is one "turn". A turn makes one request to the model, then another after each
// response that asks for tools, so a turn may be several requests.
//
// Which model is used, and how it reasons, are settings of their own (ModelSettings.cs), and
// the token counts of each request are tallied in Usage.cs.
//
// The model is reached through your ChatGPT account, not an API key. minihax borrows the
// login that the codex CLI saved in ~/.codex/auth.json and calls the endpoint the codex CLI
// uses. hax does the same for codex CLI credentials (src/providers/codex_auth.c). This
// endpoint is not publicly documented and could change.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

// The agent: the system prompt, the tools, the conversation context, and Ask(), which runs the
// agent loop for one prompt. It does all its work synchronously; the caller picks the thread.
public class Agent
{
    // Override with MINIHAX_API_URL.
    const string DefaultApiUrl = "https://chatgpt.com/backend-api/codex/responses";
    const int MaxRequests = 20; // guard against a model that never stops calling tools

    // The codex CLI version minihax says it is, in the User-Agent header and when it asks for
    // the model catalog. The catalog lists only the models a client of that version can use,
    // so an old version here hides newer models.
    const string CodexClientVersion = "0.171.0";

    // Adapted from hax's DEFAULT_SYSTEM_PROMPT (src/agent_core.c), keeping only what fits a
    // read-only agent. Step 1 adds an Environment section and ./AGENTS.md after it. Each
    // paragraph is wrapped to fit the source width; the model reads a line break inside a
    // paragraph as a space.
    const string SystemPrompt = """
        You are minihax, a minimalist coding assistant running as a desktop app on the user's
        computer. You can list folders, find files by name, search their contents and read
        them, but you cannot edit files or run commands.

        Prefer action over explanation: when a question can be answered by reading a file, do
        so. Use glob to find files and grep to find where something is, rather than reading
        file after file. Call several tools in one response when they are independent. Be
        concise: no filler, no trailing summaries. Reference code as path:line.

        When something is ambiguous, infer from the code and pick a sensible default rather
        than stopping. If a task needs changes you cannot make, say exactly what should be
        changed.
        """;

    // Indented JSON with "→" and quotes left unescaped, so logged JSON reads well.
    static readonly JsonSerializerOptions Readable = new JsonSerializerOptions {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    readonly Action<string, string> log; // (one-line summary, full detail or null)
    readonly HttpClient http;
    readonly string apiUrl;
    readonly string accessToken;
    readonly string accountId;
    readonly Toolbox toolbox;
    readonly JsonArray tools; // the toolbox's definitions, as each request sends them
    string systemPrompt;
    JsonArray context = new JsonArray();

    // A random name for this conversation. Every request sends it, so the server knows which
    // requests share a prefix and can serve that prefix from its prompt cache. Without it the
    // endpoint makes up a new key for each request, and nothing is ever found in the cache.
    // Clear picks a new one.
    string conversationId = Guid.NewGuid().ToString();

    // receivedIds[i] is the id context[i] had when the server sent it, or null for the items
    // minihax wrote (prompts and tool results). Step 7 removes the ids from the context
    // itself, so this list exists only to show them; it is never sent.
    List<string> receivedIds = new List<string>();

    // The system prompt and the tool definitions exactly as each request sends them, for a
    // front end to show. The tools are fixed once the constructor has run. The system prompt
    // names the model, so SetModel builds it again.
    public string Instructions => systemPrompt;
    public string ToolDefinitions { get; }

    // One part of the system prompt: its name, where its text came from, and the text.
    public record PromptPart(string Name, string Source, string Text);

    // The parts step 1 joined into Instructions, in order, so a front end can show how the
    // system prompt was put together.
    public IReadOnlyList<PromptPart> InstructionParts { get; private set; }

    // Called with a copy of the whole context each time it changes: after steps 3 and 7, and
    // on Clear, along with the id each item had when it arrived (see receivedIds). The window
    // uses it to show the context as it grows. Like log, it runs on the thread that runs the
    // loop; the copies mean the caller can read them on any thread while the loop goes on
    // changing the originals.
    public Action<JsonArray, IReadOnlyList<string>> ContextChanged { get; set; }

    // The model and its reasoning settings, which each request is made with, and the
    // endpoint's catalog of models they are checked against.
    public ModelSettings Settings { get; }

    // The token counts and timing of each request, for the current turn and the conversation.
    public UsageTotals Stats { get; } = new UsageTotals();

    // True once a prompt has been added, until Clear.
    public bool HasConversation => context.Count > 0;

    // Reads the codex CLI's saved login, then does steps 1 and 2. Everything the agent does is
    // reported to log as a one-line summary and the full detail (or null). Throws if there is
    // no saved login. Tests pass the last two arguments: httpHandler answers requests in place
    // of the network, and authPath replaces the codex login file.
    public Agent(Action<string, string> log, HttpMessageHandler httpHandler = null,
                 string authPath = null)
    {
        this.log = log;
        Settings = new ModelSettings(log);
        // The smoke tests point the built apps at a fake server on localhost with this.
        apiUrl = Environment.GetEnvironmentVariable("MINIHAX_API_URL") ?? DefaultApiUrl;

        // Long answers take minutes, and the whole body is read before Send returns.
        http = new HttpClient(httpHandler ?? new HttpClientHandler()) {
            Timeout = TimeSpan.FromMinutes(10),
        };

        // Credentials: the codex CLI's saved login. minihax never refreshes it; running
        // `codex` does. Like codex, look in $CODEX_HOME if it is set, else ~/.codex.
        string codexHome = Environment.GetEnvironmentVariable("CODEX_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                         ".codex");
        authPath ??= Path.Combine(codexHome, "auth.json");
        JsonNode tokens = File.Exists(authPath)
            ? JsonNode.Parse(File.ReadAllText(authPath))["tokens"]
            : null;
        accessToken = (string)tokens?["access_token"];
        accountId = (string)tokens?["account_id"];
        if(accessToken == null || accountId == null) {
            throw new InvalidOperationException(
                $"No ChatGPT login in {authPath}. Run `codex login` first.");
        }
        log($"Credentials read from {authPath}; requests go to {apiUrl}", null);

        BuildSystemPrompt(); // step 1

        // 2. Define the available tools and their schemas. Each tool is a class of its own in
        //    the Tools folder. The toolbox finds them all, and runs them by name in step 6.
        toolbox = new Toolbox();
        tools = toolbox.Definitions();
        ToolDefinitions = tools.ToJsonString(Readable);
        log("2. Tools defined: " + string.Join(", ", toolbox.Names), ToolDefinitions);
    }

    // 1. Construct the system prompt from up to three parts, joined by blank lines: fixed
    //    guidance, facts about this machine, then project guidance from ./AGENTS.md if there
    //    is one. Each part is logged with where its text came from, then the whole. The
    //    constructor does this once, and SetModel again, because the Environment part names
    //    the model.
    void BuildSystemPrompt()
    {
        var parts = new List<PromptPart>();
        parts.Add(new PromptPart("Fixed guidance", "the SystemPrompt constant in Agent.cs",
                                 SystemPrompt));
        parts.Add(new PromptPart("Environment", "this machine, read at startup",
            "# Environment\n\n" +
            $"- Working directory: {Environment.CurrentDirectory}\n" +
            $"- Operating system: {RuntimeInformation.OSDescription}\n" +
            $"- Model: {Settings.Model}"));
        string agentsMd = Path.GetFullPath("AGENTS.md");
        if(File.Exists(agentsMd)) {
            // Coding models tend to open AGENTS.md first, so say it is already here in full.
            parts.Add(new PromptPart("Project Context", agentsMd,
                "# Project Context\n\n" +
                "The full text of ./AGENTS.md is included below, so there is no need to read " +
                "it. Its guidance overrides the assistant defaults above.\n\n" +
                $"## {agentsMd}\n\n" +
                File.ReadAllText(agentsMd)));
        }
        foreach(PromptPart part in parts) {
            log($"1. System prompt part: {part.Name}, from {part.Source} " +
                $"({part.Text.Length:N0} chars)", part.Text);
        }
        if(parts.Count < 3) {
            log($"1. No Project Context part: there is no {agentsMd}", null);
        }
        InstructionParts = parts;
        systemPrompt = string.Join("\n\n", parts.Select(part => part.Text));
        log($"1. System prompt built from {parts.Count} parts, joined by blank lines " +
            $"({systemPrompt.Length:N0} chars)", systemPrompt);
    }

    // Forget the conversation and its statistics. The system prompt, tools and settings stay.
    public void Clear()
    {
        context = new JsonArray();
        receivedIds = new List<string>();
        conversationId = Guid.NewGuid().ToString();
        Stats.Clear();
        log("Context cleared", null);
        ReportContext();
    }

    // Switch to another model. Only between conversations: a conversation's encrypted
    // reasoning was written by its model and is resent with every request, and another model
    // cannot read it. It also keeps an experiment fair, since each conversation then has one
    // model throughout. Any id is accepted; the endpoint says whether it knows it on the next
    // request. Builds the system prompt again, because it names the model.
    public void SetModel(string id)
    {
        id = id?.Trim() ?? "";
        if(id.Length == 0) {
            throw new ArgumentException("Give a model id.");
        }
        if(id == Settings.Model) {
            return; // nothing changes, so the conversation can stay
        }
        if(HasConversation) {
            throw new InvalidOperationException(
                "Changing the model starts a new conversation. Clear this one first (/clear).");
        }
        Settings.SetModel(id);
        BuildSystemPrompt();
    }

    // Fetch the endpoint's model catalog (see Models.cs) and hand it to Settings. This is not
    // part of the loop and sends nothing to a model: the front ends call it at startup and
    // when asked. Throws if the catalog cannot be had, and keeps any earlier one. minihax
    // works without one, offering only the default efforts.
    public IReadOnlyList<ModelInfo> DiscoverModels()
    {
        string url = apiUrl.Substring(0, apiUrl.LastIndexOf('/')) +
                     "/models?client_version=" + CodexClientVersion;
        string body;
        int status;
        try {
            body = Get(url, out status);
        } catch(Exception ex) when(ex is HttpRequestException ||
                                   ex is OperationCanceledException) {
            log($"Models: GET {url} failed: {ex.Message}", ex.ToString());
            throw new InvalidOperationException($"Could not list the models: {ex.Message}");
        }
        // The body as it came: the catalog is large, and indenting it would make it larger.
        // The entry after this one lists what minihax read from it.
        log($"Models: GET {url}: HTTP {status}, {body.Length:N0} chars", body);
        if(status != 200) {
            throw new InvalidOperationException(status == 401
                ? "The ChatGPT login has expired. Run `codex` to refresh it."
                : $"Could not list the models (HTTP {status}). The log has the reply.");
        }
        Settings.UseCatalog(body);
        return Settings.AvailableModels;
    }

    // Hands a copy of the context to ContextChanged, if anyone is listening.
    void ReportContext()
    {
        ContextChanged?.Invoke(context.DeepClone().AsArray(), receivedIds.ToArray());
    }

    // The agent loop for one prompt: steps 3-9. It blocks until the model has answered, so
    // the window runs it on a background thread. Returns the final answer, in Markdown.
    public string Ask(string userPrompt)
    {
        Stats.StartTurn();

        // 3. Append the user prompt to the context. After earlier prompts, the context
        //    still holds that whole conversation.
        context.Add(new JsonObject {
            ["type"] = "message",
            ["role"] = "user",
            ["content"] = userPrompt,
        });
        receivedIds.Add(null);
        log($"3. User prompt appended; context has {context.Count} items", userPrompt);
        ReportContext();

        for(int requestNumber = 1; requestNumber <= MaxRequests; requestNumber++) {
            // 4. Submit the system prompt, the tools and the entire context. A JSON node can
            //    belong to only one parent, so the request gets copies. With store:false the
            //    server keeps nothing between requests, so the encrypted reasoning it returns
            //    has to be sent back for the model to keep its chain of thought across tool
            //    calls. The Codex endpoint only streams, so stream must be true; Post() still
            //    waits for the complete reply.
            var request = new JsonObject {
                ["model"] = Settings.Model,
                ["instructions"] = systemPrompt,
                ["input"] = context.DeepClone(),
                ["tools"] = tools.DeepClone(),
                ["tool_choice"] = "auto",
                ["store"] = false,
                ["stream"] = true,
                ["prompt_cache_key"] = conversationId,
            };
            // How hard the model thinks, and whether it writes a readable summary of that
            // thinking (ModelSettings.cs). With both left at the model's defaults, there is no
            // "reasoning" object at all.
            JsonObject reasoning = Settings.Reasoning();
            if(reasoning != null) {
                request["reasoning"] = reasoning;
            }
            request["include"] = new JsonArray("reasoning.encrypted_content");
            request["text"] = new JsonObject { ["verbosity"] = "low" };
            string requestBody = request.ToJsonString(Readable);
            log($"4. Request {requestNumber}: sending {requestBody.Length:N0} chars to " +
                $"{Settings.Model}; asking for {Settings.Requested}", requestBody);
            var clock = Stopwatch.StartNew();
            string responseBody = Post(requestBody, out int status);
            double seconds = clock.Elapsed.TotalSeconds;
            log($"5. HTTP {status}: received {responseBody.Length:N0} chars in {seconds:0.0} s",
                responseBody);

            // 5. Receive and process the response. Its "output" array holds the items the
            //    model produced: "reasoning", "message" (text) and "function_call" (tool requests).
            JsonNode response = status == 200 ? SseToResponse(responseBody) : null;
            if(response != null) {
                log($"5. Response {(string)response["status"]}, assembled from the stream",
                    response.ToJsonString(Readable));
            }
            if((string)response?["status"] != "completed") {
                throw new InvalidOperationException(status == 401
                    ? "The ChatGPT login has expired. Run `codex` to refresh it."
                    : $"The request failed (HTTP {status}). The log has the full response.");
            }
            JsonArray output = response["output"].AsArray();

            // What was asked for and what the server says it used are logged side by side:
            // they can differ, as when effort was left out and the model chose its own.
            log($"5. Reasoning: {Settings.Compare(response)}", null);

            // The token counts the API reports, and what minihax measured itself (Usage.cs).
            var stats = new RequestStats(
                Usage.FromResponse(response), seconds,
                output.Count(item => (string)item["type"] == "function_call"));
            long? written = Stats.Add(stats, Settings.Model); // which also prices it (Cost.cs)
            // The log line says only what the figures are for; its detail has them, one to a
            // line, then the usage object as the API sent it.
            log("5. Usage: this request",
                RequestStats.DescribeLines(new[] { stats }) + "\n\nAs the API sent it:\n" +
                (response["usage"]?.ToJsonString(Readable) ?? "none"));
            if(written != null) {
                log($"5. Cache writes inferred: request {Stats.Conversation.Count - 1} wrote " +
                    $"at least {written:N0} tokens, which this request read back; the API " +
                    "reported 0", null);
            }

            var toolResults = new List<JsonObject>();
            foreach(JsonNode outputItem in output) {
                // 7. Append each output item to the context as it is. Item ids refer to
                //    server-side storage, which store:false turned off, so drop them.
                JsonObject item = outputItem.DeepClone().AsObject();
                item.Remove("id");
                context.Add(item);
                receivedIds.Add((string)outputItem["id"]);
                log($"5. Output item: {ModelSettings.DescribeItem(item)}",
                item.ToJsonString(Readable));

                // 6. Execute each requested tool call.
                if((string)item["type"] != "function_call") {
                    continue;
                }
                string name = (string)item["name"];
                string arguments = (string)item["arguments"];
                string result = toolbox.Execute(name, arguments);
                log($"6. Ran {name} {arguments}: {result.Length:N0} chars", result);
                toolResults.Add(new JsonObject {
                    ["type"] = "function_call_output",
                    ["call_id"] = (string)item["call_id"],
                    ["output"] = result,
                });
            }
            // 7. After the whole response, append the tool results. Each one is linked to its
            //    call by call_id.
            foreach(JsonObject toolResult in toolResults) {
                context.Add(toolResult);
                receivedIds.Add(null);
            }
            log($"7. Appended {output.Count} output items and {toolResults.Count} tool results; " +
                $"context has {context.Count} items",
                context.ToJsonString(Readable));
            ReportContext();

            // 8. A response with tool calls needs another request so the model can read the
            //    results. A response without any is the final answer.
            if(toolResults.Count > 0) {
                log($"8. {toolResults.Count} tool call(s), so the results go back to the model",
                    null);
                continue;
            }

            // 9. Return the final response: the text parts of its message items.
            var answer = new StringBuilder();
            foreach(JsonNode item in output) {
                if((string)item["type"] != "message") {
                    continue;
                }
                foreach(JsonNode part in item["content"].AsArray()) {
                    if((string)part["type"] == "output_text") {
                        answer.Append((string)part["text"]).Append('\n');
                    }
                }
            }
            log($"8-9. No tool calls, so this is the final answer ({answer.Length:N0} chars)",
                answer.ToString());
            log("9. Usage: this turn", RequestStats.DescribeLines(Stats.Turn));
            log("9. Usage: this conversation", RequestStats.DescribeLines(Stats.Conversation));
            return answer.ToString();
        }

        throw new InvalidOperationException(
            $"The model was still calling tools after {MaxRequests} requests.");
    }

    // POST a JSON body and return the entire response body. HttpClient.Send is synchronous:
    // it returns once the whole reply has arrived, which for a stream means after its last event.
    string Post(string body, out int status)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, apiUrl);
        AddHeaders(request);
        // The same id as the body's prompt_cache_key, as hax and the codex CLI send it.
        request.Headers.Add("session-id", conversationId);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        HttpResponseMessage response = http.Send(request); // throws on no connection or timeout
        status = (int)response.StatusCode;
        return new StreamReader(response.Content.ReadAsStream()).ReadToEnd();
    }

    // GET a URL and return the entire response body. A model list is small, so this gives up
    // after 30 seconds rather than the ten minutes a model's answer may take.
    string Get(string url, out int status)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        AddHeaders(request);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        HttpResponseMessage response = http.Send(request, timeout.Token);
        status = (int)response.StatusCode;
        return new StreamReader(response.Content.ReadAsStream()).ReadToEnd();
    }

    // The headers hax sends to the Codex endpoint (codex_auth_headers in
    // src/providers/codex_auth.c, plus the codex entry in src/providers/registry.c). They hold
    // the login, so they are never logged.
    void AddHeaders(HttpRequestMessage request)
    {
        request.Headers.Add("Authorization", "Bearer " + accessToken);
        request.Headers.Add("chatgpt-account-id", accountId);
        request.Headers.Add("OpenAI-Beta", "responses=experimental");
        request.Headers.Add("originator", "codex_cli_rs");
        request.Headers.Add("User-Agent", $"codex_cli_rs/{CodexClientVersion} minihax");
    }

    // Turn a buffered server-sent-event stream back into the single response object a
    // non-streaming API would have returned. Each event is a "data: {json}" line.
    // "response.output_item.done" events carry finished output items. The last
    // "response.completed" (or failed/incomplete) event carries the response's status, its
    // settings and its token usage. Every other event is an incremental piece of an item that
    // a done event repeats in full, reasoning summary text included.
    static JsonNode SseToResponse(string sse)
    {
        var output = new JsonArray();
        JsonNode response = null;
        foreach(string line in sse.Split('\n')) {
            if(!line.StartsWith("data: {")) {
                continue;
            }
            JsonNode sseEvent = JsonNode.Parse(line.Substring("data: ".Length));
            string type = (string)sseEvent["type"];
            if(type == "response.output_item.done") {
                output.Add(sseEvent["item"].DeepClone());
            } else if(type == "response.completed" || type == "response.failed" ||
                      type == "response.incomplete") {
                response = sseEvent["response"];
            }
        }
        if(response != null) {
            response["output"] = output;
        }
        return response;
    }
}
