# minihax

A teaching program that shows how an agentic coding harness works inside. minihax is
[hax](https://github.com/OleksandrChekhovskyi/hax) cut down to its agent loop, with a small
Windows window around it so you can watch the loop work. It uses one model endpoint (the
Codex backend behind your ChatGPT account) and one read-only tool (`read`).

It is deliberately not production software. It has no retries, no saved sessions, no context
compaction and no token refresh.

## The window

- **Left:** the conversation. Each prompt appears in a box, followed by the answer rendered
  from Markdown. Type in the box at the bottom; **Enter** sends and **Ctrl+Enter** starts a new
  line. The model remembers earlier prompts. **Clear** forgets the conversation.
- **Right:** the internal log. Every step of the agent loop adds an entry, numbered 1–9 to
  match the steps below. Click an entry to see its full detail underneath. That includes the
  exact request JSON, the raw server-sent events of each response, each output item, each tool
  result, and the whole context after each turn.

The read tool resolves relative paths against the working directory shown in the title bar.

## Files

| File | What it is |
|---|---|
| `Agent.cs` | The agent: system prompt, tools, the context, and `Ask()`, the agent loop. It has no UI code; it reports what it does through a log callback. |
| `MainForm.cs` | The window, built in code: no designer files, no XAML. |
| `Program.cs` | The entry point. |
| `docs/architecture.md` | How minihax works: startup, the agent loop step by step, threading, the transcript and configuration. |
| `AGENTS.md` | Guidance for coding agents working on minihax. `CLAUDE.md` imports it for Claude Code. |

The agent loop:

1. construct the system prompt (once, in the `Agent` constructor)
2. define the tools (once)
3. append the user prompt to the context
4. submit the whole context to the model
5. receive and process the response
6. execute the requested tool calls
7. append the response and the tool results to the context
8. repeat until a response has no tool calls
9. return the final response

"Chat memory" is simply step 3 on a context that still holds every earlier exchange.

## Setup

You need:

- Windows with the .NET 10 SDK;
- the WebView2 runtime, which ships with Windows 11 and Microsoft Edge;
- a ChatGPT login saved by the codex CLI. Run `codex login` once; it writes
  `%USERPROFILE%\.codex\auth.json`, which minihax reads. No API key is involved.

```
dotnet build
dotnet run
```

`MINIHAX_MODEL` overrides the default model (`gpt-6-luna`).

**About the endpoint.** minihax calls `https://chatgpt.com/backend-api/codex/responses`, the
endpoint the codex CLI uses. hax's `codex` provider uses it too. It speaks the OpenAI Responses
API but is not publicly documented, so it could change. It only streams, so minihax waits for
the whole stream and then reassembles it in `SseToResponse`. minihax identifies itself as the
codex CLI (`originator` and `User-Agent` headers), as hax does.

Requests count against your ChatGPT plan's usage limits. The saved access token lasts several
days. When minihax reports that the login has expired, run `codex` to refresh it.

## Debug in VS Code

Open this folder in VS Code on Windows, with the C# extension (`ms-dotnettools.csharp`)
installed, and press **F5**. That runs `dotnet build` and starts the app under the debugger. If
the build fails, its errors appear in the Problems panel and the app does not start.

Breakpoints in `Agent.Ask` stop on the background thread that runs the loop. Useful locals
there:

- `requestBody`: the exact JSON sent;
- `responseBody`: the raw stream received;
- `context`: the conversation, as a JSON tree you can expand.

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

## Testing without the real endpoint

`Agent.cs` uses no Windows APIs, so a small console project can compile it alone to test the
loop. Building with `-p:DefineConstants=MOCK_API` points it at `http://127.0.0.1:47999`, for
use with a local mock server.

## License

MIT. minihax is derived from hax, copyright (c) 2026 Oleksandr Chekhovskyi. See `LICENSE`.
