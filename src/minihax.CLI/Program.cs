// SPDX-License-Identifier: MIT
//
// The minihax command line. It reads a prompt, runs the agent loop and prints the answer as
// plain Markdown. Lines that start with / are commands (Commands.cs); /help lists them.
// Everything the agent logs is appended to minihax.log in the working directory, the file's
// version of the window's internal log.
//
// Options choose the settings the window's Model menu chooses. They take the same words as
// the / commands of the same name, and both start from the same defaults (Agent.cs):
//
//   --model <id>         or "default"                      like /model
//   --effort <level>     or "default", "model"             like /effort
//   --summary <setting>  auto, concise, detailed, "off" or "default"   like /summary
//   --list-models        print the endpoint's models and quit           like /models
//
// None of the agent's logic is here; see Agent.cs.

using System;
using System.IO;
using System.Text;

// The entry point: creates the Agent, then reads and answers prompts until /exit or end of
// input.
static class Program {
    static readonly string LogPath = Path.Combine(Environment.CurrentDirectory, "minihax.log");

    const string Usage =
        "Usage: minihax-cli [--model <id>] [--effort <level>] [--summary <setting>] " +
        "[--list-models]";

    // Runs the prompt loop. Returns 1 if the agent cannot be created, for example because
    // there is no codex login, 2 if an option is wrong, and 0 otherwise.
    static int Main(string[] args) {
        // Entries carry only the time, so each run's first entry gives the date.
        Log($"--- minihax CLI started {DateTime.Now:yyyy-MM-dd} in " +
            $"{Environment.CurrentDirectory} ---");
        Agent agent;
        try {
            agent = new Agent(Log); // steps 1 and 2: system prompt and tools
        } catch(Exception ex) {
            ShowError(ex);
            return 1;
        }
        try {
            return Run(agent, args);
        } finally {
            agent.Dispose(); // ends any MCP servers the agent started
        }
    }

    // Applies the options, then reads and answers prompts. Returns Main's exit code.
    static int Run(Agent agent, string[] args) {
        // The agent fetched the model catalog as it started. It says which efforts each model
        // accepts; without it minihax still works, offering only the default efforts.
        if(agent.Settings.AvailableModels == null) {
            Console.WriteLine("Could not list the models (minihax.log says why). " +
                              $"Continuing with {agent.Settings.Model}.");
        }

        // Read the options, then apply the model before the effort, whatever their order,
        // because which efforts are allowed depends on the model.
        bool listModels = false;
        string model = null, effort = null, summary = null;
        for(int i = 0; i < args.Length; i++) {
            if(args[i] == "--list-models") {
                listModels = true;
            } else if(i + 1 < args.Length && args[i] == "--model") {
                model = args[++i];
            } else if(i + 1 < args.Length && args[i] == "--effort") {
                effort = args[++i];
            } else if(i + 1 < args.Length && args[i] == "--summary") {
                summary = args[++i];
            } else {
                Console.WriteLine(Usage);
                return 2;
            }
        }
        try {
            if(model != null) {
                agent.SetModel(ModelCommand.Parse(agent, model));
            }
            if(effort != null) {
                agent.Settings.SetEffort(EffortCommand.Parse(effort));
            }
            if(summary != null) {
                agent.Settings.SetSummary(SummaryCommand.Parse(summary));
            }
        } catch(ArgumentException ex) {
            // A setting that cannot be used is refused, never replaced by another.
            Console.WriteLine(ex.Message);
            return 2;
        }
        if(listModels) {
            Console.WriteLine(Commands.Invoke(agent, "/models", "").Reply);
            return agent.Settings.AvailableModels == null ? 1 : 0;
        }

        Console.WriteLine(
            $"minihax - {Environment.CurrentDirectory}. Type /help for commands. Log: minihax.log");
        ModelSettings settings = agent.Settings;
        Console.WriteLine($"Model {settings.Model}, effort {settings.Effort ?? "model default"}, " +
                          $"summary {settings.Summary ?? "off"}");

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

            // Lines that start with / are commands for minihax, not prompts (see Commands.cs).
            CommandResult command = Commands.Run(agent, line);
            if(command == null) {
                // There is no window to keep responsive, so the loop simply runs on this
                // thread and the prompt returns when the answer is complete.
                Console.WriteLine("Working...");
                try {
                    Console.WriteLine(agent.Ask(line));
                } catch(Exception ex) {
                    ShowError(ex);
                }
                // The same totals the window's status bar shows. The log has every request.
                Console.WriteLine(
                    $"[{settings.Model} | this turn " +
                    $"{RequestStats.TotalTokens(agent.Stats.Turn)} tokens | conversation " +
                    $"{RequestStats.TotalTokens(agent.Stats.Conversation)} tokens]");
                Console.WriteLine();
            } else if(command.Exit) {
                return 0;
            } else {
                Console.WriteLine(command.Reply);
            }
        }
    }

    // Prints an exception's message and logs it in full.
    static void ShowError(Exception ex) {
        Console.WriteLine($"Error: {ex.Message}");
        Log($"Error: {ex.Message}", ex.ToString());
    }

    // The agent's log callback. Appends the summary with a timestamp, then the detail (if any)
    // indented by four spaces, then a blank line. The agent runs on this program's only
    // thread, so calls never overlap.
    static void Log(string summary, string detail = null) {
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
