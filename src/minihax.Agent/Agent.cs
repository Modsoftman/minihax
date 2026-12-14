// SPDX-License-Identifier: MIT
// STYLE: Literate
//
// minihax: a small agentic coding harness, for teaching.
// Copyright (c) 2026 David Penny.
//
// Derived from hax, https://github.com/OleksandrChekhovskyi/hax,
// copyright (c) 2026 Oleksandr Chekhovskyi. See LICENSE.
//
// This file is the agent itself, and it is meant to be read from top to bottom.
//
// A language model only turns tokens into tokens. It remembers nothing between requests, and it
// cannot touch anything: not a file, not a network, not a clock. A harness supplies both of the
// things it lacks. It keeps the conversation and sends all of it with every request, which is
// how the model appears to remember. And when the model's reply asks for a tool to be run, the
// harness runs it and sends back the result, which is how the model appears to act. Doing that
// until the model has nothing more to ask for is the agent loop, and it has nine steps:
//
//   1. construct the system prompt       6. execute the requested tool calls
//   2. define the tools                  7. append the response and tool results to the context
//   3. append the user prompt            8. repeat 4-8 until a response has no tool calls
//   4. submit the context to the LLM     9. return the final response
//   5. receive and process the response
//
// The constructor does steps 1 and 2 (Clear() does 1 again), and Ask() does steps 3-9 for each
// prompt. The comments, the log and docs/architecture.md all use these numbers.
//
// The conversation is "context", a single JSON array of items in the order they happened: the
// user's prompts, what the model produced, and the results of the tools it called. It is sent
// as the "input" of a request in the OpenAI Responses format, which the Codex endpoint
// (chatgpt.com/backend-api/codex/responses) accepts. The server is told to store nothing
// (store:false), so this array is the only copy of the conversation. A second prompt is simply
// another item appended to it, which is all "chat memory" is.
//
// One prompt is one "turn". A turn makes one request to the model, then another after each
// response that asks for tools, so a turn may be several requests.
//
// There is no user interface code here. Everything the agent does is reported back through
// callbacks passed to it, so the same agent serves the window and the command line alike.
//
// The agent leaves the details to these helpers:
//
//   MinihaxHome              ~/.minihax, where mcp.json and the memories are kept, created
//                            with a default mcp.json on the first run.
//
//   SystemContext            What goes into the system prompt, and which of its parts are sent.
//                            [see SystemContext.cs]
//
//   McpServerConnections     The MCP servers in ~/.minihax/mcp.json, connected before step 1,
//                            so that what they say goes into steps 1 and 2.
//
//   Memories                 Facts kept for later conversations, in ~/.minihax/memories: step 1
//                            puts their index in the Memory part of the system prompt, and the
//                            memory tools in the toolbox read and change them.
//
//   Toolbox                  Every tool offered: minihax's own (the Tools folder), the memory
//                            tools among them, then the MCP servers'; step 6 runs any of them
//                            by name. [see Toolbox.cs]
//
//   ModelSettings            Which model is used, and how it reasons.
//
//   Usage, RequestStats,     The token counts of each request, which the Cost class prices,
//     UsageTotals            and their totals for the turn and the conversation.
//
//   CodexClient              How a request reaches the model, with the codex CLI's login.
//                            [see CodexClient.cs]
//
//   Json                     The JSON options used to write requests and log entries readably.
//
//   Logger                   The callback everything is reported through: a one-line summary,
//                            and optionally the detail behind it.
//
// The agent needs nothing beyond .NET itself. Of what it uses, the JSON nodes matter most: the
// context and every request are plain JSON.


using System;                      // Action, Guid, IDisposable, and the exceptions thrown
using System.Collections.Generic;  // List and IReadOnlyList, for places and tool results
using System.Diagnostics;          // Stopwatch, to time each request
using System.Linq;                 // Select and Count, over the prompt parts and output items
using System.Net.Http;             // HttpMessageHandler the tests pass in place of the network
using System.Text;                 // StringBuilder, to join the final answer's text
using System.Text.Json.Nodes;      // JsonNode, JsonObject and JsonArray: the context and requests


