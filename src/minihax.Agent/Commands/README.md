# Commands

This folder holds the `/` commands, such as `/clear`. Both front ends (the window and the command line) share them. Every command is a class that derives from [`Command`](Command.cs).

**Every class in the `minihax.Agent` library that derives from `Command` is loaded dynamically.** [`Commands`](Commands.cs) uses reflection ([`Discovery.cs`](../Discovery.cs)) to find each one, creates one instance of it, and runs it when the user types its name. `/help` is built from the same list. No list of commands is kept anywhere, so you don't register a command or edit the help text. Writing its class is enough.

## Adding a command

1. Create a class that derives from `Command`, such as `VersionCommand.cs` in this folder.
2. Give it a public constructor that takes no parameters. A class without one has no default constructor, and `Activator.CreateInstance` cannot create it.
3. Override the three abstract members:

   | Member | What to put there |
   |---|---|
   | `Name` | What the user types, `/` included, such as `/version`. It must be unique and contain no spaces. |
   | `Description` | A few words for the command's line in `/help`. |
   | `Run(agent, parameter)` | The work. `parameter` is everything typed after the name, or `""`. Return a `CommandResult` with the reply to show, and set `Cleared` or `Exit` if the front end must act. |

4. Run `dotnet test`. The test `EveryCommandClass_IsFound_AndListedInHelp` checks the command names and that `/help` lists each one with its description, so add your command there, and write a test for what it does.

The command then works in both the window and the command line, and `/help` lists it.

## Rules the loading follows

- Abstract classes are skipped, so a base class of your own for several commands is fine.
- Only classes in the `minihax.Agent` library are found. A `Command` subclass in another project, such as the GUI or a test project, is not loaded.
- The commands are sorted by `Name`, which is also the order `/help` lists them in.
- If two commands have the same `Name`, or one has no public constructor without parameters, the first use of `Commands` fails and says why.
- A class that derives from `Command` is always loaded. To take a command away, delete its class or make it abstract.

A command must not hold UI code. It runs in the library, which targets plain `net10.0`, and tells the front end what to do through its `CommandResult`.
