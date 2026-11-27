// SPDX-License-Identifier: MIT
//
// The minihax command line. It reads a prompt, runs the agent loop and prints the answer as
// plain Markdown. Lines that start with / are commands; /help lists them. Everything the agent
// logs is appended to minihax.log in the working directory, the file's version of the window's
// internal log.
//
// None of the agent's logic is here; see Agent.cs.

using System;
using System.IO;
using System.Text;

// The entry point: creates the Agent, then reads and answers prompts until /exit or end of
// input.
static class Program
{
    static readonly string LogPath = Path.Combine(Environment.CurrentDirectory, "minihax.log");

    const string Help = """
        Type a prompt and press Enter to send it. Commands:
          /help   show this list
          /clear  forget the conversation
          /exit   quit
        """;

    // Runs the prompt loop. Returns 1 if the agent cannot be created, for example because
    // there is no codex login, and 0 otherwise.
    static int Main()
    {
        // Entries carry only the time, so each run's first entry gives the date.
        Log($"--- minihax CLI started {DateTime.Now:yyyy-MM-dd} in " +
            $"{Environment.CurrentDirectory} ---", null);
        Agent agent;
        try {
            agent = new Agent(Log); // steps 1 and 2: system prompt and tools
        } catch(Exception ex) {
            ShowError(ex);
            return 1;
        }
        Console.WriteLine(
            $"minihax - {Environment.CurrentDirectory}. Type /help for commands. Log: minihax.log");

        while(true) {
            Console.Write("> ");
            string line = Console.ReadLine();
            if(line == null) {
                return 0; // end of input, such as Ctrl+Z then Enter
            }
            // Windows PowerShell puts a byte-order mark before text it pipes in, and Trim()
            // does not count it as white space.
            line = line.Trim().TrimStart('﻿');
            if(line.Length == 0) {
                continue;
            }

            if(line == "/exit") {
                return 0;
            } else if(line == "/help") {
                Console.WriteLine(Help);
            } else if(line == "/clear") {
                agent.Clear();
                Console.WriteLine("Conversation cleared.");
            } else if(line.StartsWith("/")) {
                Console.WriteLine("Unknown command. Type /help.");
            } else {
                // There is no window to keep responsive, so the loop simply runs on this
                // thread and the prompt returns when the answer is complete.
                Console.WriteLine("Working...");
                try {
                    Console.WriteLine(agent.Ask(line));
                } catch(Exception ex) {
                    ShowError(ex);
                }
                Console.WriteLine();
            }
        }
    }

    // Prints an exception's message and logs it in full.
    static void ShowError(Exception ex)
    {
        Console.WriteLine($"Error: {ex.Message}");
        Log($"Error: {ex.Message}", ex.ToString());
    }

    // The agent's log callback. Appends the summary with a timestamp, then the detail (if any)
    // indented by four spaces, then a blank line. The agent runs on this program's only
    // thread, so calls never overlap.
    static void Log(string summary, string detail)
    {
        var entry = new StringBuilder($"{DateTime.Now:HH:mm:ss}  {summary}\n");
        if(detail != null) {
            foreach(string detailLine in detail.ReplaceLineEndings("\n").Split('\n')) {
                entry.Append($"    {detailLine}\n");
            }
        }
        entry.Append('\n');
        File.AppendAllText(LogPath, entry.ToString());
    }
}
