// SPDX-License-Identifier: MIT
//
// minihax: a small agentic coding harness, for teaching.
//
// Derived from hax, https://github.com/OleksandrChekhovskyi/hax
// Copyright (c) 2026 Oleksandr Chekhovskyi. See LICENSE.
//
// This file is the agent itself. It has no user interface code. Everything the agent does
// internally is reported through the log callback passed to the constructor.
//
// The constructor does steps 1 and 2 (Clear does 1 again), and Ask() is the loop for one prompt:
//   1. construct the system prompt       6. execute the requested tool calls
//   2. define the tools                  7. append the response and tool results to the context
//   3. append the user prompt            8. repeat until a response has no tool calls
//   4. submit the context to the LLM     9. return the final response
//   5. receive and process the response
//
// The variable "context" is a single JSON array. It is the essential input of a request in
// the OpenAI Responses format, which the Codex endpoint (chatgpt.com/backend-api/codex/responses)
// accepts. The server stores nothing (store:false), so the conversation exists only in this
// process. A second prompt is simply another user message appended to the same array, which is all
// "chat memory" is.
//
// One prompt is one "turn". A turn makes one request to the model, then another after each
// response that asks for tools, so a turn may be several requests.
//
// The agent leaves the details to these helpers:
//   SystemContext.cs         what goes into the system prompt, and which of its parts are sent
//   McpServerConnections.cs  the MCP servers in ~/.minihax/mcp.json , connected before step 1,
//                            so that what they say goes into steps 1 and 2
//   Memories.cs              facts kept for later conversations, in ~/.minihax/memories: step 1
//                            puts their index in the Memory part, and the memory tools in the
//                            toolbox read and change them
//   Toolbox.cs               every tool offered: minihax's own (the Tools folder), then the MCP
//                            servers', then the memory tools; step 6 runs any of them by name
//   ModelSettings.cs         which model is used, and how it reasons
//   Usage.cs                 the token counts of each request, which Cost.cs prices
//   CodexClient.cs           how a request reaches the model, with the codex CLI's login

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;


// AGENT
// The agent: the system prompt, the tools, the conversation context, and Ask(), which runs the
// agent loop for one prompt. It does all its work synchronously; the caller picks the thread.
// Dispose ends any MCP servers it started.
//
public class Agent: IDisposable {
    const int MaxRequests = 20; // guard against a model that never stops calling tools

    // All logging is sent here
    // (one-line summary, full detail or null)
    readonly Logger log;

    // Called with a copy of the whole context each time it changes: after steps 3 and 7, and
    // on Clear, along with where each item belongs (see places). The window uses it to show
    // the context as it grows. The copies mean the caller can read them on any thread while the
    // loop goes on changing the originals.
    public Action<JsonArray, IReadOnlyList<ItemPlace>> ContextChanged { get; set; }

    // Called with each server-sent event of a reply as soon as it arrives, while step 4 waits
    // for the rest, so the window can show the model's reply as it is written. The agent does
    // not look at these: step 5 works from the whole reply. Runs on the loop's thread.
    public Action<JsonNode> StreamEvent { get; set; }

    // Holds the login and endpoint to communicate with the OpenAI codex server
    readonly CodexClient codex;

    // Which parts of the system context requests send, and what each part holds. Change them
    // with IncludePart.
    public SystemContext SystemContext { get; }

    // The MCP servers in ~/.minihax/mcp.json, in its order, each connected or with
    // the reason it is not. Their tools are in every request, after minihax's own.
    public McpServerConnections McpServers { get; }

    // A Toolbox holds all the tools that may potentially be sent.
    // The ones actually sent depend on a selector kept in SystemContext.
    readonly Toolbox toolbox;

    // This property is the JSON definitions of the tools as required by the codex API
    // (tools may be included or omitted)
    public string ToolDefinitions =>
        toolbox.Definitions(SystemContext.Offers).ToJsonString(Json.Readable);

    // True if requests offer any tools. With none, the model can only answer from what it
    // already has.
    public bool SendsTools => toolbox.Definitions(SystemContext.Offers).Count > 0;

    // The components of a request to the model are the system prompt (Instructions), the
    // definitions of the tools offered (ToolDefinitions), and this, the ongoing conversation.
    JsonArray context;

    // True once a prompt has been added, until Clear.
    public bool HasConversation => context.Count > 0;

