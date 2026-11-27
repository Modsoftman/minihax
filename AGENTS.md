# AGENTS.md

minihax is a teaching program: a minimal agentic coding harness in C# (.NET 10, WinForms,
WebView2), derived from [hax](https://github.com/OleksandrChekhovskyi/hax). Its value is that a
reader can follow the agent loop end to end, so clarity matters more than features.

Read [docs/architecture.md](docs/architecture.md) for how it works: the startup sequence, the
nine-step agent loop, threading, the transcript, credentials and configuration.

## Layout

- `Agent.cs`: the agent and its loop. No UI code and no Windows APIs, so a console project can
  compile it on its own.
- `MainForm.cs`: the window, built in code. No agent logic.
- `Program.cs`: the entry point.
- `docs/architecture.md`: the design. `README.md`: setup, usage and the mapping to hax.

## Build and run

```
dotnet build
dotnet run
```

In VS Code, F5 builds and starts the app under the debugger (`.vscode/launch.json`). A running
copy locks `bin\Debug\net10.0-windows\minihax.dll`, so stop it before rebuilding.

There is no test project. To test the loop without the real endpoint, compile `Agent.cs` into
a scratch console project, outside this repository, built with `-p:DefineConstants=MOCK_API`.
It then talks to a mock server at `http://127.0.0.1:47999`.

## Conventions

- Keep it small and readable. Don't add retries, abstractions, dependency injection or extra
  files unless the change is the point of the lesson.
- `ImplicitUsings` and `Nullable` are disabled on purpose. Write explicit `using` lines and
  don't add nullable annotations.
- Code style: 4-space indent. Braces go on their own line for types and methods, and on the
  same line for statements and initializers. Write `if(`, `for(`, `foreach(` and `catch(`
  with no space before the parenthesis. Use braces even around a single statement.
- The loop's steps are numbered 1–9. The numbers in `Agent.cs` comments, the log summaries,
  `README.md` and `docs/architecture.md` must stay in step. Change all of them together.
- Comments explain why, in plain sentences, for a reader learning how agents work.
- Every file starts with `// SPDX-License-Identifier: MIT`.
- `Agent.cs` must not reference WinForms or WebView2.

## Docs

When a change affects behavior, update `docs/architecture.md`, and `README.md` if setup or
usage changes.

## Git

- Files are committed as mode 644, and `core.filemode` is false in this clone.
- `bin/` and `obj/` are ignored. Don't commit build output.

## Note for minihax itself

When minihax runs with this folder as its working directory, as it does from VS Code, it
appends this file to its own system prompt (step 1). Keep this file short.
