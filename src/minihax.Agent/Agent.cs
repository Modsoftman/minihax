// SPDX-License-Identifier: MIT
//
// minihax: the smallest possible agentic coding harness, for teaching.
//
// Derived from hax, https://github.com/OleksandrChekhovskyi/hax
// Copyright (c) 2026 Oleksandr Chekhovskyi. See LICENSE.
//
// This file is the agent itself. It has no user interface code: MainForm.cs shows the
// conversation, and everything the agent does internally is reported through the log
// callback passed to the constructor.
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
// The model is reached through your ChatGPT account, not an API key. minihax borrows the
// login that the codex CLI saved in ~/.codex/auth.json and calls the endpoint the codex CLI
// uses. hax does the same for codex CLI credentials (src/providers/codex_auth.c). This
// endpoint is not publicly documented and could change.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

// The agent: the system prompt, the tools, the conversation context, and Ask(), which runs the
// agent loop for one prompt. It does all its work synchronously; the caller picks the thread.
public class Agent
{
    // Override with MINIHAX_API_URL.
    const string DefaultApiUrl = "https://chatgpt.com/backend-api/codex/responses";
    const string DefaultModel = "gpt-6-luna"; // override with MINIHAX_MODEL
    const string ReasoningEffort = "medium";
    const int MaxTurns = 20;        // guard against a model that never stops calling tools
    const int MaxReadLines = 2000;  // the read tool's caps, as in hax
    const int MaxReadChars = 100000;

    // Adapted from hax's DEFAULT_SYSTEM_PROMPT (src/agent_core.c), keeping only what fits a
    // read-only agent. Step 1 adds an Environment section and ./AGENTS.md after it. Each
    // paragraph is wrapped to fit the source width; the model reads a line break inside a
    // paragraph as a space.
    const string SystemPrompt = """
        You are minihax, a minimalist coding assistant running as a desktop app on the user's
        computer. You can read files, but you cannot edit them or run commands.

        Prefer action over explanation: when a question can be answered by reading a file, do
        so. Read several files in one response when they are independent. Be concise: no
        filler, no trailing summaries. Reference code as path:line.

        When something is ambiguous, infer from the code and pick a sensible default rather
        than stopping. If a task needs changes you cannot make, say exactly what should be
        changed.
        """;

    // The read tool's description, from hax's read tool (src/tools/read.c). It is a separate
    // constant only so it can be split across lines: a JSON string cannot hold a line break.
    const string ReadDescription =
        "Read a file from disk and return its contents in `cat -n` style: each line is " +
        "prefixed with its 1-indexed line number, a → arrow, then the line's content. The " +
        "prefix is presentation only; it is NOT part of the file on disk. Optional 1-indexed " +
        "line `offset` and `limit` slice a range; without them, the whole file is returned " +
        "(at most 2000 lines).";

    // The tool definitions as the model receives them, with ReadDescription filled in at
    // {{ReadDescription}}. "strict": false keeps optional parameters optional: in strict mode
    // the API makes every parameter required.
    const string ToolsJson = $$"""
        [{
          "type": "function",
          "name": "read",
          "description": "{{ReadDescription}}",
          "strict": false,
          "parameters": {
            "type": "object",
            "properties": {
              "path":   {"type": "string", "description": "Path to the file."},
              "offset": {"type": "integer", "minimum": 1,
                         "description": "1-indexed first line to return. Default 1."},
              "limit":  {"type": "integer", "minimum": 1,
                         "description": "Maximum number of lines to return. Default: to EOF."}
            },
            "required": ["path"]
          }
        }]
        """;

