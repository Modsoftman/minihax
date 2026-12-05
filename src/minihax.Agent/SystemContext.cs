// SPDX-License-Identifier: MIT
// STYLE: Literate
//
// minihax: a small agentic coding harness, for teaching.
// Copyright (c) 2026 David Penny.
//
// Derived from hax, https://github.com/OleksandrChekhovskyi/hax,
// copyright (c) 2026 Oleksandr Chekhovskyi. See LICENSE.
//
// This file is the system context, and it is meant to be read from top to bottom.
//
// Every request to the model sends three things: the system prompt, the tools on offer, and
// the conversation so far. The system context is the first two: everything the harness sends
// with every request besides the conversation. It is what the model knows before the user has
// said a word, and it is how the harness tells the model who it is, where it is running, what
// the project expects, and what it can do.
//
// The system prompt is built by step 1 of the agent loop [see Agent.cs] from parts made here,
// one after another, joined by blank lines. The tool definitions are step 2's. Each part has a
// name, and seven names cover it all:
//
//   Fixed guidance     minihax's own guidance: who the model is, and how it should work.
//   Model guidance     Or instead, the guidance the model catalog gives for this model.
//   Environment        Facts about this machine that the model cannot find with its tools.
//   Project Context    The whole of ./AGENTS.md, if the project has one.
//   Memory             The index of memories kept from earlier conversations, and the memory
//                      tools that keep them.
//   MCP Tools          What the MCP servers asked the model to know, and their tools.
//   Local Tools        minihax's own tools, but for the memory tools.
//
// The last three bring tools with them, so leaving one out also leaves its tools out of the
// requests.
//
// Each part can be left out, to see what the model does without it: that is what this file is
// for. A part left out of a request is simply not there; the model cannot tell it was ever
// meant to be. Try asking where the project's rules are with Project Context left out, or what
// machine it is on without Environment, and the difference between what a model knows and
// what a harness tells it becomes plain.
//
// The agent holds one of these as Agent.SystemContext, and the window's menu of parts reads
// and changes it through the agent. Which parts are included changes only between
// conversations (Agent.IncludePart) [see Agent.cs], so that what is sent stays the same for a
// whole conversation: the prompt cache, and a fair experiment, both need that.


using System;                         // Environment, and the exceptions thrown
using System.Collections.Generic;     // List, HashSet and IReadOnlyList, of parts and names
using System.IO;                      // File, to read ./AGENTS.md
using System.Linq;                    // Contains, Where and Any, over parts and names
using System.Net.Http;                // HttpMessageHandler the tests pass in place of the network
using System.Runtime.InteropServices; // RuntimeInformation, for the operating system's name


// PROMPT PART
// One part of the system prompt: its name, one of SystemContext.PartNames; where its text came
// from, for the log; and the text itself.
//
public record PromptPart(string Name, string Source, string Text);


// SYSTEM CONTEXT
// Which parts of the system context are included, and how the system prompt's parts are made
// for step 1. What it offers:
//
//   SystemContext(...)       Keeps what the parts are made from, and finds the public IP.
//   PartNames                The seven names, in order, and a constant for each.
//   IsIncluded(name)         Whether a part is in every request.
//   IsAvailable(name)        Whether a part can be included now.
//   Offers(tool)             Whether requests offer a tool, which depends on its part.
//   Include(name, on, ...)   Puts a part in every request, or leaves it out.
//   Build(conversationId)    Step 1: makes the included parts of the system prompt.
//
public class SystemContext {
    // The seven parts: five that can be in the system prompt, MCP Tools, then the tool
    // definitions of step 2. MCP Tools is everything from the MCP servers: their instructions,
    // a part of the system prompt, and their tools' definitions. Local Tools is minihax's own
    // tools but for the memory tools, which go with Memory.
    //
    // Fixed guidance is minihax's own (FixedGuidanceText); Model guidance is the guidance the
    // catalog gives for the current model, written for the codex CLI. At most one of the two
    // is included. Model guidance starts left out, and needs a model the catalog has guidance
    // for (IsAvailable).
    public const string FixedGuidance = "Fixed guidance";
    public const string ModelGuidance = "Model guidance";
    public const string EnvironmentPart = "Environment";
    public const string ProjectContext = "Project Context";
    public const string MemoryPart = "Memory";
    public const string McpToolsPart = "MCP Tools";
    public const string ToolDefinitionsPart = "Local Tools";
    public static readonly IReadOnlyList<string> PartNames = new[] {
        FixedGuidance, ModelGuidance, EnvironmentPart, ProjectContext, MemoryPart,
        McpToolsPart, ToolDefinitionsPart,
    };