    // A random name for this conversation. Every request sends it, so the server knows which
    // requests share a prefix and can serve that prefix from its prompt cache. Without it the
    // endpoint makes up a new key for each request, and nothing is ever found in the cache.
    // Clear picks a new one.
    string conversationId;

    // A type and accompanying array. places[i] is where context[i] belongs.
    // It is never sent; it exists only to show. This defines where an item of the context
    // belongs in the conversation: the turn it was added in, and the request, numbered
    // from 1 for the whole conversation. A prompt or a tool result belongs to the request
    // that first sends it, an output item to the request that returned it.
    public record ItemPlace(int Turn, int Request);
    List<ItemPlace> places;

    // The parts of the system prompt, in order, as step 1 built them; Instructions, below,
    // just joins them with blank lines. This is a snapshot, kept for the whole conversation:
    // the parts read files that can change during the conversation, as the memory index does
    // on every save_memory, and the prompt must stay the same for the prompt cache.
    // Only step 1 makes a new one.
    public IReadOnlyList<PromptPart> InstructionParts { get; private set; }

    // A dynamic view onto InstructionParts that joins the parts that are included at time of
    // access as text.
    public string Instructions => string.Join("\n\n", InstructionParts.Select(part => part.Text));

    // The model and its reasoning settings, which each request is made with, and the
    // endpoint's catalog of models they are checked against. Initialized below.
    public ModelSettings Settings { get; }

    // The token counts and timing of each request, for the current turn and the conversation.
    // Initialized below, cleared by Clear.
    public UsageTotals Stats { get; }


    // CONSTRUCTOR
    // Reads the codex CLI's saved login, fetches the model catalog, connects to the MCP
    // servers, then does steps 1 and 2. Everything the agent does is reported to "log", as a
    // one-line summary and the full detail (or null). Only the tests pass the last two:
    // "httpHandler" answers requests in place of the network, the MCP servers' as well as the
    // model's, and "authPath" replaces the codex login file. Throws if there is no saved login;
    // a catalog or an MCP server that cannot be had is only logged.
    //
    public Agent( Logger                 log,
                  HttpMessageHandler     httpHandler = null,
                  string                 authPath = null      ) {
        // stash the log
        this.log = log;

        // Establish an authorized connection to the OpenAI codex client app endpoint.
        // Throws if there is no login.
        codex = new CodexClient(log, httpHandler, authPath);

        // One time initialization of the object that accumulates usage as we go.
        Stats = new UsageTotals();

        // The model settings, which fetch the endpoint's model catalog: which efforts each
        // model accepts, and each model's guidance, which step 1 may use. minihax works
        // without it, so a failure is only logged; Settings.AvailableModels is then null.
        Settings = new ModelSettings(log, codex);

        // ~/.minihax, with the default mcp.json if it has none, so a first run already has
        // the default servers.
        MinihaxHome.EnsureCreated(log);

        // Connect to the MCP servers first: their instructions are part of the system prompt,
        // and their tools are added in step 2. This can take a while, since a server may have
        // to be started or reached over the network, so the window does it in the background.
        McpServers = McpServerConnections.ConnectAll(log, httpHandler);

        // Initialize the system prompt. This also finds this machine's public IP address, which
        // means a web request.
        SystemContext = new SystemContext(log, Settings, McpServers, httpHandler);

        // Begin a new conversation (same call as for a /clear).
        // Step 1, setting up the system prompt, occurs in there
        StartConversation();

        // 2. Define the available tools and their schemas. Each of minihax's own tools is a
        //    class of its own in the Tools folder, and the toolbox finds them all; then come
        //    the MCP servers' tools. The toolbox runs any of them by name in step 6.
        toolbox = new Toolbox(log, McpServers.Tools);
    }


    // START CONVERSATION
    // Starts a conversation: empty, with a new id and no requests counted, and with step 1 run
    // so that it sees the memory index as it is now. The constructor starts the first one;
    // Clear each one after.
    //
    void StartConversation() {
        context = new JsonArray();
        places = new List<ItemPlace>();
        conversationId = Guid.NewGuid().ToString();
        Stats.Clear();
        BuildSystemPrompt(); // step 1
    }


    // CLEAR
    // Forget the conversation and its statistics. Tools and settings stay; step 1 runs again.
    //
    public void Clear() {
        log("Context cleared");
        StartConversation();
        ReportContext();
    }


