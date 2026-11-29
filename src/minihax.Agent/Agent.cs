// SPDX-License-Identifier: MIT
//
// minihax: the smallest possible agentic coding harness, for teaching.
//
// Derived from hax, https://github.com/OleksandrChekhovskyi/hax
// Copyright (c) 2026 Oleksandr Chekhovskyi. See LICENSE.
//
// This file is the agent itself. It has no user interface code. Everything the agent does internally is
// reported through the log callback passed to the constructor. The tools it offers the model are classes
// of their own, in the Tools folder.
//
// The constructor does steps 1 and 2 (Clear does 1 again), and Ask() is the loop for one prompt:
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
// the token counts of each request are tallied in Usage.cs. How a request reaches the model,
// with the codex CLI's login, is CodexClient.cs.
//
// Besides its own tools, the agent can offer the model the tools of MCP servers, listed in
// .minihax/mcp.json (the Mcp folder). It connects to them before step 1, so that what they
// say goes into steps 1 and 2. To the loop an MCP tool is a tool like any other.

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

// The agent: the system prompt, the tools, the conversation context, and Ask(), which runs the
// agent loop for one prompt. It does all its work synchronously; the caller picks the thread.
// Dispose ends any MCP servers it started.
public class Agent : IDisposable
{
    const int MaxRequests = 20; // guard against a model that never stops calling tools