    // Adapted from hax's DEFAULT_SYSTEM_PROMPT (src/agent_core.c), keeping only what fits a
    // read-only agent. The other parts come after it. Each paragraph is wrapped to fit the
    // source width; the model reads a line break inside a paragraph as a space. Notice how
    // little it says: the model already knows how to code, so the guidance only says what
    // kind of assistant to be.
    const string FixedGuidanceText = """
        You are minihax, a minimalist coding assistant running as a desktop app on the user's
        computer. You can list folders, find files by name, search their contents and read
        them, but you cannot edit files or run commands.

        Prefer action over explanation: when a question can be answered by reading a file, do
        so. Use tools to find files and to find where something is, rather than reading
        file after file. Call several tools in one response when they are independent. Be
        concise: no filler, no trailing summaries. Reference code as path:line.

        When something is ambiguous, infer from the code and pick a sensible default rather
        than stopping. If a task needs changes you cannot make, say exactly what should be
        changed.
        """;

    // Files in the project are named relative to the working directory, which Environment
    // gives in full, so that the prompt's lines stay short.
    const string AgentsMd = "./AGENTS.md";

    // What the parts are made from, kept by the constructor. And the names of the parts left
    // out of every request: at the start only Model guidance, since Fixed guidance is in.
    readonly Logger log; // the agent's log callback
    readonly ModelSettings settings; // the model, which Environment names, and its guidance
    readonly McpServerConnections mcpServers; // whose instructions are the MCP Tools part
    readonly string publicIp; // as the internet sees this machine (PublicIp.cs)
    readonly HashSet<string> omittedParts = new HashSet<string> { ModelGuidance };


    // CONSTRUCTOR
    // Keeps "log", "settings", the model the Environment part names, and "mcpServers", whose
    // instructions are the MCP Tools part. Finds this machine's public IP address, for the
    // Environment part, by asking a web service. That is done once, here, not each time the
    // prompt is built, since it means a web request. "httpHandler" is for tests, as in Agent.
    // An address that cannot be found is only logged, so this does not throw for it.
    //
    public SystemContext(Logger log, ModelSettings settings,
                         McpServerConnections mcpServers, HttpMessageHandler httpHandler) {
        this.log = log;
        this.settings = settings;
        this.mcpServers = mcpServers;
        publicIp = PublicIp.Find(log, httpHandler);
    }


    // IS INCLUDED
    // Returns whether the part "name" is in every request: whether it is not among the parts
    // left out.
    //
    public bool IsIncluded(string name) => !omittedParts.Contains(name);


    // IS AVAILABLE
    // Returns whether the part "name" can be included now. Only Model guidance can be
    // unavailable: when there is no catalog, or it has no guidance for the current model.
    //
    public bool IsAvailable(string name) =>
        name != ModelGuidance || settings.ModelInfo?.BaseInstructions is not null;


    // OFFERS
    // Returns whether requests offer "tool": an MCP server's while MCP Tools is included, a
    // memory tool while Memory is, and minihax's other tools while Local Tools is. The memory
    // tools go with the Memory part, which says how to use them and holds the index they keep;
    // offering one without the other would make no sense. Step 2 and every request ask this of
    // each tool, through the toolbox.
    //
    public bool Offers(Tool tool) =>
        IsIncluded(tool is McpTool ? McpToolsPart
                   : tool is MemoryTool ? MemoryPart
                   : ToolDefinitionsPart);


    // INCLUDE
    // Puts "name", one of PartNames, in every request if "included" is true, or leaves it
    // out. Including one guidance part leaves the other out. "duringConversation", which the
    // agent says, is true if a conversation has started. Returns false if the part was
    // already so, and true if it changed. Throws if there is no such part, if it would change
    // during a conversation, or if it is Model guidance and the model has none.
    //
    public bool Include(string name, bool included, bool duringConversation) {
        // First the reasons to refuse, in order. Asking for what is already so is not one of
        // them: it changes nothing, so it is allowed even during a conversation.
        if(!PartNames.Contains(name)) throw new ArgumentException(
                $"There is no part called {name}.");

        if(IsIncluded(name) == included) return false;

        if(duringConversation) throw new InvalidOperationException(
                "Changing the system context starts a new conversation. Clear this one first.");

        if(included && !IsAvailable(name)) throw new InvalidOperationException(
                $"The model catalog has no guidance for {settings.Model}.");

        // Then the change. The two guidance parts are alternatives, so including one leaves
        // the other out; leaving one out does not bring the other in, so both can be out.
        if(!included) {
            omittedParts.Add(name);
        } else {
            omittedParts.Remove(name);
            if(name == FixedGuidance) {
                omittedParts.Add(ModelGuidance);
            } else if(name == ModelGuidance) {
                omittedParts.Add(FixedGuidance);
            }
        }
        return true;
    }