    // Indented JSON with "→" and quotes left unescaped, so logged JSON reads well.
    static readonly JsonSerializerOptions Readable = new JsonSerializerOptions {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    readonly Action<string, string> log; // (one-line summary, full detail or null)
    readonly HttpClient http;
    readonly string apiUrl;
    readonly string model;
    readonly string accessToken;
    readonly string accountId;
    readonly string systemPrompt;
    readonly JsonNode tools;
    JsonArray context = new JsonArray();

    // The system prompt and the tool definitions exactly as each request sends them, for a
    // front end to show. They are fixed once the constructor has run.
    public string Instructions => systemPrompt;
    public string ToolDefinitions { get; }

    // One part of the system prompt: its name, where its text came from, and the text.
    public record PromptPart(string Name, string Source, string Text);

    // The parts step 1 joined into Instructions, in order, so a front end can show how the
    // system prompt was put together.
    public IReadOnlyList<PromptPart> InstructionParts { get; }

    // Called with a copy of the whole context each time it changes: after steps 3 and 7, and
    // on Clear. The window uses it to show the context as it grows. Like log, it runs on the
    // thread that runs the loop; the copy means the caller can read it on any thread while
    // the loop goes on changing the original.
    public Action<JsonArray> ContextChanged { get; set; }

    // Reads the codex CLI's saved login, then does steps 1 and 2. Everything the agent does is
    // reported to log as a one-line summary and the full detail (or null). Throws if there is
    // no saved login. Tests pass the last two arguments: httpHandler answers requests in place
    // of the network, and authPath replaces the codex login file.
    public Agent(Action<string, string> log, HttpMessageHandler httpHandler = null,
                 string authPath = null)
    {
        this.log = log;
        model = Environment.GetEnvironmentVariable("MINIHAX_MODEL") ?? DefaultModel;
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

        // 1. Construct the system prompt from up to three parts, joined by blank lines: fixed
        //    guidance, facts about this machine, then project guidance from ./AGENTS.md if
        //    there is one. Each part is logged with where its text came from, then the whole.
        var parts = new List<PromptPart>();
        parts.Add(new PromptPart("Fixed guidance", "the SystemPrompt constant in Agent.cs",
                                 SystemPrompt));
        parts.Add(new PromptPart("Environment", "this machine, read at startup",
            "# Environment\n\n" +
            $"- Working directory: {Environment.CurrentDirectory}\n" +
            $"- Operating system: {RuntimeInformation.OSDescription}\n" +
            $"- Model: {model}"));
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

        // 2. Define the available tools and their schemas.
        tools = JsonNode.Parse(ToolsJson);
        ToolDefinitions = tools.ToJsonString(Readable);
        log("2. Tools defined: read", ToolDefinitions);
    }

    // Forget the conversation. The system prompt and tools stay.
    public void Clear()
    {
        context = new JsonArray();
        log("Context cleared", null);
        ReportContext();
    }

    // Hands a copy of the context to ContextChanged, if anyone is listening.
    void ReportContext()
    {
        ContextChanged?.Invoke(context.DeepClone().AsArray());
    }

    // The agent loop for one prompt: steps 3-9. It blocks until the model has answered, so
    // the window runs it on a background thread. Returns the final answer, in Markdown.
    public string Ask(string userPrompt)
    {
        // 3. Append the user prompt to the context. After earlier prompts, the context
        //    still holds that whole conversation.
        context.Add(new JsonObject {
            ["type"] = "message",
            ["role"] = "user",
            ["content"] = userPrompt,
        });
        log($"3. User prompt appended; context has {context.Count} items", userPrompt);
        ReportContext();

        for(int turn = 1; turn <= MaxTurns; turn++) {
            // 4. Submit the system prompt, the tools and the entire context. A JSON node can
            //    belong to only one parent, so the request gets copies. With store:false the
            //    server keeps nothing between requests, so the encrypted reasoning it returns
            //    has to be sent back for the model to keep its chain of thought across tool
            //    calls. The Codex endpoint only streams, so stream must be true; Post() still
            //    waits for the complete reply.
            var request = new JsonObject {
                ["model"] = model,
                ["instructions"] = systemPrompt,
                ["input"] = context.DeepClone(),
                ["tools"] = tools.DeepClone(),
                ["tool_choice"] = "auto",
                ["store"] = false,
                ["stream"] = true,
                ["reasoning"] = new JsonObject { ["effort"] = ReasoningEffort },
                ["include"] = new JsonArray("reasoning.encrypted_content"),
                ["text"] = new JsonObject { ["verbosity"] = "low" },
            };
            string requestBody = request.ToJsonString(Readable);
            log($"4. Turn {turn}: sending request ({requestBody.Length:N0} chars)", requestBody);
            string responseBody = Post(requestBody, out int status);
            log($"5. HTTP {status}: received {responseBody.Length:N0} chars", responseBody);

            // 5. Receive and process the response. Its "output" array holds the items the
            //    model produced: "reasoning", "message" (text) and "function_call" (tool requests).
            JsonNode response = status == 200 ? SseToResponse(responseBody) : null;
            if((string)response?["status"] != "completed") {
                throw new InvalidOperationException(status == 401
                    ? "The ChatGPT login has expired. Run `codex` to refresh it."
                    : $"The request failed (HTTP {status}). The log has the full response.");
            }
            JsonArray output = response["output"].AsArray();

            var toolResults = new List<JsonObject>();
            foreach(JsonNode outputItem in output) {
                // 7. Append each output item to the context as it is. Item ids refer to
                //    server-side storage, which store:false turned off, so drop them.
                JsonObject item = outputItem.DeepClone().AsObject();
                item.Remove("id");
                context.Add(item);
                log($"5. Output item: {(string)item["type"]}", item.ToJsonString(Readable));

                // 6. Execute each requested tool call.
                if((string)item["type"] != "function_call") {
                    continue;
                }
                string name = (string)item["name"];
                string arguments = (string)item["arguments"];
                string result = name == "read" ? ToolRead(arguments) : "error: unknown tool";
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
            }
            log($"7. Appended {output.Count} output items and {toolResults.Count} tool results; " +
                $"context has {context.Count} items",
                context.ToJsonString(Readable));
            ReportContext();

            // 8. A response with tool calls needs another turn so the model can read the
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
            return answer.ToString();
        }

        throw new InvalidOperationException(
            $"The model was still calling tools after {MaxTurns} turns.");
    }

    // The read tool. Takes the model's JSON arguments and returns the text the model sees.
    // Errors are returned as text too: the model reads them and can try something else.
    static string ToolRead(string argumentsJson)
    {
        string path = null;
        try {
            JsonNode args = JsonNode.Parse(argumentsJson);
            path = (string)args["path"];
            int offset = (int?)args["offset"] ?? 1;
            int limit = (int?)args["limit"] ?? MaxReadLines;
            if(path == null) {
                return "missing 'path' argument";
            }
            if(offset < 1) {
                offset = 1;
            }
            if(limit < 1 || limit > MaxReadLines) {
                limit = MaxReadLines;
            }

            var text = new StringBuilder();
            int number = 0;
            int shown = 0;
            foreach(string line in File.ReadLines(path)) {
                number++;
                if(number < offset) {
                    continue;
                }
                if(shown == limit || text.Length > MaxReadChars) {
                    text.Append($"\n[stopped at line {number - 1}; the file has more, " +
                                "so pass offset/limit to read more]");
                    break;
                }
                text.Append($"{number,6}→{line}\n");
                shown++;
            }
            if(number == 0) {
                return "(empty file)";
            }
            if(shown == 0) {
                return $"(file has {number} lines; offset {offset} is past the end)";
            }
            return text.ToString();
        } catch(Exception e) {
            return $"error reading {path}: {e.Message}";
        }
    }

    // POST a JSON body and return the entire response body. HttpClient.Send is synchronous:
    // it returns once the whole reply has arrived, which for a stream means after its last event.
    string Post(string body, out int status)
    {
        // The headers hax sends to the Codex endpoint (codex_auth_headers in
        // src/providers/codex_auth.c, plus the codex entry in src/providers/registry.c).
        var request = new HttpRequestMessage(HttpMethod.Post, apiUrl);
        request.Headers.Add("Authorization", "Bearer " + accessToken);
        request.Headers.Add("chatgpt-account-id", accountId);
        request.Headers.Add("OpenAI-Beta", "responses=experimental");
        request.Headers.Add("originator", "codex_cli_rs");
        request.Headers.Add("User-Agent", "codex_cli_rs/0.144.1 minihax");
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        HttpResponseMessage response = http.Send(request); // throws on no connection or timeout
        status = (int)response.StatusCode;
        return new StreamReader(response.Content.ReadAsStream()).ReadToEnd();
    }

    // Turn a buffered server-sent-event stream back into the single response object a
    // non-streaming API would have returned. Each event is a "data: {json}" line.
    // "response.output_item.done" events carry finished output items. The last
    // "response.completed" (or failed/incomplete) event carries the response's status. Every
    // other event is an incremental piece of an item that a done event repeats in full.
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