// AGENT CLASS
// The agent: the system prompt, the tools, the conversation context, and Ask(), which runs the
// agent loop for one prompt. It does all its work synchronously; the caller picks the thread.
// A front end such as the window or CLI uses it through these, and nothing else:
//
//   Agent(log, ...)          Logs in, connects the MCP servers, and does steps 1 and 2. All it
//                            does is reported to "log" as a summary line and its detail.
//   Ask(prompt)              Runs steps 3-9 for one prompt, and returns the final answer.
//   Clear()                  Forgets the conversation and starts a new one (step 1 again).
//   SetModel(id)             Switches model.
//                            (Call only when not HasConversation else throws)
//   IncludePart(name, on)    Puts a part of the system prompt in requests, or leaves it out.
//                            (Call only when not HasConversation else throws)
//   Dispose()                Ends the MCP servers the agent started.
//
//   Callbacks, each run on the thread of the method that causes it:
//   log                      Called when the agent does anything worth reporting, with a
//                            one-line summary and, optionally, the detail behind it. Passed
//                            to the constructor.
//   ContextChanged           Called when the context changes (steps 3 and 7, and Clear), with
//                            a copy of it and each item's ItemPlace.
//   StreamEvent              Called when an event of a streamed reply arrives, during step 4,
//                            with that event.
//
//   What a front end can show:
//   Instructions,            The system prompt, whole and in its parts.
//     InstructionParts
//   ToolDefinitions,         The tools requests offer, as JSON, and whether there are any.
//     SendsTools
//   HasConversation          Whether a prompt has been added since the last Clear.
//   Settings                 The model and its reasoning, whose effort, summary and
//                            verbosity a front end may also set (SetEffort, SetSummary,
//                            SetVerbosity) at any time.
//   Stats                    Token counts and timing, for the turn and the conversation.
//   SystemContext            The parts the system prompt is built from, and which are sent.
//   McpServers               The MCP servers, and whether each is connected.
//
//   Types:
//   ItemPlace                Where a context item belongs: its turn, and its request numbered
//                            across the conversation. ContextChanged passes one per item.
//
// The class is disposable because it may have started MCP server processes, which should end
// with it. Its first member is the most requests a single turn may make.
//
public class Agent: IDisposable {
    const int MaxRequests = 20; // guard against a model that never stops calling tools

    // Callback function where the agent reports what it does: a one-line summary and,
    // optionally, the full detail behind it. The window shows the summaries as a log, and the
    // detail when you open one.
    readonly Logger log;

    // Callback function called with a copy of the whole context each time it changes:
    // after steps 3 and 7, and on Clear, along with where each item belongs (see places).
    // The copies mean the caller can read them on any thread while the
    // loop goes on changing the originals.
    public Action<JsonArray, IReadOnlyList<ItemPlace>> ContextChanged { get; set; }

    // Called with each server-sent event of a reply as soon as it arrives, while step 4 waits
    // for the rest, so the window can show the model's reply as it is written. The agent does
    // not look at these: step 5 works from the whole reply. Runs on the loop's thread.
    public Action<JsonNode> StreamEvent { get; set; }

    // The way to the model: the codex CLI's login, and the endpoint requests are posted to.
    // [see CodexClient.cs]
    readonly CodexClient codex;

    // Which parts of the system context requests send, and what each part holds. Change them
    // with Agent.IncludePart(...). [see SystemContext.cs]
    public SystemContext SystemContext { get; }

    // The MCP servers in ~/.minihax/mcp.json, in its order, each connected or with
    // the reason it is not. Their tools are in every request, after minihax's own.
    public McpServerConnections McpServers { get; }

    // Every tool the agent can run. Which of them a request offers is up to
    // SystemContext.Offers, because some parts of the system context bring tools with them.
    readonly Toolbox toolbox;

    // What the model is told about the tools on offer, in the JSON the API asks for: each
    // tool's name, what it is for, and a schema for its arguments. The model never sees a
    // tool's code; this description is all it has to decide when to call one, and how.
    public string ToolDefinitions =>
        toolbox.Definitions(SystemContext.Offers).ToJsonString(Json.Readable);

    // True if requests offer any tools. With none, the model can only answer from what it
    // already has.
    public bool SendsTools => toolbox.Definitions(SystemContext.Offers).Count > 0;

    // The conversation so far. A request is made of three things: the system prompt
    // (Instructions), the tools on offer (ToolDefinitions), and this. Items are only ever
    // appended to it, until Clear starts again with none.
    JsonArray context;

    // True once a prompt has been added, until Clear.
    public bool HasConversation => context.Count > 0;