    // BUILD
    // 1. Makes the parts of the system prompt, in order: guidance (Fixed or Model), facts
    //    about this machine, ./AGENTS.md if there is one, the memory index (Memories.cs), then
    //    what the MCP servers asked the model to know, if any did. Each is logged, or logged
    //    as omitted. "conversationId" is the conversation the memory tools save in. Returns
    //    only the included parts. Throws if AGENTS.md cannot be read. (A memory index that
    //    cannot be read is reported in the Memory part instead.)
    //
    public List<PromptPart> Build(string conversationId) {
        FallBackToFixedGuidance();

        // Every part that exists is made, included or not, so that the log can account for
        // each. The parts left out are removed at the end.
        var parts = new List<PromptPart>();
        parts.Add(new PromptPart(FixedGuidance, "the FixedGuidanceText constant in " +
                                 "SystemContext.cs", FixedGuidanceText));

        if(IsAvailable(ModelGuidance)) {
            parts.Add(new PromptPart(ModelGuidance,
                $"base_instructions in the model catalog's entry for {settings.Model}",
                settings.ModelInfo.BaseInstructions));
        }

        parts.Add(MakeEnvironment());

        if(File.Exists(AgentsMd)) parts.Add(MakeProjectContext());

        // Built even when it is left out, because it also tells the memory tools which
        // conversation they save in.
        parts.Add(Memories.PromptPart(conversationId));

        if(mcpServers.Instructions is not null) parts.Add(MakeMcpInstructions());

        LogParts(parts);
        parts.RemoveAll(part => !IsIncluded(part.Name));

        return parts;
    }


    // FALL BACK TO FIXED GUIDANCE
    // 1. Model guidance can stop being available while it is included: after a switch to a
    //    model the catalog has none for, or a new catalog. Fixed guidance then takes its
    //    place, and the log says so. It does not switch back by itself.
    //
    void FallBackToFixedGuidance() {
        if(!IsIncluded(ModelGuidance) || IsAvailable(ModelGuidance)) return;
        omittedParts.Add(ModelGuidance);
        omittedParts.Remove(FixedGuidance);
        log($"1. Model guidance unavailable: the model catalog has none for " +
            $"{settings.Model}, so Fixed guidance is used");
    }


    // MAKE ENVIRONMENT
    // Returns the Environment part: facts about this machine that the model cannot find with
    // its tools, such as the working directory and the model's own name. A model knows a great
    // deal, but not which machine it runs on, or even which model it is, unless it is told.
    //
    PromptPart MakeEnvironment() =>
        new PromptPart(EnvironmentPart, "this machine, read when the prompt is built",
            "# Environment\n\n" +
            "- Harness: minihax by Dave Penny\n" +
            $"- Working directory: {Environment.CurrentDirectory}\n" +
            $"- Operating system: {RuntimeInformation.OSDescription}\n" +
            $"- Public IP address: {publicIp}\n" +
            $"- Model: {settings.Model}");


    // MAKE PROJECT CONTEXT
    // Returns the Project Context part: the whole of ./AGENTS.md. Coding models tend to open
    // AGENTS.md first, so it says it is already here in full. Throws if the file cannot be
    // read.
    //
    static PromptPart MakeProjectContext() =>
        new PromptPart(ProjectContext, AgentsMd,
            "# Project Context\n\n" +
            $"The full text of {AgentsMd} is included below, so there is no need to read " +
            "it. Its guidance overrides the assistant defaults above.\n\n" +
            $"## {AgentsMd}\n\n" +
            File.ReadAllText(AgentsMd));


    // MAKE MCP INSTRUCTIONS
    // Returns the MCP Tools part: the instructions the MCP servers gave. A server's
    // instructions are text it wrote, which goes to the model unchecked, as its tools'
    // descriptions do. Claude Code does the same.
    //
    PromptPart MakeMcpInstructions() =>
        new PromptPart(McpToolsPart, "replies from MCP servers",
            "# MCP Server Instructions\n\n" +
            "Tools named mcp__<server>__<tool> belong to MCP servers. These servers gave " +
            "instructions for using their tools:\n\n" +
            mcpServers.Instructions);


    // LOG PARTS
    // 1. Logs each of "parts" that is included, with its text as the detail; then each part
    //    that was left out, and each included part that has nothing to hold.
    //
    void LogParts(List<PromptPart> parts) {
        foreach(PromptPart part in parts.Where(part => IsIncluded(part.Name))) {
            log($"1. System prompt part: {part.Name}, from {part.Source} " +
                $"({part.Text.Length:N0} chars)", part.Text);
        }

        // A guidance part left out because the other one is in is not worth a line of its own.
        // Local Tools is not a part of the system prompt, so it has no line here either.
        bool otherGuidance(string name) =>
            name == FixedGuidance ?
                IsIncluded(ModelGuidance) :
                (name==ModelGuidance && IsIncluded(FixedGuidance));

        foreach(string name in PartNames.Where(name => name != ToolDefinitionsPart &&
                                                       !IsIncluded(name) &&
                                                       !otherGuidance(name))) {
            log($"1. System prompt part omitted: {name}, as the system context asks");
        }

        // A part that is included but could not be made, because there was nothing to make it
        // from, is logged too, so that its absence is not a mystery.
        bool built(string name) => parts.Any(part => part.Name == name);
        if(IsIncluded(ProjectContext) && !built(ProjectContext)) {
            log($"1. No Project Context part: there is no {AgentsMd}");
        }
        if(IsIncluded(McpToolsPart) && !built(McpToolsPart)) {
            log("1. No MCP Tools part: no MCP server gave instructions");
        }
    }
}