    // BUILD SYSTEM PROMPT
    // 1. Construct the system prompt: the parts SystemContext.Build makes, each logged there,
    //    joined by blank lines. A part left out with IncludePart is logged as omitted instead.
    //    Done only between conversations: by the constructor, by SetModel because Environment
    //    names the model (and Model guidance is the model's), and by Clear so that a new
    //    conversation reads the index afresh.
    //
    void BuildSystemPrompt() {
        InstructionParts = SystemContext.Build(conversationId);
        string prompt = Instructions;
        log($"1. System prompt built from {InstructionParts.Count} parts, joined by blank " +
            $"lines ({prompt.Length:N0} chars)", prompt);
    }


    // ASK
    // The agent loop for one prompt, "userPrompt": steps 3-9. It blocks until the model has
    // answered, so the window runs it on a background thread. Returns the final answer, in
    // Markdown. Throws if a request cannot be sent or fails, or if the model is still calling
    // tools after MaxRequests requests.
    //
    public string Ask(string userPrompt) {
        Stats.StartTurn();

        // 3. Append the user prompt to the context. After earlier prompts, the context
        //    still holds that whole conversation. It is first sent by the next request.
        JsonObject jPrompt = new JsonObject {
                                 ["type"] = "message",
                                 ["role"] = "user",
                                 ["content"] = userPrompt };
        AddToContext(jPrompt, Stats.Conversation.Count+1);
        log($"3. User prompt appended; context has {context.Count} items", userPrompt);
        ReportContext();

        // Steps 4-8, once per request, until a response has no tool calls. A model could go
        // on calling tools for ever, so there are at most MaxRequests requests.
        JsonArray output = null;
        List<JsonObject> toolResults = null;
        for(int requestNumber = 1; requestNumber <= MaxRequests; requestNumber++) {
            // 4. Construct and then submit the system prompt, the tools and the entire context, and
            // 5. receive the response, pieced together from the stream.
            string requestBody = BuildRequest();
            JsonNode response = Submit(requestBody, requestNumber, out double seconds);

            // 5. Process the response. Its "output" array holds the items the model produced:
            //    "reasoning", "message" (text) and "function_call" (tool requests).
            output = response["output"].AsArray();
            RecordUsage(response, output, seconds);
            LogOutput(output);

            // 6. Execute each tool call the response asked for.
            toolResults = RunToolCalls(output);

            // 7. Append the response's output items, then the tool results, to the context.
            AppendOutputAndResults(output, toolResults);

            // 8. Repeat until a response has no tool calls. One with tool calls needs another
            //    request so the model can read the results; one without is the final answer.
            if(toolResults.Count == 0) break;
            log($"8. {toolResults.Count} tool call(s), so the results go back to the model");
        }

        // The loop ended in one of two ways: a response with no tool calls (the break), or
        // MaxRequests requests that all called tools.
        if(toolResults.Count > 0) {
            string stopped = $"The model was still calling tools after {MaxRequests} requests.";
            log($"8. {stopped} The turn stops without a final answer.");
            throw new InvalidOperationException(stopped);
        }

        // 9. Return the final response.
        string answer = FinalAnswer(output);
        log($"8-9. No tool calls, so this is the final answer ({answer.Length:N0} chars)", answer);
        log("9. Usage: this turn", RequestStats.DescribeLines(Stats.Turn));
        log("9. Usage: this conversation", RequestStats.DescribeLines(Stats.Conversation));
        return answer;
    }


    // BUILD REQUEST
    // 4. The body of the next request: the model, the system prompt, the tools and a copy of
    //    the whole context. A JSON node can belong to only one parent, so the request gets a
    //    copy of the context; the tool definitions are built afresh for it. With store:false
    //    the server keeps nothing between requests, so the encrypted reasoning it returns has
    //    to be sent back for the model to keep its chain of thought across tool calls. The
    //    Codex endpoint only streams, so stream must be true. Returns the body as JSON text.
    //
    string BuildRequest() {
        // What every request sends.
        var request = new JsonObject {
            ["model"]            = Settings.Model,
            ["instructions"]     = Instructions,
            ["input"]            = context.DeepClone(),
            ["store"]            = false,
            ["stream"]           = true,
            ["prompt_cache_key"] = conversationId,
            ["include"]          = new JsonArray("reasoning.encrypted_content"),
            ["text"]             = new JsonObject { ["verbosity"] = "low" },
        };

        // With every tool left out, the request offers no tools at all.
        JsonArray tools = toolbox.Definitions(SystemContext.Offers);
        if(tools.Count > 0) {
            request["tools"] = tools;
            request["tool_choice"] = "auto";
        }

        // How hard the model thinks, and whether it writes a readable summary of that
        // thinking (ModelSettings.cs). With both left at the model's defaults, there is no
        // "reasoning" object at all.
        JsonObject reasoning = Settings.Reasoning();
        if(reasoning != null) request["reasoning"] = reasoning;

        return request.ToJsonString(Json.Readable);
    }