    // A random name for this conversation. Every request sends it, so the server knows which
    // requests share a prefix and can serve that prefix from its prompt cache. Without it the
    // endpoint makes up a new key for each request, and nothing is ever found in the cache.
    // Clear picks a new one.
    string conversationId;

    // Where an item of the context belongs in the conversation: the turn it was added in, and
    // the request, numbered from 1 for the whole conversation. A prompt or a tool result
    // belongs to the request that first sends it, an output item to the request that returned
    // it. places[i] is the place of context[i]. It is never sent; it exists only so the
    // window can show the context grouped by turn and request.
    public record ItemPlace(int Turn, int Request);
    List<ItemPlace> places;

    // The parts of the system prompt, in order, as step 1 built them. This is a snapshot, kept
    // for the whole conversation. The parts read files that can change while it goes on, as
    // the memory index does on every save_memory, but the prompt cache only helps while the
    // start of every request stays exactly the same. So only step 1 makes a new one.
    public IReadOnlyList<PromptPart> InstructionParts { get; private set; }

    // The system prompt as it is sent: those parts, joined by blank lines.
    public string Instructions => string.Join("\n\n", InstructionParts.Select(part => part.Text));

    // The model and its reasoning settings, which each request is made with, and the
    // endpoint's catalog of models they are checked against.
    public ModelSettings Settings { get; }

    // The token counts and timing of each request, for the current turn and the conversation.
    public UsageTotals Stats { get; }


    // CONSTRUCTOR
    // Reads the codex CLI's saved login, fetches the model catalog, connects to the MCP
    // servers, then does steps 1 and 2. Everything the agent does is reported to "log", as a
    // one-line summary and the full detail (or null). Only the tests pass the last two args:
    // "httpHandler" answers requests in place of the network, the MCP servers' as well as the
    // model's; and "authPath" replaces the codex login file. Throws if there is no saved login;
    // a catalog or an MCP server that cannot be had is only logged.
    //
    public Agent( Logger                 log,
                  HttpMessageHandler     httpHandler = null,
                  string                 authPath = null      ) {
        this.log = log;

        // Nothing works without the model, so the login comes first, and that is the one thing
        // here that throws. [see CodexClient.cs]
        codex = new CodexClient(log, httpHandler, authPath);

        // Next, the statistics, and the model settings. Creating the settings fetches the
        // endpoint's model catalog: which reasoning efforts each model accepts, and each
        // model's own guidance, which step 1 may put in the system prompt. minihax works
        // without the catalog, so a failure is only logged; Settings.AvailableModels is then
        // null. Then ~/.minihax is made sure of, with a default mcp.json if it has none, so that
        // even a first run has the default servers.
        Stats = new UsageTotals();
        Settings = new ModelSettings(log, codex);
        MinihaxHome.EnsureCreated(log);

        // Connect to the MCP servers before steps 1 and 2, because both need them: their
        // instructions go into the system prompt, and their tools into the toolbox. This can
        // take a while, since a server may have to be started or reached over the network,
        // which is why a responsive front end constructs the agent in the background.
        McpServers = McpServerConnections.ConnectAll(log, httpHandler);

        // What the system prompt will be built from. This also finds this machine's public IP
        // address, which means a web request. [see SystemContext.cs]
        SystemContext = new SystemContext(log, Settings, McpServers, httpHandler);

        // 1. Construct the system prompt, as part of starting the first conversation.
        StartConversation();

        // 2. Define the available tools and their schemas. Each of minihax's own tools is a
        //    class of its own in the Tools folder, and the toolbox finds them all; then come
        //    the MCP servers' tools. The toolbox runs any of them by name in step 6.
        //    [see Toolbox.cs]
        toolbox = new Toolbox(log, McpServers.Tools);
    }


    // START CONVERSATION
    // Starts a conversation: empty, with a new id and no requests counted, and with step 1 run
    // so that it sees the memory index as it is now. The constructor starts the first one;
    // Clear each one after. The memory is told the new id, which it records in each memory
    // saved during the conversation.
    //
    void StartConversation() {
        context         = new JsonArray();
        places          = new List<ItemPlace>();
        conversationId  = Guid.NewGuid().ToString();
        Memories.StartConversation(conversationId);
        Stats.Clear();
        BuildSystemPrompt(); // step 1
    }


    // CLEAR
    // Forget the conversation and its statistics. Since the context is the only copy of the
    // conversation, emptying it is all that forgetting takes. Tools and settings stay; step 1
    // runs again, inside StartConversation, and anyone watching the context is shown the empty
    // one.
    //
    public void Clear() {
        log("Context cleared");
        StartConversation();
        ReportContext();
    }


