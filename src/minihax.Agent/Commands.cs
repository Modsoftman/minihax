// SPDX-License-Identifier: MIT
//
// The / commands: /help, /clear and /exit. Text that starts with / is an instruction to
// minihax itself and never reaches the model; any other text is a prompt for agent.Ask().
//
// Commands are not part of the agent loop, so they are not in Agent.cs. They are in this
// library because both front ends use it, so the window and the command line understand the
// same commands and answer them the same way.
//
// Run() uses Split() to divide the text into a command name and a parameter string, and
// Invoke() looks the
// name up in a table and calls that command's method. To add a command, write a method with
// the same signature as RunHelp, add it to the table, and add a line to HelpText.

using System;
using System.Collections.Generic;

// What a command did, for the front end to show. Reply is the text to show the user. Cleared
// means the conversation was forgotten, so a front end that displays it should empty that
// display. Exit means the user asked to quit; quitting is the front end's job, because only
// it knows how (return from Main, close the window).
public record CommandResult(string Reply, bool Cleared = false, bool Exit = false);

// Recognizes and runs the / commands.
public static class Commands
{
    public const string HelpText = """
        Type a prompt and press Enter to send it. Commands:
          /help   show this list
          /clear  forget the conversation
          /exit   quit
        """;

    // Every command, by name. Each one takes the agent and the command's parameter string,
    // and returns what it did.
    static readonly Dictionary<string, Func<Agent, string, CommandResult>> Table = new() {
        ["/help"] = RunHelp,
        ["/clear"] = RunClear,
        ["/exit"] = RunExit,
    };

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
        if(!Table.TryGetValue(name, out Func<Agent, string, CommandResult> command)) {
            return new CommandResult("Unknown command. Type /help.");
        }
        return command(agent, parameter);
    }

    // /help: lists the commands. Ignores its parameter.
    static CommandResult RunHelp(Agent agent, string parameter)
    {
        return new CommandResult(HelpText);
    }

    // /clear: forgets the conversation. Ignores its parameter.
    static CommandResult RunClear(Agent agent, string parameter)
    {
        agent.Clear();
        return new CommandResult("Conversation cleared.", Cleared: true);
    }

    // /exit: asks the front end to quit. Ignores its parameter.
    static CommandResult RunExit(Agent agent, string parameter)
    {
        return new CommandResult("Goodbye.", Exit: true);
    }
}
