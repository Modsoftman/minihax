# How minihax works

minihax is a Windows desktop app that runs one agent loop against one model endpoint, with
one read-only tool. This document explains how the pieces fit together, how they map to hax,
and how to work on the code. The README covers setup.

## The three files

| File | Role | Depends on |
|---|---|---|
| `Program.cs` | Entry point. Sets up WinForms on an STA thread and opens `MainForm`. | `MainForm` |
| `MainForm.cs` | The window: transcript, prompt box, internal log. No agent logic. | `Agent`, WinForms, WebView2, Markdig |
| `Agent.cs` | The agent: system prompt, tools, context and the loop. No UI code and no Windows APIs. | `System.Net.Http`, `System.Text.Json` |

The split is the main design rule. `Agent` reports everything it does through a single
callback, `Action<string, string> log`, which takes a one-line summary and the full detail (or
null). `MainForm` passes its own `Log` method as that callback. Because `Agent` knows nothing
about the window, it can be compiled into a console program to test the loop on its own.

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
 │  context (JsonArray) ──► request JSON ──► Post() ──► SSE text             │
 │        ▲                                                  │                │
 │        │                                            SseToResponse()        │
 │        │                                                  │                │
 │        └──── output items + function_call_output ◄── ToolRead()           │
 └────────────────────────────────────────────────────────┬──────────────────┘
                                                          ▼
                              https://chatgpt.com/backend-api/codex/responses
```

## Startup

1. `Program.Main` enables per-monitor DPI and visual styles, then runs `MainForm`.
2. The `MainForm` constructor builds every control in code (there are no designer files) and
   wires up the events.
3. `MainForm.OnLoad` creates the WebView2 environment, with its user data folder at
   `%LOCALAPPDATA%\minihax\WebView2`. The default location sits next to the host executable,
   which is `C:\Program Files\dotnet` when the app runs as `dotnet minihax.dll` under the VS
   Code debugger, and that folder is not writable.
4. `OnLoad` then constructs the `Agent`. The constructor does the two one-time steps of the
   loop (below) and reads credentials. If it throws, for example because there is no login,
   the error appears in the transcript and **Send** is disabled.

## The agent loop

`Agent.cs` numbers the steps 1 to 9. The same numbers begin each entry in the internal log.

### Once, in the constructor

**1. System prompt.** Three parts joined together:

- the fixed `SystemPrompt` constant, adapted from hax for a read-only agent;
- an `# Environment` section: working directory, OS description and model name;
- a `# Project Context` section holding `./AGENTS.md`, if the working directory has one.

The result is sent as the request's `instructions` field on every turn.

**2. Tools.** `ToolsJson` is the tool list exactly as the model receives it: a single function
called `read`, with `path`, `offset` and `limit` parameters. `"strict": false` keeps `offset`
and `limit` optional.

### Every prompt, in `Ask()`

**3. Append the user prompt** to `context` as a `message` item with role `user`.

**4. Submit.** Build a Responses API request holding the model, the system prompt, a copy of
the whole `context`, the tools, and these settings:

| Field | Value | Why |
|---|---|---|
| `store` | `false` | The server keeps nothing between requests, so the whole context is resent each time. |
| `stream` | `true` | The Codex endpoint only streams. |
| `include` | `reasoning.encrypted_content` | With `store:false`, the model's reasoning comes back encrypted and must be resent so the model keeps its train of thought across tool calls. |
| `reasoning.effort` | `medium` | |
| `text.verbosity` | `low` | |

`Post()` sends it with a synchronous `HttpClient.Send` and reads the entire body. For a
streamed reply, that means it returns after the last event.

**5. Receive.** `SseToResponse()` turns the buffered server-sent events back into one response
object. It keeps each `response.output_item.done` item and takes the status from the final
`response.completed`, `response.failed` or `response.incomplete` event. It ignores the
incremental delta events, because a done event repeats their content in full. Anything other
than HTTP 200 with status `completed` throws. A 401 gets a message telling you to refresh the
login.