    // BUILD SYSTEM PROMPT
    // 1. Construct the system prompt: the parts SystemContext.Build makes, each logged there
    //    [see SystemContext.cs], joined by blank lines. A part left out with IncludePart is
    //    logged as omitted instead.
    //    The system prompt is included in every request, so changing it in mid-conversation would
    //    lose the prompt cache. It is therefore built only between conversations: by the
    //    constructor and by Clear, so that each conversation reads the memory index afresh;
    //    by SetModel, because the prompt names the model and may hold its guidance;
    //    and by IncludePart.
    //
    void BuildSystemPrompt() {
        InstructionParts = SystemContext.Build();
        string prompt = Instructions;
        log($"1. System prompt built from {InstructionParts.Count} parts, joined by blank " +
            $"lines ({prompt.Length:N0} chars)", prompt);
    }


    // ASK
    // The agent loop for one prompt, "userPrompt": steps 3-9. The model decides how long the
    // loop runs: as long as its responses ask for tools, their results are sent back to it,
    // and the first response that asks for none is its answer. It blocks until then, so any
    // responsive UI caller should run it on a background thread. Returns the final answer,
    // in Markdown. Throws if a request cannot be sent or fails, or if the model is still calling
    // tools after MaxRequests requests.
    //
    public string Ask(string userPrompt) {
        Stats.StartTurn();

        // 3. Append the user prompt to the context. After earlier prompts, the context still
        //    holds that whole conversation, so this new item simply goes on the end of it. It
        //    is first sent by the next request, which is why its place is the number of
        //    requests so far, plus one.
        JsonObject jPrompt = new JsonObject {
                                 ["type"] = "message",
                                 ["role"] = "user",
                                 ["content"] = userPrompt };
        AddToContext(jPrompt, Stats.Conversation.Count+1);
        log($"3. User prompt appended; context has {context.Count} items", userPrompt);
        ReportContext(); // (because the context just changed)

        // Steps 4-8, once per request, until a response has no tool calls. A model could go
        // on calling tools for ever, so there are at most MaxRequests requests. "output" and
        // "toolResults" are declared outside the loop, because what the last time round left
        // in them decides what happens after it.
        JsonArray output = null;
        List<JsonObject> toolResults = null;
        for(int requestNumber = 1; requestNumber <= MaxRequests; requestNumber++) {
            // 4. Submit the system prompt, the tools and the entire context: all of it, every
            //    time, because the model has no other way to know what came before. And
            // 5. receive the response, pieced together from the stream.
            string request = BuildRequest();
            JsonNode response = Submit(request, requestNumber, out double seconds);

            // 5. Process the response. Its "output" array holds the items the model produced:
            //    "reasoning", "message" (text) and "function_call" (tool requests).
            output = response["output"].AsArray();
            RecordUsage(response, output, seconds);
            LogOutput(output);

            // 6. Execute each tool call the response asked for. The model has only said what
            //    it wants run; running it is the harness's job.
            toolResults = RunToolCalls(output);

            // 7. Append the response's output items, then the tool results, to the context,
            //    so that the next request shows the model what it asked for and what came back.
            AppendOutputAndResults(output, toolResults);

            // 8. Repeat until a response has no tool calls. One with tool calls needs another
            //    request so the model can read the results; one without is the final answer.
            if(toolResults.Count == 0) break;
            log($"8. {toolResults.Count} tool call(s), so the results go back to the model");
        }

        // The loop ended in one of two ways: a response with no tool calls (the break), or
        // MaxRequests requests that all called tools. The second has no answer to give, so the
        // turn stops with an exception.
        if(toolResults.Count > 0) {
            string stopped = $"The model was still calling tools after {MaxRequests} requests.";
            log($"8. {stopped} The turn stops without a final answer.");
            throw new InvalidOperationException(stopped);
        }

        // 9. Return the final response. It is already in the context, put there by step 7, so
        //    the next prompt carries on from it. The turn's usage, and the conversation's so
        //    far, are logged on the way out.
        string answer = FinalAnswer(output);
        log($"8-9. No tool calls, so this is the final answer ({answer.Length:N0} chars)", answer);
        log("9. Usage: this turn", RequestStats.DescribeLines(Stats.Turn));
        log("9. Usage: this conversation", RequestStats.DescribeLines(Stats.Conversation));
        return answer;
    }


