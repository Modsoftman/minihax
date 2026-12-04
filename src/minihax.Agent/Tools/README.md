# Tools

This folder holds the tools the model can call. Every tool is a class that derives from [`Tool`](Tool.cs).

**Every class in the `minihax.Agent` library that derives from `Tool` is loaded dynamically.** When the agent starts, [`Toolbox`](Toolbox.cs) uses reflection ([`Discovery.cs`](../Discovery.cs)) to find each one, creates one instance of it, and offers it to the model. No list of tools is kept anywhere, so you don't register a tool. Writing its class is enough.

## Adding a tool

1. Create a class that derives from `Tool`, such as `WordCountTool.cs` in this folder.
2. Give it a public constructor that takes no parameters. A class without one has no default constructor, and `Activator.CreateInstance` cannot create it.
3. Override the four abstract members:

   | Member | What to put there |
   |---|---|
   | `Name` | The name the model calls the tool by, such as `wc`. It must be unique. |
   | `Description` | What the tool does and returns, and its limits. This is all the model knows about the tool. |
   | `ParametersJson` | A JSON schema for the arguments, as a raw string literal. |
   | `Run(args)` | The work. Return the text the model should see. You may throw: `Tool.Execute` turns an exception into an `error: ` message. |

4. Run `dotnet test`. The test `AnswerWithoutToolCalls_IsReturnedAfterOneRequest` lists the tool names it expects, so add your tool's name there, and write a test for what it returns.

The next time minihax starts, step 2 of the loop logs your tool's name and the model can call it.

## Rules the loading follows

- Abstract classes are skipped, so a base class of your own for several tools is fine.
- Only classes in the `minihax.Agent` library are found. A `Tool` subclass in another project, such as a test project, is not loaded.
- The tools are sorted by `Name`, because reflection promises no order and every request should list them the same way.
- If two tools have the same `Name`, or one has no public constructor without parameters, the agent fails when it starts and says why.
- A class that derives from `Tool` is always loaded. To take a tool away, delete its class or make it abstract.
- The exception is a class marked `[NotDiscovered]`, such as [`McpTool`](../Mcp/McpTool.cs), whose instances are made from what an MCP server says rather than by reflection. The agent hands those to the `Toolbox` constructor, which puts them after the tools it found. [Mcp/README.md](../Mcp/README.md) says how to add an MCP server.

[`Files.cs`](Files.cs) is not a tool. It holds helpers the file tools share, such as walking a folder tree and matching glob patterns. Nor is [`Memories.cs`](../Memories.cs), outside this folder, which the three memory tools call to read and write the memory.
