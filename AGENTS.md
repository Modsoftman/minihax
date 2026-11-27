# AGENTS.md

minihax is a minimal teaching agent harness in C# (.NET 10, WinForms, WebView2). Clarity
matters more than features.

Before you change code, read [docs/architecture.md](docs/architecture.md). Its "Working on
minihax" section has the build, debug, test and style rules.

- `Agent.cs` holds the agent and has no UI code. `MainForm.cs` holds the UI and has no agent
  logic.
- Keep the loop's step numbers (1–9) the same in the code, the log text and the docs.
- When behavior changes, update docs/architecture.md.