    // Adapted from hax's DEFAULT_SYSTEM_PROMPT (src/agent_core.c), keeping only what fits a
    // read-only agent. Step 1 adds Environment, ./AGENTS.md and project memory after it. Each
    // paragraph is wrapped to fit the source width; the model reads a line break inside a
    // paragraph as a space.
    const string SystemPrompt = """
        You are minihax, a minimalist coding assistant running as a desktop app on the user's
        computer. You can list folders, find files by name, search their contents and read
        them, but you cannot edit files or run commands.

        Prefer action over explanation: when a question can be answered by reading a file, do
        so. Use tools to find files and to find where something is, rather than reading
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
    readonly CodexClient codex; // the login and the endpoint
    readonly Toolbox toolbox;
    readonly List<McpServer> mcpServers; // from .minihax/mcp.json, connected or not
    JsonArray tools; // the definitions of the tools offered, as each request sends them
    string systemPrompt;
    JsonArray context = new JsonArray();

    // A random name for this conversation. Every request sends it, so the server knows which
    // requests share a prefix and can serve that prefix from its prompt cache. Without it the
    // endpoint makes up a new key for each request, and nothing is ever found in the cache.
    // Clear picks a new one.
    string conversationId = Guid.NewGuid().ToString();

    // Where an item of the context belongs in the conversation: the turn it was added in, and
    // the request, numbered from 1 for the whole conversation as the usage figures are. A
    // prompt or a tool result belongs to the request that first sends it, an output item to
    // the request that returned it.
    public record ItemPlace(int Turn, int Request);

    // places[i] is where context[i] belongs. It is never sent; it exists only to show.
    List<ItemPlace> places = new List<ItemPlace>();

    // The system prompt and the tool definitions exactly as each request sends them, for a
    // front end to show. The system prompt names the model and holds the memory index, so
    // SetModel and Clear build it again. Which tools are offered follows the System Context
    // parts, so IncludePart can change both.
    public string Instructions => systemPrompt;
    public string ToolDefinitions { get; private set; }

    // One part of the system prompt: its name, where its text came from, and the text.
    public record PromptPart(string Name, string Source, string Text);

    // The parts step 1 joined into Instructions, in order, so a front end can show how the
    // system prompt was put together.
    public IReadOnlyList<PromptPart> InstructionParts { get; private set; }

    // The seven parts of what the scaffold sends with every request besides the conversation:
    // five that step 1 can put in the system prompt, MCP Tools, then the tool definitions of
    // step 2. MCP Tools is everything from the MCP servers: their instructions, a part of
    // the system prompt, and their tools' definitions. Local Tools is minihax's own
    // tools. Each can be left out, to see what the model does without it. A part left out of
    // a request is simply not there: the model cannot tell it was ever meant to be.
    //
    // Fixed guidance is minihax's own (SystemPrompt); Model guidance is the guidance the
    // catalog gives for the current model, written for the codex CLI. At most one of the two
    // is included. Model guidance starts left out, and needs a model the catalog has guidance
    // for (IsPartAvailable).
    public const string FixedGuidance = "Fixed guidance";
    public const string ModelGuidance = "Model guidance";
    public const string EnvironmentPart = "Environment";
    public const string ProjectContext = "Project Context";
    public const string ProjectMemory = "Project Memory";
    public const string McpToolsPart = "MCP Tools";
    public const string ToolDefinitionsPart = "Local Tools";
    public static readonly IReadOnlyList<string> PartNames = new[] {
        FixedGuidance, ModelGuidance, EnvironmentPart, ProjectContext, ProjectMemory,
        McpToolsPart, ToolDefinitionsPart,
    };
    readonly HashSet<string> omittedParts = new HashSet<string> { ModelGuidance };

    public bool IsPartIncluded(string name) => !omittedParts.Contains(name);

    // Whether a part can be included now. Only Model guidance can be unavailable: when there
    // is no catalog, or it has no guidance for the current model.
    public bool IsPartAvailable(string name) =>
        name != ModelGuidance || Settings.ModelInfo?.BaseInstructions != null;

    // True if requests offer any tools. With none, the model can only answer from what it
    // already has.
    public bool SendsTools => tools.Count > 0;

    // Whether requests offer this tool: an MCP server's while MCP Tools is included,
    // minihax's own while Local Tools is.
    bool IsOffered(Tool tool) =>
        IsPartIncluded(tool is McpTool ? McpToolsPart : ToolDefinitionsPart);

    // Called with a copy of the whole context each time it changes: after steps 3 and 7, and
    // on Clear, along with where each item belongs (see places). The window uses it to show
    // the context as it grows. Like log, it runs on the thread that runs the loop; the copies
    // mean the caller can read them on any thread while the loop goes on changing the
    // originals.
    public Action<JsonArray, IReadOnlyList<ItemPlace>> ContextChanged { get; set; }

    // Called with each server-sent event of a reply as soon as it arrives, while step 4 waits
    // for the rest, so the window can show the model's reply as it is written. The agent does
    // not look at these: step 5 works from the whole reply. Runs on the loop's thread.
    public Action<JsonNode> StreamEvent { get; set; }

    // The model and its reasoning settings, which each request is made with, and the
    // endpoint's catalog of models they are checked against.
    public ModelSettings Settings { get; }

    // The token counts and timing of each request, for the current turn and the conversation.
    public UsageTotals Stats { get; } = new UsageTotals();

    // The MCP servers in .minihax/mcp.json, in its order, each connected or with the reason it
    // is not. Their tools are in every request, after minihax's own.
    public IReadOnlyList<McpServer> McpServers => mcpServers;

    // True once a prompt has been added, until Clear.
    public bool HasConversation => context.Count > 0;

    // Puts one of PartNames in every request, or leaves it out. Only between conversations,
    // like SetModel: the prompt cache, and a fair experiment, need what is sent to stay the
    // same for a whole conversation. Including one guidance part leaves the other out. Builds
    // the system prompt again.
    public void IncludePart(string name, bool included)
    {
        if(!PartNames.Contains(name)) {
            throw new ArgumentException($"There is no part called {name}.");
        }
        if(IsPartIncluded(name) == included) {
            return;
        }
        if(HasConversation) {
            throw new InvalidOperationException(
                "Changing the system context starts a new conversation. Clear this one first.");
        }
        if(included && !IsPartAvailable(name)) {
            throw new InvalidOperationException(
                $"The model catalog has no guidance for {Settings.Model}.");
        }
        if(included) {
            omittedParts.Remove(name);
            if(name == FixedGuidance) {
                omittedParts.Add(ModelGuidance);
            } else if(name == ModelGuidance) {
                omittedParts.Add(FixedGuidance);
            }
        } else {
            omittedParts.Add(name);
        }
        if(name == ToolDefinitionsPart || name == McpToolsPart) {
            string which = name == McpToolsPart ? "the MCP servers' tools" : "minihax's own tools";
            DefineTools();
            log($"2. {name} {(included ? "included" : "omitted")}: requests " +
                $"{(included ? "offer" : "leave out")} {which}", ToolDefinitions);
        }
        BuildSystemPrompt();
    }

    // Reads the codex CLI's saved login, connects to the MCP servers, then does steps 1 and 2.
    // Everything the agent does is reported to log as a one-line summary and the full detail
    // (or null). Throws if there is no saved login; an MCP server that cannot be reached is
    // only logged. Tests pass the last two arguments: httpHandler answers requests in place
    // of the network, the MCP servers' as well as the model's, and authPath replaces the codex
    // login file.
    public Agent(Action<string, string> log, HttpMessageHandler httpHandler = null,
                 string authPath = null)
    {
        this.log = log;
        Settings = new ModelSettings(log);
        codex = new CodexClient(httpHandler, authPath); // throws if there is no login
        log($"Credentials read from {codex.AuthPath}; requests go to {codex.ApiUrl}", null);

        // Connect to the MCP servers first: their instructions are part of the system prompt,
        // and their tools are added in step 2. This can take a while, since a server may have
        // to be started or reached over the network, so the window does it in the background.
        mcpServers = McpServer.ConnectAll(log, httpHandler);

        BuildSystemPrompt(); // step 1

        // 2. Define the available tools and their schemas. Each of minihax's own tools is a
        //    class of its own in the Tools folder, and the toolbox finds them all; then come
        //    the MCP servers' tools. The toolbox runs any of them by name in step 6.
        toolbox = new Toolbox(mcpServers.SelectMany(server => server.Tools));
        DefineTools();
        log("2. Tools defined: " + string.Join(", ", toolbox.Names), ToolDefinitions);
    }

    // The definitions requests send: those of the tools IsOffered allows.
    void DefineTools()
    {
        tools = toolbox.Definitions(IsOffered);
        ToolDefinitions = tools.ToJsonString(Readable);
    }

    // Time zone tools want IANA names (America/Los_Angeles). On Windows the local zone's Id is
    // a Windows one (Pacific Standard Time), so it is converted; if there is no IANA name, the
    // display name is given instead, such as (UTC-08:00) Pacific Time (US & Canada).
    static string IanaTimeZone()
    {
        TimeZoneInfo zone = TimeZoneInfo.Local;
        if(zone.HasIanaId) {
            return zone.Id;
        }
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out string iana)
            ? iana : zone.DisplayName;
    }

    // 1. Construct the system prompt from up to five parts, joined by blank lines: guidance
    //    (minihax's fixed guidance, or the model's own from the catalog), facts about this
    //    machine, project guidance from ./AGENTS.md if there is one, the project memory index
    //    (Memories.cs), then what the MCP servers asked the model to know, if any did. Each
    //    part is logged, then the whole.
    //    A part left out with IncludePart is logged as omitted instead.
    //    Done only between conversations: by the constructor, by SetModel because Environment
    //    names the model (and Model guidance is the model's), by DiscoverModels because the
    //    catalog holds Model guidance, and by Clear so that a new conversation reads the
    //    index afresh.
    void BuildSystemPrompt()
    {
        if(IsPartIncluded(ModelGuidance) && !IsPartAvailable(ModelGuidance)) {
            omittedParts.Add(ModelGuidance);
            omittedParts.Remove(FixedGuidance);
            log($"1. Model guidance unavailable: the model catalog has none for " +
                $"{Settings.Model}, so Fixed guidance is used", null);
        }
        var parts = new List<PromptPart>();
        parts.Add(new PromptPart(FixedGuidance, "the SystemPrompt constant in Agent.cs",
                                 SystemPrompt));
        if(IsPartAvailable(ModelGuidance)) {
            parts.Add(new PromptPart(ModelGuidance,
                $"base_instructions in the model catalog's entry for {Settings.Model}",
                Settings.ModelInfo.BaseInstructions));
        }
        parts.Add(new PromptPart(EnvironmentPart, "this machine, read when the prompt is built",
            "# Environment\n\n" +
            "- Harness: minihax by Dave Penny\n" +
            $"- Working directory: {Environment.CurrentDirectory}\n" +
            $"- Operating system: {RuntimeInformation.OSDescription}\n" +
            $"- Time zone: {IanaTimeZone()}\n" +
            $"- Model: {Settings.Model}"));
        // Files in the project are named relative to the working directory, which Environment
        // gives in full, so that the prompt's lines stay short.
        const string agentsMd = "./AGENTS.md";
        if(File.Exists(agentsMd)) {
            // Coding models tend to open AGENTS.md first, so say it is already here in full.
            parts.Add(new PromptPart(ProjectContext, agentsMd,
                "# Project Context\n\n" +
                $"The full text of {agentsMd} is included below, so there is no need to read " +
                "it. Its guidance overrides the assistant defaults above.\n\n" +
                $"## {agentsMd}\n\n" +
                File.ReadAllText(agentsMd)));
        }
        // Built even when it is left out, because it also tells the memory tools which
        // conversation they save in.
        parts.Add(Memories.PromptPart(conversationId));
        // A server's instructions are text it wrote, which goes to the model unchecked, as
        // its tools' descriptions do. Claude Code does the same.
        List<McpServer> instructed =
            mcpServers.Where(server => server.Instructions != null).ToList();
        if(instructed.Count > 0) {
            parts.Add(new PromptPart(McpToolsPart,
                "replies from MCP servers",
                "# MCP Server Instructions\n\n" +
                "Tools named mcp__<server>__<tool> belong to MCP servers. These servers gave " +
                "instructions for using their tools:\n\n" +
                string.Join("\n\n", instructed.Select(server =>
                    $"## {server.Name}\n\n{server.Instructions}"))));
        }
        foreach(PromptPart part in parts) {
            if(IsPartIncluded(part.Name)) {
                log($"1. System prompt part: {part.Name}, from {part.Source} " +
                    $"({part.Text.Length:N0} chars)", part.Text);
            }
        }
        // A guidance part left out because the other one is in is not worth a line of its own.
        bool otherGuidance(string name) =>
            name == FixedGuidance ? IsPartIncluded(ModelGuidance)
            : name == ModelGuidance && IsPartIncluded(FixedGuidance);
        foreach(string name in PartNames.Where(name => name != ToolDefinitionsPart &&
                                                       !IsPartIncluded(name) &&
                                                       !otherGuidance(name))) {
            log($"1. System prompt part omitted: {name}, as the system context asks", null);
        }
        if(!File.Exists(agentsMd) && IsPartIncluded(ProjectContext)) {
            log($"1. No Project Context part: there is no {agentsMd}", null);
        }
        if(instructed.Count == 0 && IsPartIncluded(McpToolsPart)) {
            log("1. No MCP Tools part: no MCP server gave instructions", null);
        }
        parts.RemoveAll(part => !IsPartIncluded(part.Name));
        InstructionParts = parts;
        systemPrompt = string.Join("\n\n", parts.Select(part => part.Text));
        log($"1. System prompt built from {parts.Count} parts, joined by blank lines " +
            $"({systemPrompt.Length:N0} chars)", systemPrompt);
    }

    // Forget the conversation and its statistics. Tools and settings stay; step 1 runs again.
    public void Clear()
    {
        context = new JsonArray();
        places = new List<ItemPlace>();
        conversationId = Guid.NewGuid().ToString();
        Stats.Clear();
        log("Context cleared", null);
        BuildSystemPrompt(); // the new conversation sees the memory index as it is now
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
        string url = codex.ModelsUrl;
        string body;
        int status;
        try {
            body = codex.GetModels(out status);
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
                ? CodexClient.LoginExpired
                : $"Could not list the models (HTTP {status}). The log has the reply.");
        }
        Settings.UseCatalog(body);
        // The catalog holds Model guidance, if that is in use. During a conversation the
        // prompt stays as it was sent; Clear builds it again.
        if(IsPartIncluded(ModelGuidance) && !HasConversation) {
            BuildSystemPrompt();
        }
        return Settings.AvailableModels;
    }

    // Hands a copy of the context to ContextChanged, if anyone is listening.
    void ReportContext()
    {
        ContextChanged?.Invoke(context.DeepClone().AsArray(), places.ToArray());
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
        places.Add(new ItemPlace(Stats.TurnNumber, Stats.Conversation.Count + 1));
        log($"3. User prompt appended; context has {context.Count} items", userPrompt);
        ReportContext();

        for(int requestNumber = 1; requestNumber <= MaxRequests; requestNumber++) {
            // 4. Submit the system prompt, the tools and the entire context. A JSON node can
            //    belong to only one parent, so the request gets copies. With store:false the
            //    server keeps nothing between requests, so the encrypted reasoning it returns
            //    has to be sent back for the model to keep its chain of thought across tool
            //    calls. The Codex endpoint only streams, so stream must be true; codex.Post()
            //    hands each event to StreamEvent as it comes, but still waits for the complete
            //    reply.
            var request = new JsonObject {
                ["model"] = Settings.Model,
                ["instructions"] = systemPrompt,
                ["input"] = context.DeepClone(),
            };
            // With every tool left out, the request offers no tools at all.
            if(SendsTools) {
                request["tools"] = tools.DeepClone();
                request["tool_choice"] = "auto";
            }
            request["store"] = false;
            request["stream"] = true;
            request["prompt_cache_key"] = conversationId;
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
            string responseBody = codex.Post(requestBody, conversationId,
                                             StreamEvent, out int status);
            double seconds = clock.Elapsed.TotalSeconds;
            log($"5. HTTP {status}: received {responseBody.Length:N0} chars in {seconds:0.0} s",
                responseBody);

            // 5. Receive and process the response. Its "output" array holds the items the
            //    model produced: "reasoning", "message" (text) and "function_call" (tool requests).
            JsonNode response = status == 200 ? CodexClient.SseToResponse(responseBody) : null;
            if(response != null) {
                log($"5. Response {(string)response["status"]}, assembled from the stream",
                    response.ToJsonString(Readable));
            }
            if((string)response?["status"] != "completed") {
                throw new InvalidOperationException(status == 401
                    ? CodexClient.LoginExpired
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
                places.Add(new ItemPlace(Stats.TurnNumber, Stats.Conversation.Count));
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
                places.Add(new ItemPlace(Stats.TurnNumber, Stats.Conversation.Count + 1));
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

    // Ends the MCP servers minihax started, and tells HTTP servers that keep sessions that
    // this one is over. The front ends call it as they close.
    public void Dispose()
    {
        foreach(McpServer server in mcpServers) {
            server.Dispose();
        }
    }
}