The `output` array holds items of three types: `reasoning`, `message` (text) and
`function_call` (a tool request).

**6. Execute tools.** Each `function_call` named `read` runs `ToolRead()`. It returns lines in
`cat -n` style (`     12→text`), capped at 2000 lines and about 100,000 characters, with a note
telling the model how to read further. Errors come back as text rather than exceptions, so the
model can read them and try something else. Any other tool name gets `error: unknown tool`.

**7. Append.** Every output item goes into `context` unchanged except that its `id` is removed,
because ids refer to server-side storage, which `store:false` turned off. After all of them,
each tool result goes in as a `function_call_output` item, linked to its call by `call_id`.

**8. Repeat.** If the response had any tool calls, go back to step 4 so the model can see the
results. `MaxTurns` (20) stops a model that never stops calling tools.

**9. Return.** A response with no tool calls is the final answer. `Ask()` joins the
`output_text` parts of its `message` items and returns them as Markdown.

### What the context looks like

After one question that needed one file read, `context` holds something like:

```
[ {type: message,              role: user,   content: "What does Program.cs do?"},
  {type: reasoning,            encrypted_content: "..."},
  {type: function_call,        name: read,   arguments: "{\"path\":\"Program.cs\"}", call_id: c1},
  {type: function_call_output, call_id: c1,  output: "     1→// SPDX..."},
  {type: reasoning,            encrypted_content: "..."},
  {type: message,              role: assistant, content: [{type: output_text, text: "..."}]} ]
```

A follow-up question is appended after the last item, and the whole array is sent again. That
is all chat memory is. **Clear** replaces `context` with an empty array. The system prompt and
tools stay as they were.

## Threading

`Ask()` blocks for as long as the model takes, so `MainForm.OnSend` runs it with `Task.Run`
and awaits the result. While it runs, **Send** and **Clear** are disabled and the transcript
shows "Working...".

`Log` is called from the background thread. WinForms controls may only be touched on the UI
thread, so `Log` checks `InvokeRequired` and re-posts itself with `BeginInvoke`. Each log entry
keeps its detail string in `logDetails`, at the same index as the entry in the list box.
Selecting an entry shows that string.

## The transcript

The transcript is a single HTML page kept in a `StringBuilder`. After each change,
`ShowTranscript` rebuilds the page and loads it with `NavigateToString`. A small script then
scrolls to the bottom.

- Prompts are HTML-encoded into a `.prompt` box.
- Answers go through Markdig with `UseAdvancedExtensions()` (tables and so on) and
  `DisableHtml()`. The second means raw HTML in the model's answer is shown as text and never
  runs in the page.
- Errors are HTML-encoded into an `.error` box.
- `OnNavigationStarting` cancels navigation to `http://` and `https://` links and opens them in
  the default browser, so a clicked link doesn't replace the transcript.

## Credentials and the endpoint

minihax has no API key. It reads `access_token` and `account_id` from
`%USERPROFILE%\.codex\auth.json`, which `codex login` writes, and sends them as the
`Authorization` and `chatgpt-account-id` headers. It also sends the `originator` and
`User-Agent` headers that the codex CLI sends. It never refreshes the token. Running `codex`
does that.

The endpoint is the one the codex CLI uses, and hax's `codex` provider uses it too. It speaks
the OpenAI Responses API, but it is not publicly documented and could change. Requests count
against your ChatGPT plan's usage limits. The saved access token lasts several days.

## Configuration

| Setting | Where | Effect |
|---|---|---|
| `MINIHAX_MODEL` | environment variable | Model name. Default `gpt-6-luna`. |
| `MOCK_API` | build define (`-p:DefineConstants=MOCK_API`) | Sends requests to `http://127.0.0.1:47999` for use with a local mock server. |
| Working directory | where the app starts; shown in the title bar | Relative `read` paths resolve against it, and `./AGENTS.md` is loaded from it into the system prompt. VS Code's launch configuration uses the project folder, so minihax loads this repository's own `AGENTS.md`, which is why that file is kept short. |
| Constants in `Agent.cs` | source | `ReasoningEffort`, `MaxTurns`, `MaxReadLines`, `MaxReadChars`. |

