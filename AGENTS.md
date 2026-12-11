# AGENTS.md

minihax is a minimal teaching agent harness in C# (.NET 10, WinForms, WebView2). Clarity matters more than features.

## Documents

Read what the task needs, when it needs it:

- [docs/conventions.md](docs/conventions.md): how code is written (C# style, class and method comments, files, formatters). Read it before you write or change any code.
- [docs/working-on-minihax.md](docs/working-on-minihax.md): building, debugging, the two test projects, and minihax's own rules on top of the conventions. Read it before you change code or run the tests.
- [docs/architecture.md](docs/architecture.md): how minihax works: the projects and files, the agent loop step by step, the window, MCP, the memory, and how it maps to hax. Read the parts a change touches, and update it when behavior changes.
- [docs/literate-conventions.md](docs/literate-conventions.md): how literate files, those whose second line is `// STYLE: Literate`, are written, and how their HTML documents under `docs/literate/` are written, checked and kept in step. Read it before you change a literate file or its document.
- [docs/reasoning.md](docs/reasoning.md): reasoning effort, reasoning items and summaries, and token counts, as minihax sees them on the Codex endpoint. Read it when a change touches reasoning settings, usage or cost.
- [src/minihax.Agent/Tools/README.md](src/minihax.Agent/Tools/README.md), [Commands/README.md](src/minihax.Agent/Commands/README.md) and [Mcp/README.md](src/minihax.Agent/Mcp/README.md): how to add a tool, a `/` command or an MCP server. Read the one for what you are adding.

## Rules

- The agent loop is in `src/minihax.Agent/` (a `net10.0` library, no UI). The window is in `src/minihax.GUI/` and has no agent logic.
- Keep the loop's step numbers (1–9) the same in the code, the log text and the docs.
- After a change, run `dotnet test`. When behavior changes, update the tests and docs/architecture.md.
