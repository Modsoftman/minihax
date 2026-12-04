// SPDX-License-Identifier: MIT
//
// The system context: everything the harness sends with every request besides the
// conversation. That is the system prompt, which step 1 of the loop (Agent.cs) builds from
// the parts made here, and the tool definitions of step 2. Each part has a name, and each can
// be left out, to see what the model does without it. A part left out of a request is simply
// not there: the model cannot tell it was ever meant to be.
//
// The agent holds one of these as Agent.SystemContext. It changes which parts are included
// only between conversations (Agent.IncludePart), so that what is sent stays the same for a
// whole conversation: the prompt cache, and a fair experiment, both need that.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;


// PROMPT PART
// One part of the system prompt: its name, where its text came from, and the text.
//
public record PromptPart(string Name, string Source, string Text);


// SYSTEM CONTEXT
// Which parts of the system context are included, and how the system prompt's parts are
// made for step 1.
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
    // source width; the model reads a line break inside a paragraph as a space.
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

    public bool IsIncluded(string name) => !omittedParts.Contains(name);

    // Whether a part can be included now. Only Model guidance can be unavailable: when there
    // is no catalog, or it has no guidance for the current model.
    public bool IsAvailable(string name) =>
        name != ModelGuidance || settings.ModelInfo?.BaseInstructions != null;

    // Whether requests offer this tool: an MCP server's while MCP Tools is included, a memory
    // tool while Memory is, and minihax's other tools while Local Tools is. The memory tools go
    // with the Memory part, which says how to use them and holds the index they keep.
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
        if(!PartNames.Contains(name)) {
            throw new ArgumentException($"There is no part called {name}.");
        }
        if(IsIncluded(name) == included) {
            return false;
        }
        if(duringConversation) {
            throw new InvalidOperationException(
                "Changing the system context starts a new conversation. Clear this one first.");
        }
        if(included && !IsAvailable(name)) {
            throw new InvalidOperationException(
                $"The model catalog has no guidance for {settings.Model}.");
        }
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
    //    only the included parts. Throws if AGENTS.md or the memory index cannot be read.
    //
    public List<PromptPart> Build(string conversationId) {
        FallBackToFixedGuidance();
        var parts = new List<PromptPart>();
        parts.Add(new PromptPart(FixedGuidance, "the FixedGuidanceText constant in " +
                                 "SystemContext.cs", FixedGuidanceText));
        if(IsAvailable(ModelGuidance)) {
            parts.Add(new PromptPart(ModelGuidance,
                $"base_instructions in the model catalog's entry for {settings.Model}",
                settings.ModelInfo.BaseInstructions));
        }
        parts.Add(MakeEnvironment());
        if(File.Exists(AgentsMd)) {
            parts.Add(MakeProjectContext());
        }
        // Built even when it is left out, because it also tells the memory tools which
        // conversation they save in.
        parts.Add(Memories.PromptPart(conversationId));
        if(mcpServers.Instructions != null) {
            parts.Add(MakeMcpInstructions());
        }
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
        if(IsIncluded(ModelGuidance) && !IsAvailable(ModelGuidance)) {
            omittedParts.Add(ModelGuidance);
            omittedParts.Remove(FixedGuidance);
            log($"1. Model guidance unavailable: the model catalog has none for " +
                $"{settings.Model}, so Fixed guidance is used");
        }
    }


    // MAKE ENVIRONMENT
    // Returns the Environment part: facts about this machine that the model cannot find with
    // its tools, such as the working directory and the model's own name.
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
        bool otherGuidance(string name) =>
            name == FixedGuidance ? IsIncluded(ModelGuidance)
            : name == ModelGuidance && IsIncluded(FixedGuidance);
        foreach(string name in PartNames.Where(name => name != ToolDefinitionsPart &&
                                                       !IsIncluded(name) &&
                                                       !otherGuidance(name))) {
            log($"1. System prompt part omitted: {name}, as the system context asks");
        }
        bool built(string name) => parts.Any(part => part.Name == name);
        if(IsIncluded(ProjectContext) && !built(ProjectContext)) {
            log($"1. No Project Context part: there is no {AgentsMd}");
        }
        if(IsIncluded(McpToolsPart) && !built(McpToolsPart)) {
            log("1. No MCP Tools part: no MCP server gave instructions");
        }
    }
}