## What is deliberately missing

minihax leaves out things a real harness needs, to keep the loop easy to read. It has no
retries or backoff, no streaming display (the answer appears only when it is complete), no
saved sessions, no context compaction (a long conversation eventually exceeds the model's
window), no token refresh, no cancellation, and no tools that write files or run commands.
hax has all of these.

## How the loop maps to hax

| Step | minihax (`Agent.cs`) | hax |
|---|---|---|
| 1. System prompt | `SystemPrompt` + Environment + `./AGENTS.md` | `build_system_prompt` (src/agent_core.c), `agent_env_build_suffix` (src/agent_env.c) |
| 2. Tools | `ToolsJson` | `TOOLS[]` (src/agent_core.c), `responses_build_tools` (src/providers/responses_body.c) |
| 3. User prompt | `context.Add` in `Ask` | `agent_session_add_user` (src/agent_core.c) |
| 4. Submit | `JsonObject` request + `Post` (synchronous `HttpClient.Send`) | `responses_build_body`, `http_provider_stream`, `http_sse_post` (with retries) |
| 5. Receive | `SseToResponse`: buffered SSE → `output` items | `responses_events_feed`, `turn_consume` (assemble events as they arrive) |
| 6. Execute tools | `ToolRead` | `loop_run_tool`, `TOOL_READ` (src/tools/read.c) |
| 7. Append | `context.Add` of the output items, then each `function_call_output` | `agent_session_absorb`, `agent_tool_result_make` |
| 8. Repeat | `if(toolResults.Count > 0) continue` | `if (!absorbed.had_tool_call)` in `loop_run_active` (src/agent_loop.c) |
| 9. Final answer | the `output_text` parts | `print_assistant_messages` (src/oneshot.c) |
| Credentials | read `~/.codex/auth.json` | `load_codex_cli`, `codex_auth_headers` (src/providers/codex_auth.c) |
| UI | `MainForm` (WinForms + WebView2) | the terminal REPL: src/terminal/, src/render/ |

## Working on minihax

### Build and debug

Run `dotnet build` and `dotnet run` from the project folder. A running copy locks
`bin\Debug\net10.0-windows\minihax.dll`, so stop it before you rebuild.

In VS Code with the C# extension (`ms-dotnettools.csharp`), **F5** builds and starts the app
under the debugger (`.vscode/launch.json` and `.vscode/tasks.json`). Build errors appear in the
Problems panel, and the app does not start. Breakpoints in `Agent.Ask` stop on the background
thread that runs the loop. Useful locals there:

- `requestBody`: the exact JSON sent;
- `responseBody`: the raw stream received;
- `context`: the conversation, as a JSON tree you can expand.

### Testing without the real endpoint

There is no test project. Because `Agent.cs` uses no Windows APIs, a scratch console project
outside this repository can compile it alone and call `Ask()`. Build it with
`-p:DefineConstants=MOCK_API` to send requests to a mock server at `http://127.0.0.1:47999`.

### Conventions

- Keep it small and readable. Don't add retries, abstractions or extra files unless the change
  is the point of the lesson.
- `Agent.cs` must not reference WinForms or WebView2, and `MainForm.cs` holds no agent logic.
- `ImplicitUsings` and `Nullable` are disabled on purpose. Write explicit `using` lines and
  don't add nullable annotations.
- Code style: 4-space indent. Braces go on their own line for types and methods, and on the
  same line for statements and initializers. Write `if(`, `for(`, `foreach(` and `catch(` with
  no space before the parenthesis. Use braces even around a single statement.
- The loop's steps are numbered 1–9. The numbers in `Agent.cs` comments, the log summaries and
  this document must stay in step.
- Comments explain why, in plain sentences, for a reader learning how agents work.
- Every source file starts with `// SPDX-License-Identifier: MIT`.
- When behavior changes, update this document. Update the README only if setup changes.
- Files are committed as mode 644, and `bin/` and `obj/` are not committed.
