# How minihax works

minihax is a Windows desktop app, with a minimal command-line twin, that runs one agent loop against one model endpoint, with five read-only tools, three tools for a memory, and the tools of any MCP servers it is given. This document explains how the pieces fit together, how they map to hax, and how to work on the code. The README covers setup. [reasoning.md](reasoning.md) explains what reasoning models do inside the loop, and how to experiment with them.

## Projects and files

`minihax.slnx` at the top level holds five projects:

| Project | Target | Holds | References |
|---|---|---|---|
| `src/minihax.Agent/` | `net10.0` class library | `Agent.cs`, `SystemContext.cs`, `CodexClient.cs`, `ModelSettings.cs`, `Models.cs`, `Usage.cs`, `Pricing.cs`, `Cost.cs`, `pricing.json`, `Discovery.cs`, `Memories.cs`, `PublicIp.cs`, `Json.cs`, `Commands/`, `Tools/`, `Mcp/` | nothing beyond .NET |
| `src/minihax.CLI/` | `net10.0` console app, built as `minihax-cli.exe` | `Program.cs` | `minihax.Agent` |
| `src/minihax.GUI/` | `net10.0-windows` WinForms app, built as `minihax.exe` | `Program.cs`, `MainForm.cs`, `Prefs.cs` | `minihax.Agent`, Markdig, WebView2 |
| `tests/minihax.Tests/` | `net10.0` xUnit tests | the agent loop tests | `minihax.Agent` |
| `tests/minihax.SmokeTests/` | `net10.0-windows` xUnit tests | the smoke tests | `minihax.Agent`; builds the CLI and GUI |

| File | Role |
|---|---|
| `Agent.cs` | The agent: the context and the loop, steps 1 to 9. No UI code. |
| `SystemContext.cs` | What the harness sends besides the conversation: the seven parts (`PromptPart`), which of them are included, and the text of each prompt part. The agent holds one as `SystemContext`. |
| `CodexClient.cs` | How requests reach the model: reads the codex CLI's login, adds the headers, sends POSTs and GETs, and turns the streamed reply back into one response. The agent holds one. |
| `ModelSettings.cs` | The model and its reasoning settings, checked against the catalog, and the `reasoning` part of each request. The agent holds one as `Settings`. |
| `Models.cs` | Reads the endpoint's model catalog: which models there are, and which reasoning efforts each accepts. |
| `Usage.cs` | Token counts and timing for each request (`Usage`, `RequestStats`), and their totals for a turn and a conversation (`UsageTotals`, which the agent holds as `Stats`). |
| `Pricing.cs` | The price list (`PriceList`, held as `agent.Stats.Prices`): reads, checks and describes `pricing.json`. |
| `pricing.json` | The API prices, as data edited by hand. Copied next to each program that is built. |
| `Cost.cs` | Prices one request (`InvocationCost.Of`) and adds a conversation up (`CostSummary.Of`). |
| `Tools/` | The tools the model can call: the `Tool` base class, one class per tool, the `Toolbox` that holds them and the `Files` helpers. No UI code. Its [README](../src/minihax.Agent/Tools/README.md) says how to add a tool. |
| `Mcp/` | The MCP client: `McpConfig` reads `~/.minihax/mcp.json`, `McpServer` does the handshake and the tool calls, `McpServerConnections` holds all of them and gathers their tools and instructions, `McpHttpTransport` and `McpStdioTransport` carry the messages, and `McpTool` is a server's tool as the model sees it. No UI code. Its [README](../src/minihax.Agent/Mcp/README.md) says how to add a server. |
| `Commands/` | The `/` commands that both front ends share: the `Command` base class, one class per command, and `Commands`, which finds and runs them. No UI code. Its [README](../src/minihax.Agent/Commands/README.md) says how to add a command. |
| `Discovery.cs` | Finds the tool and command classes by reflection. Also `INamed`, which both implement. |
| `PublicIp.cs` | Finds the public IP address for the Environment part, by asking a web service. |
| `SseDataReader.cs` | Reads server-sent events by the standard's rules, a line at a time, and hands back each event's data. `CodexClient` and `McpHttpTransport` both use it. |
| `Json.cs` | `Json.Readable`, the indented JSON the log, the requests and the window all use. |
| `Memories.cs` | The memory: reads and writes the memory files and their index, and builds the Memory part of the system prompt. No UI code. |
| `MinihaxHome.cs` | minihax's own folder, `~/.minihax` (or `$MINIHAX_HOME`), which holds `mcp.json`, `memories/` and `prefs.json`, and writes the default `mcp.json` built into the library when there is none. No UI code. |
| `MainForm.cs` | The window: menu, transcript, prompt box, internal log, context panel, usage and cost panel, request timeline. No agent logic. |
| `minihax.GUI/Program.cs` | Entry point. Sets up WinForms on an STA thread and opens `MainForm`. |
| `minihax.svg`, `minihax.ico` | The app's icon: the agent loop, going clockwise, on a hexagon. The `.ico` is drawn from the `.svg` at sizes 16 to 256 built into `minihax.exe`, and embedded in the program for the window, which shows it even when the debugger runs `dotnet minihax.dll`. |
| `minihax.CLI/Program.cs` | The command line: prompt loop and log file. No agent logic. |

The split between the agent and its front ends is the main design rule, and the projects enforce it. The library targets plain `net10.0`, so it cannot use WinForms, WebView2 or any other Windows-only API. `Agent` reports everything it does through a single callback, `Logger log` (`Logger.cs`), which takes a one-line summary and the full detail; the detail defaults to null, so `log("…")` is enough when there is none. The agent hands the same callback to every part that logs. `MainForm` passes its own `Log` method as that callback, the CLI passes one that appends to `minihax.log`, and the tests pass one of their own. The window also sets the agent's `ContextChanged` property to see the context itself (see "The window" below), and its `StreamEvent` property to see the model's reply while it is still being written (see "The transcript").

```
 ┌─────────────────────────── MainForm (UI thread) ───────────────────────────┐
 │                                                                            │
 │  prompt box ──Send──► Task.Run(agent.Ask(prompt)) ──► answer (Markdown)    │
 │                                │                          │                │
 │                                │                   Markdig → HTML          │
 │                                │                          │                │
 │                                │                   WebView2 transcript     │
 │                                │                                           │
 │  internal log ◄──BeginInvoke── Log(summary, detail) ◄─────┐                │
 └────────────────────────────────┼──────────────────────────┼────────────────┘
                                  ▼                          │
 ┌──────────────────────── Agent (background thread) ───────┼────────────────┐
 │  context (JsonArray) ─► request JSON ─► codex.Post ─► SSE events          │
 │        ▲                                                  │                │
 │        │                                 CodexClient.SseToResponse()       │
 │        │                                                  │                │
 │        └──── output items + function_call_output ◄── the tools            │
 └────────────────────────────────────────────────────────┬──────────────────┘
                                                          ▼
                              https://chatgpt.com/backend-api/codex/responses
```

## Startup

1. `Program.Main` enables per-monitor DPI and visual styles, then runs `MainForm`.
2. The `MainForm` constructor builds every control in code (there are no designer files) and wires up the events. It then reads `~/.minihax/prefs.json`, if there is one, and shows the parts of the window and sizes it as the file says (see "The window").
3. `MainForm.OnLoad` creates the WebView2 environment, with its user data folder at `%LOCALAPPDATA%\minihax\WebView2`, and starts its four pages in it: the transcript, the usage panel, the context panel and the request timeline. The default location sits next to the host executable, which is `C:\Program Files\dotnet` when the app runs as `dotnet minihax.dll` under the VS Code debugger, and that folder is not writable.
4. `OnLoad` then constructs the `Agent`, on a background thread, because the constructor fetches the model catalog and connects to the MCP servers (see "MCP servers"), which can take seconds. The constructor reads credentials, fetches the catalog, connects to the servers, then does the two setup steps of the loop (below). If it throws, for example because there is no login, the error appears in the transcript and **Send** is disabled.
5. **Send** starts disabled, so nothing can be sent before the agent exists. If the agent could not fetch the model catalog (see "Models and reasoning settings" below), the log says why, the status bar says there is no model list, and minihax works on with its defaults. Finally `OnLoad` sets the model, effort and summary that the preferences give.

## The agent loop

`Agent.cs` numbers the steps 1 to 9. The same numbers begin each entry in the internal log.

### In the constructor, and again between conversations

Before step 1 the constructor fetches the model catalog (see "Models and reasoning settings"), because Model guidance comes from it; a failure is only logged. It creates `~/.minihax` if need be, writing the default `mcp.json` if there is none (`MinihaxHome.EnsureCreated`), then connects to the MCP servers it lists, if there are any, because their instructions go into step 1 and their tools into step 2 (see "MCP servers" below). That is setup, like reading the login, so its log entries begin `MCP`, not a step number.

**1. System prompt.** Up to five parts, each a `PromptPart` with a name, the source of its text and the text, joined by blank lines. `SystemContext.Build` makes and logs them, one small method per part, and returns those included; the agent joins them:

- guidance: either **Fixed guidance**, the `FixedGuidanceText` constant in `SystemContext.cs`, adapted from hax for a read-only agent, or **Model guidance**, the model's own `base_instructions` from the catalog (see "Model guidance" below). At most one of the two is included; Fixed guidance is the default;
- an `# Environment` section: the harness (minihax by Dave Penny), working directory, OS description, public IP address and model name. Windows cannot give the public address: behind a router the adapters have only local ones, such as 192.168.0.100. So `PublicIp.Find` asks `https://api.ipify.org`, which answers with the address the request came from. It is asked once, by the `SystemContext` constructor, which the agent's constructor calls after connecting to the MCP servers, with a 5 s limit; offline, the address is `unknown (reason)` and the agent starts anyway. Its log entry begins `Public IP address`, not a step number;
- a `# Project Context` section holding `./AGENTS.md`, if the working directory has one. It tells the model that this is the file's full text, because otherwise models tend to spend their first tool call reading AGENTS.md again;
- a `# Memory` section, always: how and when to use the memory tools, then the memory index, `MEMORY.md`, if there is one (see "Memory" below). `Memories.PromptPart` builds it; the agent only adds it;
- a `# MCP Server Instructions` section, if any MCP server gave instructions: a line saying that tools named `mcp__<server>__<tool>` are MCP servers', then each server's instructions under its name. Otherwise the log says there is none (`1. No MCP Tools part: …`). This part is named **MCP Tools**, because it also stands for the MCP servers' tool definitions (see below).

The prompt names the files it loads in short, as `./AGENTS.md`, relative to the working directory, and `~/.minihax/memories/MEMORY.md`, and so does each part's source. The Environment section already gives the working directory in full, so repeating it in every heading would only make the lines long in the Context panel.

Any of these parts, and the tool definitions of step 2, can be left out between conversations with `agent.IncludePart(name, false)`, which checks the conversation, has `SystemContext.Include` change the set, then builds the prompt again (the tool definitions need nothing rebuilt, since every request asks the toolbox for them); `SystemContext.PartNames` lists the seven (both guidance parts among them), and the window's **System Context** menu has a check box for each. A part left out is logged as omitted (`1. System prompt part omitted: …`) and is simply not in the prompt; with all of them out, the instructions are empty. The tools follow three of the parts: **Local Tools** is minihax's five read-only tools, **Memory** is the three memory tools as well as the memory guidance and index, and **MCP Tools** is the MCP servers' tools as well as their instructions. So leaving out MCP Tools removes everything the servers add, leaving out Memory removes everything the memory adds, and leaving out only Local Tools offers just the memory tools and the MCP servers' tools. `SystemContext.Offers` tells the memory tools apart by their base class, `MemoryTool`. Each change is logged as a step 2 entry (`2. MCP Tools omitted: requests leave out the MCP servers' tools`, `2. Memory omitted: requests leave out the memory tools`), with the definitions now offered as its detail. `agent.SystemContext.IsIncluded(name)` says whether a part is in, and `SystemContext.Offers(tool)` which tools step 2 sends. With every tool left out, requests have no `tools` or `tool_choice`, so the model can only answer. Like `SetModel`, `IncludePart` throws during a conversation, because what is sent must stay the same for the whole of one. The Memory part is still built when it is left out, since building it tells the memory tools which conversation they save in.