    // BUILD REQUEST
    // 4. The body of the next request: the model, the system prompt, the tools and the whole
    //    context. Each request is longer than the last, but begins with the same text, which
    //    is what lets the server's prompt cache (prompt_cache_key) save most of the cost.
    //    With store:false the server keeps nothing between requests, so the encrypted
    //    reasoning it returns is asked for here ("include") and sent back with the context for
    //    the model to keep its chain of thought across tool calls. The Codex endpoint only
    //    streams, so stream must be true. Returns the body as JSON text.
    //
    string BuildRequest() {
        // What every request sends. A JSON node can belong to only one parent, so the request
        // gets a copy of the context.
        var request = new JsonObject {
            ["model"]            = Settings.Model,
            ["instructions"]     = Instructions,
            ["input"]            = context.DeepClone(),
            ["store"]            = false,
            ["stream"]           = true,
            ["prompt_cache_key"] = conversationId,
            ["include"]          = new JsonArray("reasoning.encrypted_content"),
        };

        // The tools on offer; "auto" leaves it to the model whether to call one. With every
        // tool left out, the request offers no tools at all, not even an empty list.
        JsonArray tools = toolbox.Definitions(SystemContext.Offers);
        if(tools.Count > 0) {
            request["tools"] = tools;
            request["tool_choice"] = "auto";
        }

        // How hard the model thinks, and whether it writes a readable summary of that
        // thinking (ModelSettings.cs). With both left at the model's defaults, there is no
        // "reasoning" object at all.
        JsonObject reasoning = Settings.Reasoning();
        if(reasoning is not null) request["reasoning"] = reasoning;

        // How long the final answers are (ModelSettings.cs). Left out, the API's default
        // applies.
        JsonObject text = Settings.Text();
        if(text is not null) request["text"] = text;

        return request.ToJsonString(Json.Readable);
    }


    // SUBMIT
    // 4. Send the request, and 5. receive the response. Sends "requestBody", the JSON that
    //    BuildRequest made, as request number "requestNumber" of this turn, and sets "seconds"
    //    to how long the reply took. The reply arrives as a stream of events. codex.Post()
    //    hands each one to StreamEvent as it comes, but the loop needs the reply whole, so it
    //    waits for the end and SseToResponse pieces the events back together
    //    [see CodexClient.cs].
    //    (Sse = Server-Sent Events, part of the HTML Living Standard)
    //    Returns that response. Throws if the request cannot be sent or the response did not
    //    complete.
    //
    JsonNode Submit(string requestBody, int requestNumber, out double seconds) {
        log($"4. Request {requestNumber}: sending {requestBody.Length:N0} chars to " +
            $"{Settings.Model}; asking for {Settings.Requested}", requestBody);

        var clock = Stopwatch.StartNew();
        string responseBody = codex.Post(requestBody, conversationId, StreamEvent, out int status);
        seconds = clock.Elapsed.TotalSeconds;

        // Only a reply with HTTP status 200 is pieced together; anything else leaves
        // "response" null.
        log($"5. HTTP {status}: received {responseBody.Length:N0} chars in {seconds:0.0} s",
            responseBody);

        JsonNode response = (status==200) ? CodexClient.SseToResponse(responseBody) : null ;
        if(response is not null) {
            log($"5. Response {(string)response["status"]}, assembled from the stream",
                response.ToJsonString(Json.Readable));
        }

        // Anything but a completed response ends the turn: minihax does not retry. An expired
        // login gets its own message, since it is the one failure the user can fix at once.
        if( (string)response?["status"] != "completed" ) {
            throw new InvalidOperationException(status == 401
                ? CodexClient.LoginExpired
                : $"The request failed (HTTP {status}). The log has the full response.");
        }

        return response;
    }


