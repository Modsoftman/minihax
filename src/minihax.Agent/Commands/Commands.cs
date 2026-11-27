// SPDX-License-Identifier: MIT
//
// The / commands. Text that starts with / is an instruction to minihax itself and never
// reaches the model; any other text is a prompt for agent.Ask().
//
// Commands are not part of the agent loop, so they are not in Agent.cs. They are in this
// library because both front ends use it, so the window and the command line understand the
// same commands and answer them the same way.
//
// Each command is a class that derives from Command, such as ClearCommand. This class finds
// them all by reflection (Discovery.cs), as the Toolbox finds the tools, so no list of
// commands is kept anywhere, and /help is built from what it found. Run() uses Split() to
// divide the text into a command name and a parameter string, and Invoke() runs the command
// of that name.

using System.Collections.Generic;
using System.Linq;

// Recognizes and runs the / commands.
public static class Commands
{
    // Every command, in name order.
    public static IReadOnlyList<Command> All { get; } =
        Discovery.CreateAll<Command>(command => command.Name);

    // What /help shows: one line per command, with the descriptions lined up.
    public static string HelpText
    {
        get {
            int width = All.Max(command => command.Name.Length);
            return "Type a prompt and press Enter to send it. Commands:\n" +
                string.Join("\n", All.Select(command =>
                    $"  {command.Name.PadRight(width)}  {command.Description}"));
        }
    }

    // Runs text if it is a command and returns what it did. Returns null if text does not
    // start with /, which means it is a prompt to send to agent.Ask(); a / further on, even
    // at the start of a later line, does not count. The caller trims text first.
    public static CommandResult Run(Agent agent, string text)
    {
        if(!text.StartsWith('/')) {
            return null;
        }
        Split(text, out string name, out string parameter);
        return Invoke(agent, name, parameter);
    }

    // Splits a command into its name and its parameter string. The name is the first word:
    // everything up to the first white space or line break. The white space after it is
    // skipped, and everything that follows, line breaks included, is the parameter string,
    // or "" if there is nothing more.
    public static void Split(string text, out string name, out string parameter)
    {
        int end = 0;
        while(end < text.Length && !char.IsWhiteSpace(text[end])) {
            end++;
        }
        name = text.Substring(0, end);
        parameter = text.Substring(end).TrimStart();
    }

    // The one place every command is called from. Runs the command called name, such as
    // "/clear", with its parameter string. An unknown name gets a reply pointing to /help.
    public static CommandResult Invoke(Agent agent, string name, string parameter)
    {
        Command command = All.FirstOrDefault(candidate => candidate.Name == name);
        if(command == null) {
            return new CommandResult("Unknown command. Type /help.");
        }
        return command.Run(agent, parameter);
    }
}