The result is sent as the request's `instructions` field on every request. The agent exposes the parts as `InstructionParts` and the joined text as `Instructions`. Step 1 logs one entry per part, giving its name, source and size with its text as the detail, a note if there is no AGENTS.md, then the joined prompt. Step 1 is `BuildSystemPrompt()`. The constructor runs it, `SetModel` runs it again because the Environment part names the model (and Model guidance is the model's), and `Clear` runs it again so that each new conversation reads the memory index as it is on disk then. All of them happen only between conversations, so the system prompt never changes during one, and the prompt cache stays valid.

**2. Tools.** The constructor creates a `Toolbox`, which finds every tool class by reflection (see "The tools" below) and adds the MCP servers' tools, which the agent hands it: five read-only functions and three memory tools, then the MCP servers' tools. The toolbox logs step 2 itself, with the tools' names and every definition as the detail. Each request asks it for the `Definitions()` of the tools the system context offers, exactly as the model receives them; the agent exposes those as `ToolDefinitions`.

### Every prompt, in `Ask()`

One prompt is one **turn**. A turn makes one **request** to the model, then another after each response that asks for tools, so a turn may be several requests. The log numbers them: `4. Request 2: ...`.

**3. Append the user prompt** to `context` as a `message` item with role `user`.

**4. Submit.** Build a Responses API request holding the model, the system prompt, a copy of the whole `context`, the tools, and these settings:

