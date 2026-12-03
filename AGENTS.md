# AGENTS.md

minihax is a minimal teaching agent harness in C# (.NET 10, WinForms, WebView2). Clarity matters more than features.

Before you change code, read [docs/conventions.md](docs/conventions.md), which says how the code is written, and [docs/architecture.md](docs/architecture.md), which explains how minihax works. Its "Working on minihax" section has the test rules.

- The agent loop is in `src/minihax.Agent/` (a `net10.0` library, no UI). The window is in `src/minihax.GUI/` and has no agent logic.
- Keep the loop's step numbers (1–9) the same in the code, the log text and the docs.
- After a change, run `dotnet test`. When behavior changes, update the tests and docs/architecture.md.