    // SUBMIT
    // 4. Send the request, and 5. receive the response. Sends "requestBody", the JSON that
    //    BuildRequest made, as request number "requestNumber" of this turn, and sets "seconds"
    //    to how long the reply took. codex.Post() hands each event to StreamEvent as it comes,
    //    but still waits for the complete reply, which SseToResponse pieces back together.
    //    Returns that response. Throws if the request cannot be sent or the response did not
    //    complete.
    //
    JsonNode Submit(string requestBody, int requestNumber, out double seconds) {
        log($"4. Request {requestNumber}: sending {requestBody.Length:N0} chars to " +
            $"{Settings.Model}; asking for {Settings.Requested}", requestBody);

        var clock = Stopwatch.StartNew();
        string responseBody = codex.Post(requestBody, conversationId, StreamEvent, out int status);
        seconds = clock.Elapsed.TotalSeconds;

        log($"5. HTTP {status}: received {responseBody.Length:N0} chars in {seconds:0.0} s",
            responseBody);

        JsonNode response = (status==200) ? CodexClient.SseToResponse(responseBody) : null ;
        if(response != null) {
            log($"5. Response {(string)response["status"]}, assembled from the stream",
                response.ToJsonString(Json.Readable));
        }

        if( (string)response?["status"] != "completed" ) {
            throw new InvalidOperationException(status == 401
                ? CodexClient.LoginExpired
                : $"The request failed (HTTP {status}). The log has the full response.");
        }

        return response;
    }


    // RECORD USAGE
    // 5. Log the reasoning settings and the token counts of "response", and add them to
    //    Stats. "output" is the response's output items, whose tool calls are counted, and
    //    "seconds" how long the reply took.
    //
    void RecordUsage(JsonNode response, JsonArray output, double seconds) {
        // What was asked for and what the server says it used are logged side by side:
        // they can differ, as when effort was left out and the model chose its own.
        log($"5. Reasoning: {Settings.Compare(response)}");

        // The token counts the API reports, and what minihax measured itself (Usage.cs).
        var stats = new RequestStats(
            Usage.FromResponse(response), seconds,
            output.Count(item => (string)item["type"] == "function_call"));

        long? written = Stats.Add(stats, Settings.Model); // which also prices it (Cost.cs)

        // The log line says only what the figures are for; its detail has them, one to a
        // line, then the usage object as the API sent it.
        log("5. Usage: this request",
            RequestStats.DescribeLines(new[] { stats }) + "\n\nAs the API sent it:\n" +
            (response["usage"]?.ToJsonString(Json.Readable) ?? "none"));

        if(written != null) {
            log($"5. Cache writes inferred: request {Stats.Conversation.Count - 1} wrote " +
                $"at least {written:N0} tokens, which this request read back; the API " +
                "reported 0");
        }
    }


    // LOG OUTPUT
    // 5. Log each item in "output", the items the model produced, with its JSON as the detail.
    //
    void LogOutput(JsonArray output) {
        foreach(JsonNode item in output) {
            log($"5. Output item: {ModelSettings.DescribeItem(item.AsObject())}",
                item.ToJsonString(Json.Readable));
        }
    }


    // RUN TOOL CALLS
    // 6. Execute each tool call among "output", the response's output items, in order.
    //    Returns their results, one function_call_output item for each call.
    //
    List<JsonObject> RunToolCalls(JsonArray output) {
        var toolResults = new List<JsonObject>();
        foreach(JsonNode item in output) {
            if((string)item["type"] == "function_call") {
                toolResults.Add(RunToolCall(item));
            }
        }
        return toolResults;
    }


    // RUN TOOL CALL
    // 6. Execute "call", one function_call item the model returned, and log it. A tool's
    //    failure comes back as text for the model to read, so this does not throw. Returns the
    //    result as a function_call_output item, linked to its call by call_id.
    //
    JsonObject RunToolCall(JsonNode call) {
        string name      = (string)call["name"];
        string arguments = (string)call["arguments"];
        string result    = toolbox.Execute(name, arguments);

        log($"6. Ran {name} {arguments}: {result.Length:N0} chars", result);

        return new JsonObject {
            ["type"]    = "function_call_output",
            ["call_id"] = (string)call["call_id"],
            ["output"]  = result,
        };
    }