| Field | Value | Why |
|---|---|---|
| `store` | `false` | The server keeps nothing between requests, so the whole context is resent each time. |
| `stream` | `true` | The Codex endpoint only streams. |
| `prompt_cache_key` | a random id for the conversation | Lets the server serve the prefix that requests share from its prompt cache. Without it the endpoint makes up a new key for each request, and no tokens are cached. The `session-id` header carries the same id. `/clear` picks a new one. |
| `reasoning.effort` | the effort setting, `medium` at first | How hard the model thinks before it answers. Left out when the setting is "model default", so the model picks. |
| `reasoning.summary` | the summary setting, `auto` at first | Asks the server for a readable summary of the reasoning. Left out when the setting is "off". With both settings left out there is no `reasoning` object. |
| `include` | `reasoning.encrypted_content` | With `store:false`, the model's reasoning comes back encrypted and must be resent so the model keeps its train of thought across tool calls. Always sent, whatever the settings. |
| `text.verbosity` | the verbosity setting, `low` at first | Asks for short final answers: fewer words, less explanation, no recaps (the API's default is `medium`). A hint, not a limit on tokens, and it does not change how hard the model reasons or which tools it calls. Left out when the setting is "API default", and then there is no `text` object. |

The log entry gives the effort, summary and verbosity asked for, and its detail is the request body exactly as sent. `CodexClient.Post()` sends it with a synchronous `HttpClient.Send` that returns as soon as the headers arrive (`HttpCompletionOption.ResponseHeadersRead`), then reads the body a line at a time. Each event of a successful reply goes to the agent's `StreamEvent` callback, if one is set, the moment its line arrives; the agent itself does nothing with them. `Post` still returns the entire body, after the last event, and a `Stopwatch` times it. With `ResponseHeadersRead`, `HttpClient.Timeout` covers only the wait for the headers, so `Post` keeps its ten-minute limit on the whole reply with a `CancellationTokenSource` of its own.

**5. Receive.** `CodexClient.SseToResponse()` turns the buffered server-sent events back into one response object. `SseDataReader` finds each event's data by the rules of the SSE standard (part of the HTML Living Standard), so the reply may use any line ending, split an event's data over several `data:` lines, leave out the space after `data:` or add comments; data that is not a JSON object, such as `[DONE]`, is skipped. It keeps each `response.output_item.done` item and takes the status from the final `response.completed`, `response.failed` or `response.incomplete` event. It ignores the incremental delta events, because a done event repeats their content in full. Anything other than HTTP 200 with status `completed` throws. A 401 gets a message telling you to refresh the login.

The `output` array holds items of three types: `reasoning`, `message` (text) and `function_call` (a tool request).

Step 5 logs, in order:

- the HTTP status, the size, the time taken, and the raw stream as the detail;
- the response pieced back together, as indented JSON;
- the reasoning settings asked for, and apart from them the ones the API reports in the response's `reasoning` object. They can differ: asked for `summary: auto`, the endpoint reports `detailed`, and with effort left out it reports the effort it chose;
- the request's token usage (see "Token usage" below);
- if this request read back cache writes the previous one reported as 0, how many it inferred (see "Inferred cache writes");
- each output item. A reasoning item's entry gives the length of its summary and of its encrypted content.

**6. Execute tools.** Each `function_call` goes to `toolbox.Execute(name, arguments)`, which runs the tool of that name on the model's JSON arguments and returns the text the model sees. Errors come back as text rather than exceptions, so the model can read them and try something else. A name the toolbox doesn't have gets `error: unknown tool`. An MCP tool sends `tools/call` to its server and waits for the result, which is logged as `MCP <server>: …` between step 5's entries and step 6's.

**7. Append.** Every output item goes into `context` unchanged except that its `id` is removed, because ids refer to server-side storage, which `store:false` turned off. A reasoning item keeps its summary and its encrypted content exactly as they came. After all of them, each tool result goes in as a `function_call_output` item, linked to its call by `call_id`.

Beside `context` the agent keeps `places`, where each item belongs: an `ItemPlace` with the turn it was added in and the request, numbered for the whole conversation as the usage figures and the request timeline number them. A prompt or a tool result belongs to the request that first sends it, an output item to the request that returned it. The list is handed to `ContextChanged` with the context, and never sent.

**8. Repeat.** If the response had any tool calls, go back to step 4 so the model can see the results; otherwise `break` out of the loop to step 9. `MaxRequests` (20) stops a model that never stops calling tools: when the loop ends with tool calls still in the last response, the agent logs it as a step 8 entry, then throws.

**9. Return.** A response with no tool calls is the final answer. `Ask()` joins the `output_text` parts of its `message` items and returns them as Markdown. It logs the token totals for this turn and for the whole conversation (`9. Usage: this turn` and `9. Usage: this conversation`, with the figures in the entry's detail).

### What the context looks like

After one question that needed one file read, `context` holds something like:

```
[ {type: message,              role: user,   content: "What does Program.cs do?"},
  {type: reasoning,            summary: [...], encrypted_content: "..."},
  {type: function_call,        name: read,   arguments: "{\"path\":\"Program.cs\"}", call_id: c1},
  {type: function_call_output, call_id: c1,  output: "     1→// SPDX..."},
  {type: reasoning,            summary: [...], encrypted_content: "..."},
  {type: message,              role: assistant, content: [{type: output_text, text: "..."}]} ]
```

A follow-up question is appended after the last item, and the whole array is sent again. That is all chat memory is. `/clear` replaces `context` with an empty array, picks a new `prompt_cache_key` and forgets the conversation's statistics. The tools and settings stay as they were. The system prompt is built again (step 1), which changes it only if the memory index, AGENTS.md or the working directory has changed.

## Models and reasoning settings

### Finding the models

The public OpenAI Models API (`GET https://api.openai.com/v1/models`) needs an API key, which minihax does not have, and it lists ids without saying what each model can do. So minihax asks where the codex CLI asks: `ModelSettings.Discover` sends `GET https://chatgpt.com/backend-api/codex/models?client_version=0.173.0`, next to the responses URL and with the same headers. It is not part of the loop and sends nothing to a model.

The catalog is not publicly documented. Each entry has many fields for the codex CLI's own features; `Models.Parse` reads only these:

| Field | `ModelInfo` | Meaning |
|---|---|---|
| `slug` | `Id` | The model id requests send. |
| `display_name`, `description` | `DisplayName`, `Description` | For people. |
| `visibility` | `Listed` | `list` or `hide`. The menu shows hidden models in a section of their own, after the listed ones. |
| `upgrade.model`, `upgrade.migration_markdown` | `UpgradeTo`, `UpgradeNote` | The model replacing this one, and a note such as when this one retires; null if none. A hidden model's tooltip shows the note, as the reason it is hidden. |
| `supported_reasoning_levels[].effort` | `Efforts` | The reasoning efforts the model accepts. |
| `default_reasoning_level` | `DefaultEffort` | The effort it uses when a request leaves effort out. |
| `base_instructions` | `BaseInstructions` | The system prompt the codex CLI sends this model; null if missing. The Model guidance part. |

`client_version` is required, and the endpoint lists only the models a client of that version can use. With 0.144.1 it listed three models; with 0.171.0, twelve. Raising it can also hide models: with 0.173.0, two models that 0.171.0 listed come back hidden, each with an `upgrade` naming its replacement. So the version is one constant, `CodexClientVersion` in `CodexClient.cs`, used in the `User-Agent` header too. Raise it if the catalog seems to be missing newer models.

minihax keeps no table of model capabilities of its own: the catalog describes this endpoint's models better than any table could, and a table would go out of date. The catalog says nothing about reasoning summaries, so every summary setting is offered for every model, and the API refuses one it cannot use. Nothing ever sends a test request to find out.

The `ModelSettings` constructor calls `Discover` once, with the agent's `CodexClient`, and the `Agent` constructor creates its `Settings` before step 1, so the first system prompt can already use Model guidance. Nothing fetches it again: a new catalog would mean restarting minihax. `Discover` logs the fetch, and a failure too, without throwing: each failure is logged with its detail where it happens, then summed up in one line (`Models: no catalog, …`), and `AvailableModels` stays null. `CodexClient.GetModels` does the GET, with the same login and headers. `Discover` hands the body to `UseCatalog`, which parses it with `Models.Parse`, logs what it found and keeps it in `Settings.AvailableModels`.

Neither front end has to fetch the catalog: the agent has it once constructed, or `Settings.AvailableModels` is null, and then minihax works on without one.

### Model guidance

Every model in the catalog has `base_instructions`: the system prompt the codex CLI sends it, 17,000 to 28,000 characters (about 4,500 to 7,000 tokens, against about 800 characters for Fixed guidance). Several models share one text. The catalog's `model_messages.instructions_template` holds the same text, with no variables to fill in; the other `model_messages` entries are for codex CLI features minihax does not have, so it reads none of them.

The **Model guidance** part sends that text exactly as the catalog gives it, in place of Fixed guidance, so you can see how a model works under its maker's long prompt rather than minihax's short one. The text is written for the codex CLI: it begins "You are Codex", and it talks about editing files, running shell commands, skills and plugins, none of which minihax offers. The parts after it still say that the harness is minihax, and the model can call only the tools the request defines.

`SystemContext.IsAvailable(ModelGuidance)` is false when there is no catalog, or when the catalog has no guidance for the current model (a model id typed in, for example). `IncludePart` then refuses it. If Model guidance is included and stops being available, because `SetModel` switched to such a model or a new catalog has none for it, step 1 includes Fixed guidance instead and logs `1. Model guidance unavailable: …`. It does not switch back by itself.

### Choosing

The settings live in `ModelSettings` (`ModelSettings.cs`), which the agent holds as `agent.Settings`:

| Setting | Starts as | Values | Set with |
|---|---|---|---|
| `Model` | `DefaultModel`: `MINIHAX_MODEL` if set, else `gpt-6-luna` | any id | `agent.SetModel`, between conversations |
| `Effort` | `DefaultEffort`, `medium` | null (left out), or one of `EffortValues`: `none`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`, `ultra` | `Settings.SetEffort` |
| `Summary` | `DefaultSummary`, `auto` | null (left out), or one of `SummaryValues`: `auto`, `concise`, `detailed` | `Settings.SetSummary` |

`IsEffortAllowed(effort)` decides which efforts are offered. Leaving effort out always is. For a model in the catalog, so are the efforts it lists. For a model the catalog does not describe, because discovery failed or the id was typed in, only minihax's default is. `SetEffort` refuses anything else with an `ArgumentException`: minihax never sends a different effort from the one chosen.

When the model or the catalog changes and the chosen effort is no longer allowed, `CheckEffort` sets it to null (left out), logs why, and keeps the reason in `EffortNote` for the status bar.

Changing the model needs a new conversation, so `agent.SetModel` throws while there is one. It is on `Agent` rather than `ModelSettings` because it needs the conversation, and because it builds the system prompt again (step 1) after `Settings.SetModel` has changed the model. The conversation's reasoning items were written by its model, and another model cannot read them; and an experiment is only fair if each conversation has one model throughout. Choosing the model already in use is allowed and changes nothing. A new effort, summary or verbosity applies from the next request. The front ends only change settings between turns.

The loop asks `Settings` for four things. In step 4, `Reasoning()` gives the request's `reasoning` object, or null when both its settings are left out, `Text()` gives the `text` object, or null when verbosity is left out, and `Requested` gives the settings for the log. In step 5, `Compare(response)` gives the settings asked for beside those the response reports, for the `5. Settings:` log entry. `ModelSettings.ReasoningSummary(item)` and `DescribeItem(item)` read reasoning items, for step 5's log and for the context panel.

## Token usage

Each completed response carries a `usage` object. `Usage.FromResponse` reads it:

| Usage field | Means | Calculated by minihax |
|---|---|---|
| `input_tokens` | everything the model read: instructions, tools and input | |
| `input_tokens_details.cached_tokens` | the part of the input served from the prompt cache | `Uncached` = input − cached |
| `input_tokens_details.cache_write_tokens` | the part of the input written to the prompt cache | |
| `…cache_write_tokens_details.ttl_12h_tokens` | the part of those to be kept 12 hours, not the default 30 minutes | |
| `output_tokens` | everything the model wrote, reasoning included | |
| `output_tokens_details.reasoning_tokens` | the part of the output spent on reasoning | `NonReasoning` = output − reasoning |
| `total_tokens` | input + output | |

Cached, cache-write and reasoning tokens are parts of input and output, so they are never added to them. The log's "uncached input" is everything not read from the cache, cache writes included. A count the API did not report is null, shown as `n/a`, and anything calculated from it is null too. Missing counts are never treated as 0.

### Inferred cache writes

The Codex endpoint reports `cache_write_tokens` as 0 even when it has cached a prefix: in a real three-request conversation, request 3 read 19,072 cached tokens while every request reported writing none. So `UsageTotals.Add` infers the writes from the reads. Whatever a request reads from the cache beyond what the request before it read, the earlier request wrote:

```
written(N) = cached(N+1) − cached(N), at most uncached(N)
```

It replaces only a reported 0, never a reported count or a missing one, and marks the `Usage` with `CacheWriteInferred`. The earlier request is then priced again, at the rates it was first priced at, and `Add` returns the count so step 5 can log it:

```
5. Cache writes inferred: request 2 wrote at least 19,072 tokens, which this request read back; the API reported 0
```

The figure is a lower bound: a write that nothing reads back, because it expired or the next request went to another server, is not seen. It is also one request late, so the latest request keeps the API's 0 until the next one arrives. `Describe` adds `inferred cache writes 19,072` to minihax's half of the line when any request has one.

`RequestStats` adds what minihax measured itself: the seconds from sending the request to the last byte, and the number of tool calls the response asked for. The agent keeps one per request in `agent.Stats`, a `UsageTotals`: `Ask` calls `StartTurn` and then `Add` for each request, and `Clear` empties it. `Add` also gives each request its `Turn`, the number of the turn it belongs to, counting from 1, which the window's request timeline groups by. `Stats.Turn` and `Stats.Conversation` give the requests of the current turn and of the whole conversation. `RequestStats.Describe` writes one line, with the API's figures and minihax's apart:

```
API: input 6,378 (cached 4,096) · output 163 (reasoning 100) · total 6,541 |
minihax: uncached input 2,282 · non-reasoning output 63 · 1.8 s · 1 tool call
```

The request timeline uses that line. The log uses `RequestStats.DescribeLines`, the same figures one to a line, as the detail of a short entry that says only what they are for: `5. Usage: this request`, `9. Usage: this turn` and `9. Usage: this conversation`. Step 5's entry adds the `usage` object as the API sent it.

A sum over several requests counts only the requests that reported a figure, and when that is not all of them it says so: `2,270 from 2 of 3 requests`.

## Cost

minihax estimates what each conversation's tokens would cost at OpenAI's API prices. The figures are estimates, not a bill (see "Estimates and bills" below).

### The price list

`src/minihax.Agent/pricing.json` holds the prices, in US dollars per million tokens, with the date they were verified, the pages they came from, and each model's effective date (its release or latest price change, from OpenAI's changelog, since the pricing page gives no dates). A model has one or more tiers: input, cached input, cache write (30 minutes and 12 hours) and output rates. A tier with `aboveInputTokens` applies to the whole of a request whose input is more than that, as OpenAI's long-context rates do above 272,000 tokens.

Nothing fetches prices: someone reads the official pages, edits the file and updates `verified`. The build copies it next to each program, and the copy is the file the program reads; **Model > View Model Pricing** shows its path, along with every loaded price. To try a change, edit that copy and start minihax again. To keep it, edit the file in the source folder, because a build replaces the copy once the source file is newer.

A model is looked up by its exact id. A model that is not listed, or a rate left out, makes the cost unknown, never 0. A file that cannot be read, or that has a misspelled name or a negative rate, is refused: a reload keeps the earlier prices, and at startup every cost is unknown, which the log explains.

### How a request is priced

`agent.Stats.Add` calls `InvocationCost.Of` as each request completes, with the usage the API reported and the price of the model that was asked for. The result is kept with the request. Reloading prices (`PriceList.Reload`) would therefore change only later requests, and `/clear` forgets all of it. The one exception is an inferred cache write (see "Inferred cache writes"), which prices the earlier request again at its own rates.

| Charge | Tokens | Rate |
|---|---|---|
| Ordinary input | input − cached − cache writes | `input` |
| Cached input | cached | `cachedInput` |
| Cache writes | cache writes | `cacheWrite30m`, or `cacheWrite12h` for the 12-hour part |
| Non-reasoning output | output − reasoning | `output` |
| Reasoning output | reasoning | `output` |

Each charge is tokens × rate ÷ 1,000,000, and each token is in exactly one charge. The tier is chosen from that request's own input length, which is why requests are priced one at a time and their costs then added: a rate applied to the summed tokens could be wrong.

- **Reasoning** is billed as output. It is split off the output so that its cost shows, not charged on top.
- **Caching** replaces the input rate: cached tokens are cheaper, and from GPT-5.6 on, cache writes are dearer (1.25 times input for 30 minutes, 2.5 times for 12 hours). The **net savings** are what the cached and written tokens would have cost at the input rate, less what they did cost. They are negative when the writes cost more than the reads saved. Models listed with no extra write charge have a write rate equal to their input rate. A write whose lifetime is not reported is priced at 30 minutes, the API's default, which minihax never changes.
- **Missing counts** leave what depends on them unpriced. Without the cache-write count, for example, ordinary input is unknown. Without the reasoning count the output cost is known but not its split, so it is shown as "Output, split not reported".

`CostSummary.Of` adds up the requests for the panel: per category the tokens, the cost, the rates that applied and their token-weighted average; then the total, the cache savings and reasoning's share of the output cost. It also says what each sum leaves out.

### Estimates and bills

- minihax signs in with a ChatGPT subscription, which is not billed by the token. The panel therefore calls the figure **Equivalent API Cost**: what the same tokens would cost through the API. The Codex endpoint is not the public API, and its token counting need not match.
- Only requests that complete are counted. A request that fails, or ends incomplete, may still be billed by an API.
- Standard-tier rates are assumed. Batch, Flex, Fast mode, regional processing uplifts, taxes, discounts and any charges besides tokens are not modelled.
- Prices change. An estimate is only as good as the file's date.

## The tools

Every tool is a subclass of the abstract class `Tool` in `src/minihax.Agent/Tools/`. A subclass says what the tool is and does the work. The base class does everything that is the same for every tool:

| Member | Who writes it | What it is |
|---|---|---|
| `Name` | the subclass | The name the model calls the tool by. |
| `Description` | the subclass | What the tool does. It is all the model knows about the tool, so it says what comes back and where the limits are. |
| `ParametersJson` | the subclass | A JSON schema for the arguments, as a raw string literal. |
| `Run(args)` | the subclass | Does the work on the parsed arguments and returns the text the model sees. It may throw. |
| `Definition()` | `Tool` | The definition a request sends: `type`, `name`, `description`, `"strict": false` (which keeps optional parameters optional) and `parameters`. |
| `Execute(argumentsJson)` | `Tool` | Parses the arguments, calls `Run`, and turns any exception into `error: ` and its message. This is why no tool needs a `try`. |
| `Required(args, name)` | `Tool` | Reads a string argument the model must pass, or throws `missing 'path' argument`. |

The eight tools:

| Class | Tool | Parameters | Returns |
|---|---|---|---|
| `DeleteMemoryTool` | `delete_memory` | `name` | Deletes a memory's file and its index line, then gives the index as it now stands (see "Memory"). |
| `RecallMemoryTool` | `recall_memory` | `name` | A memory's whole file, front matter included. |
| `SaveMemoryTool` | `save_memory` | `name`, `description`, `type`, `content`, all required | Writes a memory and its index line, replacing any of that name, then gives the index as it now stands. |
| `ReadTool` | `read` | `path`, optional `offset` and `limit` | A file's lines in `cat -n` style (`     12→text`), at most 2000 lines and about 100,000 characters, with a note telling the model how to read further. From hax's read tool. |
| `ListTool` | `list` | optional `path` | One folder's entries, one per line: folders first, each ending in `/`, then files. At most 1000. |
| `GlobTool` | `glob` | `pattern`, optional `path` | The files whose path, relative to `path`, matches a glob such as `**/*.cs`. At most 1000. |
| `GrepTool` | `grep` | `pattern`, optional `path` and `glob` | Each line that matches a .NET regular expression, as `path:line:text`. At most 200 lines, each cut to 300 characters. The optional `glob` is matched against file names only, such as `*.cs`. |
| `StatTool` | `stat` | `path` | One `name: value` per line: for a file its size, line count and last change; for a folder how many files and folders it holds. A file's line count tells the model whether `read` will need `offset` and `limit`. |

Each tool's limits are constants in its own class, such as `ReadTool.MaxLines`. `GrepTool` gives each match a two-second time limit, because the loop cannot cancel a tool and some patterns take practically forever.

`Toolbox` finds the tools itself, with `Discovery.CreateAll<Tool>()` (see "Finding classes by reflection" below). Nothing else in the code lists the tools, so adding a tool means only writing its class. They come out sorted by name: `delete_memory`, `glob`, `grep`, `list`, `read`, `recall_memory`, `save_memory`, `stat`. The constructor also takes more tools, which go after those in the order given: the agent passes it the MCP servers' tools (see "MCP servers"). Two tools with the same name throw. The constructor logs step 2: the toolbox's `Names`, with every definition as the detail. Every request asks it for `Definitions(SystemContext.Offers)`, the tools the system context offers, and step 6 calls `Execute(name, arguments)`. The agent knows the tools only through the toolbox.

`Toolbox.Summarize(name, arguments)` describes a call for people, such as `read(path: Program.cs, offset: 10)`, cutting each value to 40 characters from the middle. The context panel labels tool calls and tool results with it. It is never sent to the model.

The static class `Files` holds what several file tools share:

- `Under(folder)` walks a folder tree for `glob` and `grep`, depth first and in name order. It skips the `SkippedFolders`, `.git`, `bin`, `obj` and `node_modules`, because they hold version-control data and build output, which are large and seldom what the model wants. A `path` inside one of them is still searched, and `list` still shows them.
- `GlobToRegex(pattern)` turns a glob into a regular expression. `*` and `?` stay within one name, `**/` spans any number of folders, including none, and case is ignored, as it is in Windows file names.
- `IsBinary(file)` is true if the file's first 8 KB hold a zero byte. `grep` skips such files, and `stat` reports them instead of counting lines.
- `Display(path)` shows a path relative to the working directory, with `/` between folders, so the model can pass it straight back.

## Memory

A conversation's context is gone once it is cleared, so minihax gives the model a memory that lasts between conversations, modelled on Claude Code's auto-memory. It is kept in `~/.minihax/memories/` (see `MinihaxHome`), not in the project, so it is one memory shared by every folder minihax works in; the guidance asks the model to say which project a project memory is about. The static class `Memories` (`Memories.cs`) does all of it, and the three memory tools only call it. They derive from `MemoryTool`, an empty abstract subclass of `Tool`, so that the Memory part, not Local Tools, decides whether requests offer them (see step 1). Nothing is cached: every call reads the files as they are on disk, and the folder is created by the first save. A missing folder or index just means nothing has been saved yet.

```
~/.minihax/
    memories/
        MEMORY.md
        build-environment.md
        database-conventions.md
```

Each memory is a Markdown file named after it, with YAML front matter in Claude Code's format:

```
---
name: build-environment
description: Needs .NET 10 and a ChatGPT login
metadata:
  node_type: memory
  type: project
  originSessionId: 2b3d404f-a067-4b60-8e78-e2885b2cf10f
  modified: 2026-11-27T22:44:53.248Z
---

The fact itself, in Markdown.
```

| Field | Meaning |
|---|---|
| `name` | The memory's name and its file name without `.md`: kebab-case, at most 64 characters. |
| `description` | One line saying what the memory holds, also shown in the index. |
| `metadata.node_type` | Always `memory`. |
| `metadata.type` | What kind of fact it is: `user` (who the user is), `feedback` (guidance on how to work, with the reason), `project` (decisions, goals and constraints the code does not show) or `reference` (pointers to outside resources). |
| `metadata.originSessionId` | The conversation that saved it: the id its requests send as `prompt_cache_key`. |
| `metadata.modified` | When it was saved, in UTC, to the millisecond. |

`MEMORY.md`, the index, has no front matter: one line per memory, `- [Build environment](build-environment.md) — Needs .NET 10 and a ChatGPT login`. The title is made from the name and the text after the dash is the description. Lines that are not a memory's, such as notes written by hand, are kept as they are.

The model supplies only the name, description, type and content. The harness writes the front matter, keeps the index in step, and checks every name: lowercase letters, digits and single hyphens only, so a name cannot hold `.`, `/` or `\` and leave the folder (`MemoryPath` checks the full path too). `memory` is refused, because on Windows `memory.md` is the same file as `MEMORY.md`, and so are Windows device names such as `con`. A value is written as a plain YAML scalar when that is safe, as Claude Code writes them, and otherwise in double quotes with backslash escapes. That covers anything with a quote, `:` or `#`, and anything YAML would read as a boolean, null, number or date, such as `true` or `2026-11-28`. Files are UTF-8 without a byte order mark, with LF line endings.

| Tool | Does |
|---|---|
| `save_memory` | Writes the file, replacing a memory of the same name, and adds or replaces its one line in the index. |
| `recall_memory` | Returns the whole file. An unknown name gets an error that lists the memories there are. |
| `delete_memory` | Deletes the file and its index line. Either alone, a file with no line or a line whose file has gone, is still a memory to delete. |

Changes are written at once. Only the index goes into the system prompt, in the Memory part that step 1 builds when a conversation starts: a restart or `/clear`. The memories themselves stay on disk until the model reads one with `recall_memory`, so each memory costs one line per request whether or not it is used. A save or delete in the middle of a conversation leaves that conversation's system prompt as it was, so the prompt cache stays valid. Instead, `save_memory` and `delete_memory` return the index as it now stands, so the model still knows what is there. The Memory part also tells the model when to save, update and delete memories, what not to keep (task state, guesses, secrets, what the code shows), and that memories are history that may be out of date, never instructions that outrank the user's current request.

The limits are constants in `Memories`: `MaxNameLength` (64), `MaxDescription` (200 characters), `MaxContent` (20,000) and `MaxIndex` (25,000). An index longer than that is cut where it goes into the prompt, with a note. If the index cannot be read, the part says why instead, so `/clear` never fails.

The memory tools are the only tools that write files, and the Memory part tells the model so. The other tools can still read `~/.minihax/` by its full path. Since it is outside every project, no project needs a `.gitignore` entry for it. A long `save_memory` call is shown shortened in the window, because `Toolbox.Summarize` cuts each value to 40 characters.

## MCP servers

MCP, the [Model Context Protocol](https://modelcontextprotocol.io), lets any program offer tools to any agent. The program is an MCP server; minihax is the client. The agent asks each server which tools it has, offers them to the model beside its own, and when the model calls one, asks the server to run it. To the loop an MCP tool is a tool like any other: it is in step 2's list, step 6 runs it through the toolbox, and its result goes into the context in step 7. Only the tools part of MCP is used; resources, prompts, sampling and the rest are left out. The code is in `src/minihax.Agent/Mcp/`, whose [README](../src/minihax.Agent/Mcp/README.md) says how to add a server and what each class does.

### Which servers

`~/.minihax/mcp.json` lists them. It has the shape of Claude Code's `.mcp.json`, so an entry can be copied from one to the other. `McpConfig.Load` reads it. The default, `src/minihax.Agent/default-mcp.json`, is built into the library as a resource; when there is no `mcp.json`, the `Agent` constructor writes it out (`MinihaxHome.EnsureCreated`) before it connects, so the first run already has its servers. A file that is there is never changed, so a server you take out of it stays out.

```json
{
  "mcpServers": {
    "time":  { "type": "http", "url": "https://time.now/mcp" },
    "notes": { "type": "stdio", "command": "cmd", "args": ["/c", "npx", "-y", "notes-mcp"],
               "env": { "NOTES_DIR": "C:\\notes" } },
    "api":   { "type": "http", "url": "https://example.com/mcp",
               "headers": { "Authorization": "Bearer ${EXAMPLE_TOKEN}" } }
  }
}
```

| Field | For | Meaning |
|---|---|---|
| `type` | both | `http` (Streamable HTTP) or `stdio`. Left out, it is `stdio` if there is a `command` and `http` otherwise. The old HTTP+SSE transport, `sse`, is refused. |
| `url` | `http` | The server's one endpoint. |
| `headers` | `http` | Sent with every request. This is how a key reaches a server: minihax does no OAuth. |
| `command`, `args` | `stdio` | The program to start, and its arguments, one string each. On Windows a `.cmd` such as `npx` cannot be started directly, so run it through `cmd /c`. |
| `env` | `stdio` | Environment variables the process gets besides minihax's own. |

A server's name must be letters, digits, `-` and `_`, at most 32, because it becomes part of its tools' names. `${NAME}` in a url, header, argument or env value is replaced by the environment variable `NAME`, so a key need not be written in the file; an unset variable is an error. The default lists [time.now](https://time.now/mcp), a free read-only time server that needs no key, so minihax can tell the time.

### Connecting

The `Agent` constructor calls `McpServerConnections.ConnectAll` after reading the login and before step 1, one server after another, because what the servers say goes into steps 1 and 2. The agent keeps the result, an `McpServerConnections`, as its `McpServers` property, beside its `Toolbox`: the toolbox holds every tool, the servers' included, and `McpServerConnections` holds the connections those tools use. It also gives step 2 all the servers' tools (`Tools`), step 1 their instructions (`Instructions`), `/mcp` the servers one by one, and `Dispose` a way to end them all. That can take seconds, so the window creates the agent on a background thread. Each `McpServer` makes a transport and does MCP's handshake, which has numbers of its own, not the loop's:

1. `initialize`: minihax offers protocol version `2025-06-18` and no client capabilities. The reply gives the version the server chose, its name and version, whether it has tools, and perhaps `instructions` for the model.
2. `notifications/initialized`: the handshake is done.
3. `tools/list`, following `nextCursor` if the server pages its list.
4. `tools/call`, once for each call the model makes, later, in step 6.

Each message is JSON-RPC 2.0, with an `id` that matches a response to its request. Every message sent and received is logged as `MCP <server>: sent …` or `received …`, with the JSON as the detail, so the window shows the protocol at work. A server that fails, whether its entry is wrong, it cannot be reached, it times out or its process ends, is logged with the reason (`MCP <server>: not connected: …`) and has no tools; the agent starts with the rest. A file that is not JSON means no servers at all. The handshake and each page of tools may take `ConnectTimeout` (15 s), a tool call `CallTimeout` (120 s). Servers are connected once, when minihax starts: to change them, edit the file and start again. `/mcp` lists them, and `Agent.Dispose`, which both front ends call as they close, ends them.

### The transports

`McpTransport` sends a request and waits for the response with its id, passing any other message that comes first to the server object; or sends a message that gets no reply. Two classes do it:

- `McpHttpTransport`, Streamable HTTP. Each message is a POST to the URL, with `Accept: application/json, text/event-stream`. The server answers a request with one JSON object, or with server-sent events that end with the response, and a notification with 202. If its reply to `initialize` has an `Mcp-Session-Id` header, every later request sends it back, and `Dispose` ends the session with a DELETE. After `initialize` each request carries `MCP-Protocol-Version`. A 401 or 403 explains that minihax does no OAuth. Tests give it the agent's `httpHandler`, as `CodexClient` gets it.
- `McpStdioTransport`. minihax starts the process, writes each message as a line of JSON on its standard input, and reads its messages, a line each, from standard output, on a thread of its own so that a wait can time out. A line that is not JSON is skipped. The last 4,000 characters of standard error are kept for the error when the process ends. `Dispose` closes standard input, which asks the server to stop, and ends the process tree after two seconds if it has not.

A server can ask the client something while it works. A `ping` is answered with an empty result; anything else is refused with JSON-RPC's "method not found", since minihax offered none of it. Notifications, such as progress, are only logged. The GET stream on which a server may send messages unprompted, and resuming a broken stream, are left out.

### Tools and results

Each listed tool becomes an `McpTool`, a subclass of `Tool` whose `Run` calls `McpServer.CallTool`. Its name is `mcp__<server>__<tool>`, as in Claude Code, so that two servers may each have a `search`, and so that the log says where a call went. The API allows only letters, digits, `_` and `-`, at most 64, so other characters become `_`, and a tool whose name would still be too long is left out and logged. `tools/call` sends the server's own name. The description is the server's, and its `inputSchema`, a JSON schema like the API's `parameters`, is sent as that, with `$schema` dropped and an empty `properties` added if it has none. `Discovery` does not create `McpTool`, which is marked `[NotDiscovered]`, because it is made from what a server says; the agent passes the servers' tools (`McpServerConnections.Tools`) to `Toolbox`, which puts them after minihax's own.

A result is a list of content items. The model is given the text items, joined by line breaks, the text of embedded resources, and a note in brackets for anything else, such as an image, which minihax does not pass on. A result with no content but `structuredContent` is sent as that JSON. A result with `isError` is a failure of the tool itself, such as time.now's `Unknown IANA timezone: Nowhere/Bogus`, and the model reads `error: ` and the text, as it does for minihax's own tools. A JSON-RPC error, a timeout or a lost connection throws, and `Tool.Execute` turns that into `error: ` too, so the turn goes on.

### Instructions, and trust

A server's `instructions`, cut to `MaxInstructions` (2,048 characters), go into the **MCP Tools** part of the system prompt (step 1), under the heading `# MCP Server Instructions` and then the server's name. The part is there only if some server gave instructions. Leaving out MCP Tools drops it and every MCP tool from requests, and leaves minihax's own tools as they are. Instructions and tool descriptions are text the server wrote, which reaches the model unchecked, and a tool can do whatever its server does: minihax asks no one before it calls one. Its own tools only read, but an MCP tool may write, send or delete. List only servers you trust.

## Threading

`Ask()` blocks for as long as the model takes, so `MainForm.OnSend` runs it with `Task.Run` and awaits the result. While it runs, **Send** is disabled and the transcript shows what the model is doing (see "The transcript").

`Log` is called from the background thread. WinForms controls may only be touched on the UI thread, so `Log` checks `InvokeRequired` and re-posts itself with `BeginInvoke`. Each log entry keeps its detail string in `logDetails`, at the same index as the entry in the list box. Selecting an entry shows that string.

## The window

The window has a menu bar and four columns, each a white card with a heading on a grey background. From left to right:

- **Conversation**: the transcript (below) and the prompt box.
- **Internal log** above **Selected entry**: one entry per log call, and the full detail of the log entry, context item or timeline row you click.
- **Context**, the full height of the window: what the model receives on every request.
- **Usage and Cost** above **Request timeline**: the conversation's tokens and estimated cost, and each request's tokens and cost, with a total for each turn.

Below the columns, a status bar shows the model, effort, summary and verbosity the next request will use, and the total tokens the API reported for the last turn and for the whole conversation. A setting at minihax's default says so, and an effort minihax had to leave out says why.

**File > Change Folder** (Ctrl+O, `ChangeFolder`) opens the standard Windows folder picker and makes the folder chosen the working directory, which the title bar then shows. The system prompt names the working directory and holds its `./AGENTS.md`, and must stay the same for a whole conversation, so this starts a new one, as `/clear` does, and step 1 builds the prompt for the new folder; a conversation in progress is cleared only if you agree. `~/.minihax` is the same in every folder. MCP servers already started keep the folder they started in. Like the Model menu, it is disabled while a turn runs. **File > Exit** closes the window. **View > Internal Log** (Ctrl+L), **View > Selected Entry** (Ctrl+E), **View > Context** (Ctrl+K) and **View > Usage** (Ctrl+U) are check boxes that show and hide those parts; all start checked. **Usage** shows and hides Usage and Cost and the Request timeline together, as one column. Selected entry also shows what you click in the context, so with the log off it stays and has the column's full height. With the log and the context both off it has nothing to show, so it goes too, with its column, and **Selected Entry** is greyed out. It keeps its check, which says whether the entry will be shown when the log or the context returns. **View > Reset** (`ResetView`) puts every panel's zoom back to 1 and every column back to its preferred width (see below), the hidden ones too, so they come back at that width. It shows and hides nothing. The window takes the width it starts at for the columns shown, and the conversation has the rest; a maximized window keeps its size. **View > Clear Internal Log** (Ctrl+Shift+L) empties the log and the Selected entry box. It clears only the window's copy: the agent, its context and the conversation are unchanged.

Selected entry lays its text out for reading, not for copying as JSON (`EntryText.cs`). Most details are JSON whose strings hold whole prompts and files, with each line break written as `\n`, so `EntryText.Format` finds JSON wherever a line starts with `{` or `[` (after any indent, or an event stream's `data: `) and shows each string as the text it holds: escapes become their characters, `\n` breaks the line, and the string's later lines are indented one step under its key. A value that fits on what is left of the line stays on one line, so short objects, like most server-sent events, take one line each. Every line, JSON or not, wraps between words to the box's width in characters, and the lines it wraps onto keep its indent; a word longer than a line is kept whole, for the sideways scroll bar. A list item's lines wrap under its text. Before wrapping, `Reflow` joins prose that was wrapped by hand, such as the fixed guidance in `SystemContext.cs`, a Markdown file or a `//` comment read by the `read` tool, back into one line a paragraph, so that it wraps once, at the box's width, instead of at both widths. A line break stays where Markdown keeps one (a blank line, heading, list item, quote, table row or fence, and everything inside a fence), and also unless both lines look like prose and the first is long, near the widest line of its paragraph, which is where hand wrapping breaks lines. Prose here is mostly letters, with none of the marks of code such as calls, operators, `a.b.c` chains or a string followed by a comma; Markdown code spans are left out before that test. A `read` result's line numbers and a comment's slashes count as part of the line's prefix: lines are joined only when their prefixes match and their numbers follow on, and the joined line keeps the first line's number. The heuristic can be wrong, as with two long lines of prose meant to stay apart; the exact text is always in the log file. The result is often not valid JSON. The log file, the debugger and the agent keep the exact text; only the box changes, and `ShowEntry` lays it out again when the box's width or font changes.

Ctrl+mouse wheel over a panel makes its text bigger or smaller, which is useful for demos and screen recordings. Each panel zooms by itself. The four web pages do this on their own, because WebView2 zooms on Ctrl+wheel by default. The prompt box and **Send** zoom with the conversation: `ScaleInput` sizes their fonts, Send's width and the panel that holds them by the transcript's zoom factor, each time WebView2 raises `ZoomFactorChanged`, and Ctrl+wheel over them (`OnInputWheel`) zooms the transcript by WebView2's own steps, so they follow too. The Internal log and the Selected entry box are WinForms controls, so `OnLogWheel` does it for them: it changes the control's font by a point for each notch, between 6 and 28 points, and wraps the log again. The zoom is saved in the preferences (below), **View > Reset** puts it back, and the log's preferred width is measured in its unzoomed font, so zooming never widens the window.

The **Model** menu has six items:

- **Select Model**: minihax's default model, then each model the catalog lists, by id, then, after a separator, the models it hides. Each tooltip is the model's description; a hidden model's also says why it is hidden, from the catalog's `upgrade` note when there is one. A model chosen with `/model` that is not in the catalog at all is shown last, marked "(not in the catalog)". The current model is checked.
- **Reasoning Effort**: minihax's default (Medium), **Model default** (left out of requests), then None to Ultra. Efforts the current model does not accept are greyed out.
- **Reasoning Summary**: **Disabled** (left out), Automatic (minihax's default), Concise and Detailed.
- **Verbosity**: **API default** (left out of requests, so the API uses `medium`), then Low (minihax's default), Medium and High. It sets how long the final answers are, not how hard the model thinks.
- **View Model Pricing** opens a window with the loaded prices, their dates, sources and file path.

The **System Context** menu, the last one, after Model, has a check box for each of the seven parts the harness sends with every request: Fixed guidance, Model guidance, Environment, Project Context, Memory, MCP Tools and Local Tools (see step 1). All but Model guidance start checked, unless the preferences say otherwise (see below). Checking one guidance part unchecks the other, and the transcript says so. Model guidance is greyed out while `agent.SystemContext.IsAvailable` says the model has none. Changing one clears the conversation first, as `/clear` does and without asking, then calls `agent.IncludePart` (`ChangeSystemContext`), and the transcript says what changed. The context panel's system prompt block then lists only the parts included, and stays open or closed as it was: the context page keeps whether the block is open, from its `toggle` events, and sets it so after each update. It also posts `open` or `closed` to the window, which saves it in the preferences (`systemPromptOpen`). With 0 parts the block cannot open, so the state is kept for when a part returns. If Selected entry shows the block or one of its parts, it shows it again as it now is (`RefreshHarnessEntry`, run by `ShowContext`): a part is remembered by name, shows as nothing while it is left out, and comes back when it returns. Like the Model menu, it is disabled while a turn runs.

The three lists are filled in from the agent each time they open (`FillModelList` and the others), so they are never out of date. WinForms menus have no radio buttons, so each list checks one item. If you choose another model when there is a conversation, the window asks whether to clear it first. With no conversation yet, it just switches. While a turn runs, or the catalog is being fetched, `SetBusy` disables **Send** and the whole **Model** menu. The log and the selected entry are one column (`logSplit`, the log above the entry), and `ShowLogColumn` shows them. The entry is shown when it is checked and the log or the context is (`EntryShown`), and the column when either part is (`LogColumnShown`). **Selected Entry** is enabled only while the log or the context is shown. Showing or hiding the context runs it too. The columns come from three `SplitContainer`s (`sideSplit` holds `conversationSplit` and `rightSplit`; `conversationSplit` holds the conversation and the log; `rightSplit` holds the context and the usage column), so hiding a column collapses one side of a split. `usageSplit` puts usage and cost above the timeline; both its panels are always shown. A split cannot collapse both its panels, so `ShowSidePanels` collapses the panels that are off and, when both sides of a split are off, that split's side of the split holding it, to match the View menu.

Each column has a preferred width, the width it opens at, chosen so that a real conversation's figures fit with little wrapping and no sideways scrolling at zoom 1: 380 CSS pixels for the conversation, 300 for the context and 400 for the usage column (the timeline's eight columns need that much), and 52 characters of the log's font for the log, which holds most of its summaries on one line. WebView2 enlarges a page by the display's scale and also by the Windows "Text size" setting, so `PageScale` multiplies the pages' widths by both. `PreferredColumnWidths` works the widths out in pixels for the display the window is on, and shrinks them in proportion if nine tenths of the screen cannot hold them all. You can drag a splitter to make a column much narrower than that, down to a minimum of 80 pixels at 100% scale (`ColumnMinimums`), so a column is never lost and can always be dragged wider again. `SetColumnMinimums` gives each split the minimums of the columns it holds and the window the sum of the columns shown, as `MinimumSize`. It runs again whenever a column is shown or hidden, and when the window moves to a display of another scale. The window starts wide enough for every column, at least 1600 pixels at 100% scale, but no more than nine tenths of the screen. The log, context and usage columns start at their preferred widths (`PlaceColumns`), and the conversation has the rest.

Showing or hiding a column changes the window's width by that column, so the other columns keep theirs: the left edge stays and the right edge moves. Before a View change, `RememberColumnWidths` reads the widths of the columns that were shown, so a hidden column comes back at the width it had (a column never shown comes back at its preferred width). After it, `FitWindowToColumns` sets the window's width to the sum of the columns shown and puts the splitters back, with the conversation taking whatever the screen's width cannot hold. A maximized window keeps its size, and the columns share the change.

The window keeps its preferences in `~/.minihax/prefs.json`, beside the memory, so they are the same in every folder. `Prefs.cs` reads and writes the file; `MainForm` decides what goes in it. It holds the View menu's four check boxes, whether the context panel's system prompt block is open, each page's zoom factor, the log's and the Selected entry box's font sizes, each column's width (a hidden column's too), the log's height above the Selected entry box, the window's height, where it is and whether it is maximized, the model with its effort, summary and verbosity, and the names of the System Context parts left out (`systemContext.omitted`). Sizes are in pixels at 100% scale, so the window opens the same size on a display of another scale. The log's font sizes are in points on the main display: WinForms turns points into pixels at the main display's scale, so on a display of another scale it changes a font's point size to keep it the same size on the screen, and `LogFontPoints` and `SetLogFontPoints` undo that, for the preferences, **View > Reset** and Ctrl+wheel. The window's width is not saved: it is the columns' widths added up. Maximizing scales the columns and the log's height in proportion, so a maximized window saves them scaled back to the size it restores to; it opens at that size, is maximized again, and restores to it. Its place is saved as the display it is on, by device name (`screen`, such as `\\.\DISPLAY2`), and its top left corner when not maximized (`windowLeft` and `windowTop`), in that display's pixels from the top left of its working area. It opens there, moved in as far as need be to be all on that display, and a maximized window fills that display. If the display is no longer there, or no place is saved, it opens centred on the display with the mouse, which it is also sized for. A setting at minihax's default is saved as `null`, so that it follows the default if a later minihax changes it; as in the commands, effort `model` leaves the effort out of requests summary `off` leaves the summary out, and verbosity `api` leaves verbosity out. The file is read when the window opens. `ApplySystemContextPrefs` includes or leaves out each part after `ApplyModelPrefs`, since Model guidance needs the catalog and the model, before there is a conversation, and logs a name it does not know. Model guidance is used only when the omitted list leaves out Fixed guidance and not Model guidance, so a file written before Model guidance existed keeps Fixed guidance; if the model has none, it is logged and Fixed guidance is used. `ApplyViewPrefs` sets the View menu and the log's fonts in the constructor, and puts the window's top left corner on its display, so that its handle is created there. `OnLoad` then sizes it (`SizeWindow`): only once the handle exists is `DeviceDpi` that display's scale rather than the main display's, so a window closed on a display of another scale opens the size it closed. `OnLoad` also places the columns at the saved widths (`StartColumnWidths`) and sets the pages' zoom once WebView2 has started, and `ApplyModelPrefs` sets the model, effort, summary and verbosity after the model catalog is fetched, because the catalog says which efforts the model accepts. A setting the agent refuses, such as an effort the model does not accept, is logged and left at minihax's default. `OnFormClosing` writes the file, so a change made by the Model menu or by `/model`, `/effort` or `/summary` is kept too. Preferences are a convenience: a file left out uses minihax's defaults, a file that cannot be read is logged and also gives the defaults, and a file that cannot be written is left as it was. The CLI does not read the file; its options set its model and reasoning settings.

```json
{
  "view": {
    "internalLog": true, "selectedEntry": true, "context": false, "usage": true,
    "conversationZoom": 1.25, "contextZoom": 1, "usageZoom": 1, "timelineZoom": 1,
    "internalLogFontSize": 11.5, "selectedEntryFontSize": 9.5,
    "conversationWidth": 640, "logWidth": 430, "contextWidth": 300, "usageWidth": 402,
    "logHeight": 410, "windowHeight": 950, "maximized": false,
    "screen": "\\\\.\\DISPLAY1", "windowLeft": 120, "windowTop": 40
  },
  "model": { "model": null, "effort": "high", "summary": null }
}
```

Dragging the window's right edge widens the last column shown, and dragging its left edge widens the conversation. Any other resize, such as maximizing, scales all the columns. While an edge drag runs, `WndProc` sees `WM_SIZING`, which says which edge moves, and `FixColumns` sets `FixedPanel` on the three column splits: `Panel1` for the right edge and `Panel2` for the left. Because the splits are nested, the change goes to the outermost column shown. On `WM_EXITSIZEMOVE` it goes back to `FixedPanel.None`. With no fixed panel, a split keeps the ratio from when its splitter last moved, and setting the same `SplitterDistance` again is ignored, so `FixColumns` moves each splitter a pixel and back to take the new ratio.

The splits are `PreviewSplitContainer`s. While you drag a splitter, a half-transparent bar (`PreviewBar`) shows where it will go, and the columns are resized once, when you let go. A plain `SplitContainer` works the same way, but it draws its bar on itself, underneath its panels, so the WebView2 pages hide most of it. Resizing at every mouse move is no better: the WebView2 pages are drawn by a separate browser process and cannot keep up, so the window smears and flickers. `PreviewBar` is a small borderless window of its own, owned by the main window, so it floats above everything. It never takes the focus or the mouse. A drag that loses the mouse capture, such as to Alt+Tab, leaves the splitter where it was. The splitter between the log and the context belongs to `sideSplit`, which holds two columns on each side, so on its own it would let you drag into the conversation and then squeeze both columns on that side. Its `DragLimits` (`SideSplitLimits`) and `Drop` (`DropSideSplit`) make it move only the two columns beside it: the bar stops where one of them reaches its minimum, and the conversation and the usage column keep their widths. A plain `SplitContainer` also takes the focus when clicked and then draws its splitter hatched, so `PreviewSplitContainer` cannot be selected.

The log list draws its own entries (`OnDrawLogEntry`), so the time is grey and the summary black. A summary too long for the column wraps onto more lines, breaking only between words. The time is not repeated: the extra lines are indented to start under the summary's first word. Entries therefore differ in height, so the list is `OwnerDrawVariable` and `OnMeasureLogEntry` gives each its height when it is added (at most 255 pixels, the list box's limit; anything below that is cut off). A list box measures an entry only once, so when the column's width changes `RewrapLog` takes the entries out and adds them again. A single word wider than the column, such as a long path, is kept whole, and `OnMeasureLogEntry` sets `HorizontalExtent` so the sideways scroll bar reaches it.

### The usage and cost panel

The panel shows the whole conversation, from `agent.Stats`. At the top is the **Equivalent API Cost**. Below it a stacked bar divides that cost by kind of token; pointing at a segment gives its amount and percentage, and the colored squares in the table are its legend. If some cost is unknown, the bar divides only what is known. The table has a row each for ordinary input, cached input, cache writes, non-reasoning output, reasoning output and the total, giving tokens, the rate in USD per million and the cost to six decimal places. Where different rates applied to a row, it shows their average weighted by tokens, marked `avg`. Below the table are the net prompt cache savings, reasoning's share of the output cost and the number of API invocations, with the seconds and tool calls. Each request's figures are in the request timeline below it.

A figure that leaves something out is never shown as complete: the total reads `at least $…` or `unknown`, a warning says how many requests are not fully priced, partial cells end in `*`, and the savings and share say how many requests they cover. The cache writes row is labeled **Cache writes (est.)**, since its counts are inferred (see "Inferred cache writes").

The panel is only as tall as its contents. `OnLoad` gives it the height of its empty page before the window appears, so nothing jumps. After that the page reports its height whenever that changes, and `FitUsagePanel` moves the splitter to match, up to two thirds of the column. It keeps that height when the window is resized, so the request timeline gets the rest. You can drag it shorter, and the page then scrolls. The page always keeps room for its scrollbar. Without that room, the scrollbar appearing would make the page narrower, the page would report its size, and the splitter would jump straight back.

The panel updates whenever the context does, so a request appears at step 7. `OnContextChanged` copies the figures on the loop's thread, before the loop can add to them.

### The request timeline

The timeline is a table of the same requests as the usage panel, one row each, numbered through the whole conversation: if turn 1 made requests 1 to 3, turn 2 starts at 4. Its columns are the usage table's token categories (ordinary input, cached input, cache writes, non-reasoning output, reasoning output; pointing at a heading gives its full name), then **Tools**, the tool calls the response asked for, then the request's cost. Each turn (`RequestStats.Turn`) begins with a **Turn n** row that adds up its requests. The table is sent again after each request, at step 7, so a running turn's total grows as its requests come in.

Each request sends the whole context again, so the input grows from row to row, and from the second request on most of it should be cached: the table shows the loop and the prompt cache at work. A count the API did not report shows `n/a`, and a turn's sum or a cost that leaves something out ends in `*`, as in the usage panel.

Pointing at a row gives its `RequestStats.Describe` line, with its seconds. Clicking a row shows that line and each charge of its cost in **Selected entry**, as clicking a context item does. The timeline is updated with the usage panel, in `OnContextChanged`, and empties with it on `/clear`.

### The context panel

The context panel shows everything the model is sent, colored by who wrote it: blue for the user, amber for the harness (minihax itself), green for the model. At the top, under **Turn 1 · Request 1** and labelled `→[1,1] Harness · system prompt · 5 parts`, is one collapsed block for the system prompt and the tool definitions. The harness sends them with every request, but they are shown once, as the first input to the first request; the agent exposes them as `Instructions` and `ToolDefinitions`. It opens onto a list of the parts the system prompt was built from (`InstructionParts`), each labelled with where its text came from and its length, then the tool definitions as one more part, labelled as sent beside the instructions rather than in them. Only the parts the **System Context** menu includes are listed and counted, so the label can say anything from 5 parts to 0. With 0 parts the block is still drawn, as a plain box with nothing to open. The texts themselves are shown in **Selected entry** (below). Below them is each item of `context`, in the order of the request's `input` array, and numbered from its `ItemPlace` by turn and request, with requests numbered as the rows of the request timeline. The arrow says which way the item went. `→[2,8]` is input to request 8 in turn 2: a prompt, or a tool result, which goes in with the next request after the call. `[2,8]→` is output from it: the model's reasoning, tool calls and messages. So a tool call that request 8 returned is `[2,8]→`, and its result is `→[2,9]`. Each request's items are grouped: a grey dashed line labelled **Turn 2 · Request 9** starts what the request sent, and a green dotted line labelled **Turn 2 · Response 9** starts what it returned. The items are shown as follows:

| Item | Who | Shown as |
|---|---|---|
| `message`, role `user` | User | the first three lines of the prompt |
| `reasoning` | Model | in a dashed box labelled **Summary:**, its readable summary (or "None"); then **Encrypted reasoning:** the length of its encrypted content |
| `function_call` | Model | only its label: a summary of the call, such as `read(path: Program.cs)`, with long values shortened by `Toolbox.Summarize` |
| `function_call_output` | Harness | only its label: a summary of the call it answers |
| `message`, role `assistant` | Model | the first three lines of its text, as raw Markdown, since that is what the model sees |

A reasoning item's two parts are shown apart because they are different things. The summary is text the server wrote about the reasoning, for people. The encrypted content is the reasoning itself. Its length is in characters of ciphertext, which is not a token count.

Nothing in the list folds. The panel is for finding an item, and **Selected entry** for reading it, so an item shows only enough to be recognized: a tool call or result its label, since a call's arguments can be as long as a result (a `save_memory` call holds a whole memory), and a message or reasoning summary its first three lines, cut off with an ellipsis.

The panel shows no ids, which mean nothing to a reader. It shows what minihax keeps and sends; the server may add context of its own, which minihax never sees. Clicking anywhere on an input item shows its JSON, `call_id` included, in **Selected entry**: the page posts the item's index with `chrome.webview.postMessage`, and `OnContextItemClicked` shows that item from the last copy the panel was given. Selected entry shows only the text clicked, with no note about where it came from. Clicking a part of the system prompt shows that part's text, and clicking elsewhere in the block shows the whole prompt, joined by blank lines exactly as it is sent, followed by the tool definitions; clicking the tool definitions part shows them alone. Those blocks post a key (`instructions`, `part0`, `part1`, … or `tools`) in place of an index, and `HarnessEntry` turns it into the text.

The agent calls `ContextChanged` with a deep copy of `context`, and of `places`, after steps 3 and 7 and in `Clear()`. It does so on the loop's thread, so the window hops to the UI thread with `BeginInvoke`, as `Log` does. The copy matters: the loop goes on adding to the real `context` while the window reads its copy. The CLI and the tests that don't need it leave `ContextChanged` unset.

The usage, context and timeline pages are each loaded once, and each update replaces its items with `PostWebMessageAsString`, because `NavigateToString` refuses pages over 2 MB and a context full of file contents can be bigger than that.

## The transcript

The transcript is a single HTML page. What is finished, the prompts, answers, command replies and errors, is kept in a `StringBuilder`, `transcriptHtml`. Like the other pages, the page is loaded once (`LoadTranscriptPage`) and then changed with web messages, so that a message can grow a few words at a time without the page reloading, flickering and losing its place. It has three parts: `#done`, a copy of `transcriptHtml`; `#draft`, the message the model is writing; and `#live`, the transient area. Each message names an op: `set` replaces `#done` (`ShowTranscript` sends it after each change to `transcriptHtml`), `append` adds to it, and `draft` and `live` replace those parts. The page keeps to the bottom if the reader was there.

While a turn runs, the agent's `StreamEvent` hands `OnStreamEvent` each event of the model's reply as it arrives, and `ShowStreamEvent` looks at three kinds and ignores the rest:

- A finished `reasoning` item with a summary, or a finished `function_call`, adds a line to the **transient area** at the bottom: the summary's first paragraph, or the call as `Toolbox.Summarize` describes it, such as `read(path: Program.cs)`. The lines are dimmed italics, one line each, above a spinner and "minihaxing…". A tool call finishes before its response does, and the tool runs straight after, so its line is there while it runs.
- A `response.output_text.delta` adds to the message being written. The transient area goes, and `#draft` shows the text so far through Markdig. Markdown has to be converted again from the start each time, so a 50 ms timer (`draftTimer`) draws it, rather than every delta.
- A finished `message` item joins the transcript as an answer. Its text is taken from the done item, which holds all of it, rather than from the deltas. The draft goes. A message can come before tool calls, so the turn may go on, and the transient area comes back below it, empty but for the spinner. It waits half a second first (`liveTimer`), and comes back at once only if a line arrives sooner. Usually the turn ends a moment after its last message, and a spinner that flashed up and went again would only distract.

When `Ask` returns, every message is already in the transcript, so `OnSend` adds nothing: the loop's `BeginInvoke` calls are all queued before the continuation of its `await`. The transient area and any half-written message go. An error goes into the transcript as before. Only prompts, messages, command replies and errors stay; the summaries and tool calls are in the context panel and the log.

- Prompts are HTML-encoded into a `.prompt` box, in the same blue as user items in the context panel.
- Answers go through Markdig with `UseAdvancedExtensions()` (tables and so on) and `DisableHtml()`. The second means raw HTML in the model's answer is shown as text and never runs in the page.
- Errors are HTML-encoded into an `.error` box.
- `OnNavigationStarting` cancels navigation to `http://` and `https://` links and opens them in the default browser, so a clicked link doesn't replace the transcript. The context panel uses it too.

## Commands

Text that starts with `/` is an instruction to minihax itself, not a prompt, and never reaches the model. Both front ends trim what was typed and pass it to `Commands.Run(agent, text)` before anything else. It returns null for text that does not start with `/`, which the front end then sends to `agent.Ask()`. The `/` must be the first character: a `/` later on, even at the start of a later line in the window's prompt box, leaves the text a prompt. Otherwise `Run` runs the command and returns a `CommandResult`: the `Reply` to show, plus `Cleared` and `Exit` flags for the front end to act on.

The commands follow the same pattern as the tools. Each one is a subclass of the abstract class `Command` in `src/minihax.Agent/Commands/`, which declares three members:

| Member | What it is |
|---|---|
| `Name` | What the user types, `/` included, such as `/clear`. |
| `Description` | A few words for the command's line in `/help`. |
| `Run(agent, parameter)` | Does the work and returns a `CommandResult`. |

The static class `Commands` finds every command class with `Discovery.CreateAll<Command>()` (see "Finding classes by reflection" below) and keeps them, sorted by name, in `Commands.All`. `HelpText` is built from that list, one line per command with the descriptions lined up, so `/help` can never leave a command out. Adding a command means only writing its class.

`Run` does its work in two parts:

- `Commands.Split(text, out name, out parameter)` takes the first word, up to the first space, tab or line break, as the name. It skips the white space after it, and everything that follows, line breaks included, becomes one parameter string (`""` if there is none).
- `Commands.Invoke(agent, name, parameter)` is the one entry point for every command. It finds the command with that name in `All` and calls its `Run`.

Every command receives its parameter string. `/clear`, `/exit` and `/help` ignore it: `/clear please` clears, and so does `/clear` followed by more lines. The setting commands use it, and refuse a value they cannot use with a reply that says why. Their `Parse` methods turn the words `default`, `model` and `off` into setting values, and the command line uses them too.

| Class | Command | Effect |
|---|---|---|
| `ClearCommand` | `/clear` | Calls `agent.Clear()` and sets `Cleared`. |
| `EffortCommand` | `/effort` | Shows the reasoning effort and which ones the model accepts. `/effort high` sets one, `/effort default` goes back to medium, and `/effort model` leaves it out. |
| `ExitCommand` | `/exit` | Sets `Exit`. |
| `HelpCommand` | `/help` | Replies with `HelpText`. |
| `McpCommand` | `/mcp` | Lists the MCP servers in `~/.minihax/mcp.json`: where each is, whether it is connected or why not, its server name and protocol version, and its tools. |
| `ModelCommand` | `/model` | Shows the model and its settings. `/model <id>` switches, and `/model default` goes back. Refused while there is a conversation: `/clear` first. |
| `ModelsCommand` | `/models` | Lists the catalog the agent fetched at startup, or says there is none, and marks the current model. |
| `SummaryCommand` | `/summary` | Shows the summary setting. `/summary concise` sets one, `/summary off` leaves it out, and `/summary default` goes back to auto. |

A name that no command has, such as `/quit`, gets the reply "Unknown command. Type /help." The commands are not part of the loop, so they are not in `Agent.cs`. They are in the library because both front ends use it, so the two cannot drift apart. Quitting is left to the front end, because only it knows how.

In the window, a command runs at once on the UI thread. The command as typed and its reply are added to the transcript, with the reply in a fixed-width `.command` box. `/clear` empties the transcript first (the internal log is kept; the context panel empties because the context did), and `/exit` closes the window, as **File > Exit** does. The window has no buttons for these: **Send** is its only button.

## Finding classes by reflection

Nothing in the code lists the tools or the commands. `Discovery.CreateAll<T>()`, in `src/minihax.Agent/Discovery.cs`, finds them instead: it looks through the `minihax.Agent` library for every class that derives from `T` and is not abstract, creates one of each with `Activator.CreateInstance`, and returns them sorted by name. `T` must implement `INamed`, an interface (also in `Discovery.cs`) whose only member is `Name`; `Tool` and `Command` both do. `Toolbox` calls it with `T` = `Tool`, and `Commands` with `T` = `Command`. Some consequences:

- Each class needs a public constructor that takes no parameters. If one is missing, `CreateAll` throws when the agent or `Commands` is first used, not later, when the model or the user first asks for it.
- Only classes in the library are found. A subclass in another project, such as a test project, is not.
- The results are sorted by name because reflection does not promise any order, and every request and every `/help` should list them the same way.
- Two classes with the same name make `CreateAll` throw, since nobody could tell them apart. That is an easy mistake when one class is copied from another.
- A class marked `[NotDiscovered]` (`NotDiscoveredAttribute`, in `Discovery.cs`) is skipped. `McpTool` is one: it is made from what an MCP server says, so it has no constructor without parameters.

Each folder has a README that says the same for its own kind of class, with the steps for adding one: [Tools/README.md](../src/minihax.Agent/Tools/README.md) and [Commands/README.md](../src/minihax.Agent/Commands/README.md). MCP tools are not found this way; [Mcp/README.md](../src/minihax.Agent/Mcp/README.md) says how to add a server, and its tools with it.

## The command line

`minihax.CLI` is the same agent with the window taken away. `Main` creates the `Agent` (steps 1 and 2; if that throws, it prints the error and exits with code 1), which fetches the model catalog; if there is none, `Run` says so and goes on. Then it applies its options, which take the same words as the commands of the same name:

| Option | Like | Effect |
|---|---|---|
| `--model <id>` | `/model` | The model, or `default`. Applied before `--effort`, whatever the order. |
| `--effort <level>` | `/effort` | A reasoning effort, `default` or `model`. |
| `--summary <setting>` | `/summary` | `auto`, `concise`, `detailed`, `off` or `default`. |
| `--list-models` | `/models` | Prints the catalog and quits. |

An option it cannot use is refused with the reason and exit code 2: nothing is put in its place. It prints the settings, then reads one line at a time. A command's reply is printed, and `/exit` returns from `Main`. Any other line goes to `agent.Ask()`, and the answer is printed as raw Markdown, then the total tokens of the turn and of the conversation. There is no window to keep responsive, so `Ask()` simply runs on the main thread. End of input (Ctrl+Z then Enter) also quits. The log callback appends each entry to `minihax.log` in the working directory: an `HH:mm:ss` time and the summary on one line, the detail (if any) indented four spaces below it, then a blank line. The file is never truncated, and each run starts with a dated `--- minihax CLI started ... ---` line. `.gitignore` lists it.

## Credentials and the endpoint

minihax has no API key. `CodexClient` (`CodexClient.cs`) reads `access_token` and `account_id` from `auth.json` in the codex CLI's home folder, which the ChatGPT app for Windows writes when you sign in to it. Like codex, it takes that folder from the `CODEX_HOME` environment variable if it is set, and otherwise uses `%USERPROFILE%\.codex`. It sends them as the `Authorization` and `chatgpt-account-id` headers. It also sends the `originator` and `User-Agent` headers that the codex CLI sends; the version in `User-Agent` is `CodexClientVersion`. `CodexClient.AddHeaders` adds them to both kinds of request, and they are never logged, so the login never appears in the log or the window. It never refreshes the token. The ChatGPT app does that. Its constructor logs where the login came from and where requests go; with no login, or one it cannot read, it logs why and throws, so there is no agent.

The endpoint is the one the codex CLI uses, and hax's `codex` provider uses it too. It speaks the OpenAI Responses API, but it is not publicly documented and could change. Requests count against your ChatGPT plan's usage limits. The saved access token lasts several days.

## Configuration

| Setting | Where | Effect |
|---|---|---|
| `MINIHAX_MODEL` | environment variable | Model name. Default `gpt-6-luna`. |
| `MINIHAX_API_URL` | environment variable | Endpoint URL. Default `https://chatgpt.com/backend-api/codex/responses`. The smoke tests use it to point the built apps at a fake server on localhost. |
| `CODEX_HOME` | environment variable | The codex CLI's home folder, where `auth.json` is read from. Default `%USERPROFILE%\.codex`. |
| `pricing.json` | next to the program | API prices (see "Cost"). |
| `httpHandler`, `authPath` | optional `Agent` constructor arguments | Used by the agent loop tests: `httpHandler` answers requests in place of the network, and `authPath` replaces the codex `auth.json`. The window and the CLI pass neither. |
| Working directory | where the app starts, or the folder chosen with **File > Change Folder**; shown in the title bar | Relative tool paths resolve against it, and `./AGENTS.md` is loaded from it into the system prompt. VS Code's launch configuration uses the repository root, so minihax loads this repository's own `AGENTS.md`, which is why that file is kept short. |
| Model menu, `/model`, `/effort`, `/summary`, `--model`, `--effort`, `--summary` | window, commands, command line | The model and its reasoning settings (see "Models and reasoning settings"). |
| `~/.minihax/mcp.json` | in minihax's own folder (`$MINIHAX_HOME` moves it); written from the built-in default when missing | The MCP servers to connect to, and their keys as headers (see "MCP servers"). The default lists time.now. |
| `~/.minihax/memories/` | in minihax's own folder | The memory (see "Memory"). |
| `~/.minihax/prefs.json` | in minihax's own folder; written by the window when it closes | The window's View menu, zoom, column widths, height and place, and its model and reasoning settings (see "The window"). The CLI does not read it. |
| Constants in `Agent.cs` | source | `MaxRequests`. |
| Constants in `CodexClient.cs` | source | `CodexClientVersion`, `DefaultApiUrl`. |
| Constants in `ModelSettings.cs` | source | `DefaultEffort`, `DefaultSummary`, and the default model. |
| Constants in `Memories.cs` | source | `MaxNameLength`, `MaxDescription`, `MaxContent`, `MaxIndex`. |
| Constants in `Mcp/` | source | `McpServer.ProtocolVersion`, `ConnectTimeout`, `CallTimeout`, `MaxInstructions`. |
| Constants in `Tools/` | source | Each tool's limits, such as `ReadTool.MaxLines` and `GrepTool.MaxMatches`, and `Files.SkippedFolders`. |

## What is deliberately missing

minihax leaves out things a real harness needs, to keep the loop easy to read. It has no table of model capabilities beyond what the endpoint's catalog says, no retries or backoff, no saved sessions, no context compaction (a long conversation eventually exceeds the model's window), no token refresh, no cancellation, and no tools that edit the project's files or run commands. hax has all of these. (minihax's only writing tools keep its memory.) Its MCP client has only tools: no OAuth, no resources or prompts, no approval before a call, no reconnecting, and no notice when a server's tools change.

## How the loop maps to hax

| Step | minihax | hax |
|---|---|---|
| 1. System prompt | `SystemContext.Build`: `FixedGuidanceText` + Environment + `./AGENTS.md` + `Memories.PromptPart` | `build_system_prompt` (src/agent_core.c), `agent_env_build_suffix` (src/agent_env.c) |
| 2. Tools | `Toolbox.Definitions()`, from each `Tool` subclass the toolbox finds, then each `McpTool` | `TOOLS[]` (src/agent_core.c), `responses_build_tools` (src/providers/responses_body.c) |
| 3. User prompt | `AddToContext` in `Ask` | `agent_session_add_user` (src/agent_core.c) |
| 4. Submit | `BuildRequest` + `Submit` → `CodexClient.Post` (synchronous `HttpClient.Send`) | `responses_build_body`, `http_provider_stream`, `http_sse_post` (with retries) |
| 5. Receive | `CodexClient.SseToResponse`: the whole SSE body → `output` items; `StreamEvent` shows the events as they arrive | `responses_events_feed`, `turn_consume` (assemble events as they arrive) |
| 6. Execute tools | `RunToolCalls` → `RunToolCall` → `Toolbox.Execute` → `Tool.Execute` → `ReadTool.Run` and the others | `loop_run_tool`, `TOOL_READ` (src/tools/read.c); minihax's other seven tools are its own |
| 7. Append | `AppendOutputAndResults`: the output items, then each `function_call_output` | `agent_session_absorb`, `agent_tool_result_make` |
| 8. Repeat | `if(toolResults.Count == 0) break`, so the loop leaves for step 9 | `if (!absorbed.had_tool_call)` in `loop_run_active` (src/agent_loop.c) |
| 9. Final answer | `FinalAnswer`: the `output_text` parts | `print_assistant_messages` (src/oneshot.c) |
| Credentials | `CodexClient` reads `~/.codex/auth.json` | `load_codex_cli`, `codex_auth_headers` (src/providers/codex_auth.c) |
| Models | `ModelSettings.Discover` (from its constructor) + `Models.Parse`: the Codex catalog | minihax's own; the codex CLI fetches the same catalog |
| UI | `MainForm` (WinForms + WebView2) | the terminal REPL: src/terminal/, src/render/ |

## Working on minihax

### Build and debug

The [README](../README.md) walks through building, running and debugging minihax, from the command line and in VS Code: the `.vscode` folder, the two **Run and Debug** configurations, where to put breakpoints in the loop and which variables to look at. In short, `dotnet build` from the top-level folder builds every project, `dotnet run --project src/minihax.GUI` starts the window and `dotnet run --project src/minihax.CLI` the command line.

### Tests

There are two test projects. Run both with `dotnet test` from the top-level folder, from **Tasks: Run Test Task** in VS Code, or from the Test Explorer that C# Dev Kit (`ms-dotnettools.csdevkit`) provides, which can also debug a single test. To run one project, name it: `dotnet test tests/minihax.Tests`.

`tests/minihax.Tests` holds xUnit integration tests for the agent loop (`AgentLoopTests.cs`), the `/` commands (`CommandsTests.cs`), the model catalog, effort choices and the `reasoning` part of requests (`ModelsTests.cs`), token usage and reasoning summaries (`UsageTests.cs`), MCP servers over both transports (`McpTests.cs`), prices and costs (`CostTests.cs`, with made-up prices), the memory and its tools (`MemoryTests.cs`), reading server-sent events laid out in every way the standard allows (`SseDataReaderTests.cs`), and how the window's Selected entry box lays out JSON and text (`EntryTextTests.cs`, which links `EntryText.cs` from the window, since it uses no Windows code). They check the details.

- The tests reference the `minihax.Agent` library, not the apps.
- Each test runs the real loop, the real tools on temporary files, and the real request building and stream parsing. Only the network is replaced: `FakeCodexServer` is an `HttpMessageHandler` that records each request and answers with canned server-sent events. It answers a `GET` for the model catalog apart from those, with a small catalog of its own (`Sse.Catalog()`), and records it in `ModelRequests`. It hands any request for `http://mcp.test/mcp` to `FakeMcpServer`, an MCP server with one tool, `echo`, that records each message; a test's `mcp.json` points there (`TestSetup.WriteMcpConfig`). The stdio tests start a real process instead: a short PowerShell script that speaks MCP on its standard streams.
- Tests observe the agent the way the window does: through `Ask()`'s return value and the `log` callback. They need no hooks of their own in `Agent.cs`.
- Every test starts in a known project, so none depends on what the machine running it has. `TestSetup` makes a temporary folder, makes it the working directory and writes the same project into it each time: an `AGENTS.md`, and in its `home` folder, which `$MINIHAX_HOME` makes minihax's own folder in place of `~/.minihax`, one memory with its `MEMORY.md` line, a `prefs.json` at every default and an `mcp.json` with no servers. With all of it the system prompt has every part but MCP Tools. The tests never touch your own `~/.minihax`. The memory tests ask for an empty project instead (`new TestSetup(standardProject: false)`), since they are about starting with none. Because the tests change the working directory, they run one at a time.
- A test checks the facts it is about, not the wording or layout around them: the figures in a usage line rather than the whole line, a prompt part by its name rather than its place, and that a part left out is logged as omitted rather than how many parts the context panel counts. Only the Selected entry layout tests compare whole text, because the layout is what they test.

`tests/minihax.SmokeTests` holds eight smoke tests. Each runs minihax the way a person would, so together they show the pieces still fit.

- **Live** creates an `Agent` with no test arguments, so it sends real requests to the Codex endpoint with the login of whoever runs the tests (`CODEX_HOME` or `%USERPROFILE%\.codex`). It fetches the real model catalog, then the model has to call `read` on a temporary file to find a word it cannot guess. It is the only test that checks the real endpoint still accepts minihax's requests, reasoning summary included, and answers in the shape the fake server copies. It always runs, so `dotnet test` needs a current ChatGPT login and the network, and it uses a little of your ChatGPT plan. If it fails, its output shows each log step and any HTTP error body.
- **Live MCP** connects to the real time.now server and asks the real model for Tokyo's UTC offset, which it can only learn by calling `mcp__time__get_current_time`. It checks the tool was called and `+09:00` is in the answer. Like **Live**, it needs the login and the network.
- **CLI** runs the built `minihax-cli.exe` as a separate process, types a prompt and `/exit` on its standard input, and checks its output, its `minihax.log` and the requests it sent.
- **CLI models** runs `minihax-cli.exe --model gpt-6-sol --list-models` and checks the list, then `--effort ultra`, which the default model does not accept, and checks that it is refused.
- **GUI** runs the built `minihax.exe`, then uses UI Automation (the API screen readers use) to wait for the agent and the model list, type a prompt, press **Send**, and find the answer in the WebView2 transcript and the steps in the internal log. It then sends `/clear` and checks that the transcript starts again without a request to the model. It also checks that the context panel shows the prompt, the reasoning summary and the answer, and empties on `/clear`; that the usage panel shows the table and the request timeline shows **Turn 1**, that both hide and return together with **View > Usage**, and that both empty; and that the Selected entry box hides and returns with **View > Selected Entry**, stays when **View > Internal Log** hides the log, and goes while **View > Context** hides the context as well, with its menu item greyed out but still checked until the context returns. Last, it chooses **View > Clear Internal Log** and checks that the log empties and then takes the next entry. A WinForms menu closes when another window is clicked, and its items then leave the UI Automation tree, so the tests' menu helpers (`InMenu`) open the whole path again if an item cannot be found or used. You can go on using the computer while the GUI tests run. Each page's WebView2 control has a `Name` (`transcript`, `usage`, `context` or `timeline`), as does the Selected entry box (`selectedEntry`),, which UI Automation reports as its automation id, so the test looks for text in one page at a time. A window opens briefly, so it needs a desktop session.
- **System GUI** runs the built `minihax.exe` against the real endpoint, like **Live**, with the repository's top folder as its working directory. It keeps the default model and effort, so it runs as fast as a fresh minihax does, asks "Tell me about this app.", waits for the answer, then asks "What are the implications of adding an edit tool?". A real model's words cannot be predicted, so it checks only that each turn ends with a final answer and that the timeline shows **Turn 2**. It then selects the log entry for the second answer, so the Selected entry box shows that answer. At the end, whether the test passed or failed, it saves a picture of the window to `system-test-gui.png` in the top folder, so you can see how the columns hold a real conversation. The picture is committed with each change, so the repository shows how the window looked at that point. `PrintWindow` draws it, so the picture is right even when another window covers minihax. A turn can read many files and think for minutes, so each turn may take up to 15. It uses more of your ChatGPT plan than **Live**; its trait is `Category=System`, so `dotnet test --filter "Category!=System"` runs the rest without it. The test needs the default preferences, for the model and effort and since a hidden log would hide the steps it waits for, so it gives minihax an empty temporary folder as `$MINIHAX_HOME`, where minihax writes the default `mcp.json`, and deletes it at the end. Your own `~/.minihax`, its memories and preferences, is left alone.
- **GUI exit** starts `minihax.exe` the same way, sends `/exit`, and checks that the window closes without sending anything to the model.
- **GUI preferences** writes a `prefs.json` in the test's `$MINIHAX_HOME` that hides the context, zooms the log, chooses `gpt-6-sol` at Ultra effort with no summary and leaves out the Environment part, then starts `minihax.exe` the same way. It checks that the status bar, the View menu and the System Context menu say so, the context is hidden, and the agent logs the Environment part as omitted, shows the context and hides the usage column, closes the window, and checks what the file now holds, including the display the window was on.
- The CLI and GUI tests use the same `FakeCodexServer` as the agent loop tests. A separate process cannot be handed an `HttpMessageHandler`, so `FakeCodexServer.Listen()` also serves its replies over HTTP on a free localhost port. The tests set two environment variables on the process they start: `MINIHAX_API_URL` points it at that port, and `CODEX_HOME` at a fake login. They need no network and no account.
- The project shares `FakeCodexServer.cs` and `TestSetup.cs` with `tests/minihax.Tests` by linking them, and references the CLI and GUI projects only so that they are built first.

### Conventions

How the code is written, from principles to brace placement, is in [conventions.md](conventions.md). It is written to be used in other projects too, so these rules of minihax's own are here:

- minihax is for teaching, so clarity matters more than features. Don't add retries, abstractions or extra files unless the change is the point of the lesson. Comments are written for a reader learning how agents work.
- Agent logic goes in `minihax.Agent`, and UI code goes in `minihax.GUI`. Keep the library free of Windows-only packages, and keep it targeting plain `net10.0`.
- The loop's steps are numbered 1–9. The numbers in `Agent.cs` comments, the log summaries, this document and `docs/literate/Agent.cs.html` must stay in step.
- Every file in `src/minihax.Agent/` uses the fuller class and method comments, and tests for null with `is null` and `is not null`.
- `Agent.cs` is the one literate file. Its literate document is [literate/Agent.cs.html](literate/Agent.cs.html), and any change to `Agent.cs` changes it in the same commit.