    // RECORD USAGE
    // 5. Log the reasoning settings and the token counts of "response", and add them to
    //    Stats. Because every request resends the whole context, tokens are what a
    //    conversation costs, and they grow with each request. "output" is the response's
    //    output items, whose tool calls are counted, and "seconds" how long the reply took.
    //
    void RecordUsage(JsonNode response, JsonArray output, double seconds) {
        // What was asked for and what the server says it used are logged side by side:
        // they can differ, as when effort was left out and the model chose its own.
        log($"5. Settings: {Settings.Compare(response)}");

        // The token counts the API reports, and what minihax measured itself (Usage.cs).
        var stats = new RequestStats(
            Usage.FromResponse(response), seconds,
            output.Count(item => (string)item["type"] == "function_call"));

        long? written = Stats.Add(stats, Settings.Model); // which also prices it (Cost.cs)

        // The log line says only what the figures are for; its detail has them, one to a
        // line, then the usage object as the API sent it. Last, when the API reported no cache
        // writes but this request read back tokens the previous one must have written, the
        // inferred figure is logged.
        log("5. Usage: this request",
            RequestStats.DescribeLines(new[] { stats }) + "\n\nAs the API sent it:\n" +
            (response["usage"]?.ToJsonString(Json.Readable) ?? "none"));

        if(written is not null) {
            log($"5. Cache writes inferred: request {Stats.Conversation.Count - 1} wrote " +
                $"at least {written:N0} tokens, which this request read back; the API " +
                "reported 0");
        }
    }


    // LOG OUTPUT
    // 5. Log each item in "output", the items the model produced, with a one-line description
    //    and the item's JSON as the detail.
    //
    void LogOutput(JsonArray output) {
        foreach(JsonNode item in output) {
            log($"5. Output item: {ModelSettings.DescribeItem(item.AsObject())}",
                item.ToJsonString(Json.Readable));
        }
    }


    // RUN TOOL CALLS
    // 6. Execute each tool call among "output", the response's output items, in order. One
    //    response may ask for several. Returns their results, one function_call_output item
    //    for each call; an empty list means the model asked for nothing, which ends the loop.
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
    // 6. Execute "call", one function_call item the model returned, and log it. The item is
    //    only a request: the name of a tool, and its arguments as JSON text. The toolbox finds
    //    the tool and runs it [see Toolbox.cs]. A tool's failure comes back as text like any
    //    other result, so this does not throw, and the model can read what went wrong and try
    //    something else.
    //    Returns the result as a function_call_output item, linked to its call by call_id.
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
    // 7. Append each item in "output" to the context as it is, then each of "toolResults". The
    //    model's own output goes in as well as the results, reasoning and tool calls included:
    //    it will not otherwise remember what it thought or asked for, and each result must
    //    follow the call it answers. An output item belongs to the request that returned it; a
    //    tool result is first sent by the next request.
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
    //    response's output items, one after another. Its other items, such as reasoning, are
    //    not part of the answer.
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
    // Adds "item" to "context", and where it belongs to "places", so that the two lists always
    // stay the same length. "request" is the number of the request that first sends the item,
    // or that returns it.
    //
    void AddToContext(JsonNode item, int request) {
        context.Add(item);
        places.Add(new ItemPlace(Stats.TurnNumber, request));
    }


    // INCLUDE PART
    // Puts "name", one of SystemContext.PartNames, in every request if "included" is true, or
    // leaves it out [see SystemContext.cs]. Only between conversations, like SetModel: the
    // prompt cache needs what is sent to stay the same for a whole conversation. Rebuilds the
    // system prompt, and logs the new tool definitions if the part is one of the three that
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

        if(tools is not null) {
            log($"2. {name} {(included ? "included" : "omitted")}: requests " +
                $"{(included ? "offer" : "leave out")} {tools}", ToolDefinitions);
        }

        BuildSystemPrompt();
    }


    // SET MODEL
    // Switch to the model "id". Only between conversations: a conversation's encrypted
    // reasoning was written by its model and is re-sent with every request, and another model
    // cannot read it. Any id is accepted; the endpoint says whether it knows it on the next
    // request. Leaves out Model guidance if the new model has none [see SystemContext.cs].
    // Builds the system prompt again, because it names the model. Throws if "id" is empty, or
    // if it is a different model and a conversation has started.
    //
    public void SetModel(string id) {
        id = id?.Trim() ?? "";
        if(id.Length == 0) throw new ArgumentException("Give a model id.");
        if(id == Settings.Model) return; // nothing changes, so the conversation can stay
        if(HasConversation) throw new InvalidOperationException(
                "Changing the model starts a new conversation. Clear this one first (/clear)."
                );
        Settings.SetModel(id);
        SystemContext.OmitModelGuidanceIfUnavailable();
        BuildSystemPrompt();
    }


    // REPORT CONTEXT
    // Hands a copy of the context, and of where each item belongs, to ContextChanged above, if
    // anyone is listening. It hands over copies because a listener may read them on another
    // thread while the loop goes on changing the originals.
    //
    void ReportContext() {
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