    // APPEND OUTPUT AND RESULTS
    // 7. Append each item in "output" to the context as it is, then each of "toolResults". An
    //    output item belongs to the request that returned it; a tool result is first sent by
    //    the next request.
    //
    void AppendOutputAndResults(JsonArray output, List<JsonObject> toolResults) {
        foreach(JsonNode outputItem in output) {
            // Item ids refer to server-side storage, which store:false turned off, so drop them.
            JsonObject item = outputItem.DeepClone().AsObject();
            item.Remove("id");
            AddToContext(item, Stats.Conversation.Count);
        }

        foreach(JsonObject toolResult in toolResults) {
            AddToContext(toolResult, Stats.Conversation.Count+1);
        }

        log($"7. Appended {output.Count} output items and {toolResults.Count} tool results; " +
            $"context has {context.Count} items",
            context.ToJsonString(Json.Readable));

        ReportContext();
    }


    // FINAL ANSWER
    // 9. Returns the final answer: the text parts of the message items in "output", the last
    //    response's output items, one after another.
    //
    static string FinalAnswer(JsonArray output) {
        var answer = new StringBuilder();
        foreach(JsonNode item in output) {
            if((string)item["type"] != "message") continue;

            foreach(JsonNode part in item["content"].AsArray()) {
                if((string)part["type"] == "output_text") {
                    answer.Append((string)part["text"]).Append('\n');
                }
            }
        }

        return answer.ToString();
    }


    // ADD TO CONTEXT
    // Adds "item" to the context, and where it belongs to places: this turn, and "request",
    // the number of the request that first sends it or returned it.
    //
    void AddToContext(JsonNode item, int request) {
        context.Add(item);
        places.Add(new ItemPlace(Stats.TurnNumber, request));
    }


    // INCLUDE PART
    // Puts "name", one of SystemContext.PartNames, in every request if "included" is true, or
    // leaves it out. Only between conversations, like SetModel: the prompt cache, and a fair
    // experiment, need what is sent to stay the same for a whole conversation. Builds the
    // system prompt again, and logs the tool definitions if the part is one of the three that
    // decide which tools are offered. Throws if there is no such part, if a conversation has
    // started, or if the part cannot be included with the current model.
    //
    public void IncludePart(string name, bool included) {
        if(!SystemContext.Include(name, included, HasConversation)) return;

        // Three of the parts also decide which tools requests offer (SystemContext.Offers), so
        // including or leaving out one of them is also a change to step 2.
        string tools = name switch {
            SystemContext.ToolDefinitionsPart => "minihax's read-only tools",
            SystemContext.McpToolsPart        => "the MCP servers' tools",
            SystemContext.MemoryPart          => "the memory tools",
            _                                 => null,   // the other parts hold no tools
        };

        if(tools != null) {
            log($"2. {name} {(included ? "included" : "omitted")}: requests " +
                $"{(included ? "offer" : "leave out")} {tools}", ToolDefinitions);
        }

        BuildSystemPrompt();
    }


    // SET MODEL
    // Switch to the model "id". Only between conversations: a conversation's encrypted
    // reasoning was written by its model and is resent with every request, and another model
    // cannot read it. It also keeps an experiment fair, since each conversation then has one
    // model throughout. Any id is accepted; the endpoint says whether it knows it on the next
    // request. Builds the system prompt again, because it names the model. Throws if "id" is
    // empty, or if it is a different model and a conversation has started.
    //
    public void SetModel(string id) {
        id = id?.Trim() ?? "";
        if(id.Length == 0) throw new ArgumentException("Give a model id.");
        if(id == Settings.Model) return; // nothing changes, so the conversation can stay
        if(HasConversation) throw new InvalidOperationException(
                "Changing the model starts a new conversation. Clear this one first (/clear)."
                );
        Settings.SetModel(id);
        BuildSystemPrompt();
    }


    // REPORT CONTEXT
    // Hands a copy of the context, and of where each item belongs, to ContextChanged above, if
    // anyone is listening.
    //
    void ReportContext()
    {
        ContextChanged?.Invoke(context.DeepClone().AsArray(), places.ToArray());
    }


    // DISPOSE
    // Ends the MCP servers minihax started, and tells HTTP servers that keep sessions that
    // this one is over. The front ends call it as they close.
    //
    public void Dispose() {
        McpServers.Dispose();
    }
}
