// SPDX-License-Identifier: MIT
// STYLE: Literate
//
// minihax: a small agentic coding harness, for teaching.
// Copyright (c) 2026 David Penny.
//
// This file holds the tools the agent offers the model, and it is meant to be read from top to
// bottom.
//
// The agent loop deals with tools in three of its steps [see Agent.cs]. Step 2 defines them,
// once, when the agent starts. Step 4 sends their definitions with every request, so the
// model knows what it may call. Step 6 runs each tool call the model's reply asks for, by
// name. All three go through the toolbox, which holds every tool.
//
// The toolbox finds minihax's own tools itself, by reflection (Discovery.cs): every class in
// this library that derives from Tool is one [see Tool.cs]. No list of tools has to be kept
// anywhere, so adding a tool means only writing its class. The tools of MCP servers are added
// after them (Mcp/McpTool.cs); the toolbox runs both kinds the same way.
//
// Names matter here more than anywhere. The model calls a tool by its name and nothing else,
// so no two tools may share one, and a name the model makes up must be answered, not crash
// the loop. The toolbox refuses the first when it is made, and answers the second with an
// error the model can read.
//
// The toolbox also describes a call briefly for people, such as read(path: Program.cs), which
// the window shows in place of the call's id.

using System;                      // Func, Exception, ArgumentException, InvalidOperationException
using System.Collections.Generic;  // List and IEnumerable, for the tools
using System.Linq;                 // Any, Select, Where and FirstOrDefault over the tools
using System.Text.Json;            // JsonException, for a call's arguments that are not JSON
using System.Text.Json.Nodes;      // JsonArray, JsonObject and JsonNode: definitions and arguments


// TOOLBOX
// Every tool in this library, in name order, then any others the agent was given, such as
// the tools of MCP servers, in their order. Looked up by name. It offers:
//   Names                   the names of all the tools, in order
//   Definitions(offered)    the definitions a request sends, of the tools it offers
//   Execute(name, json)     runs one call from the model, and never throws
//   Summarize(name, json)   a short description of a call, for people
//
public class Toolbox {
    // The tools, in the order the model is told of them.
    readonly List<Tool> tools;


    // CONSTRUCTOR
    // 2. Finds and creates one instance of each tool class, in name order, then adds "more",
    //    the tools from elsewhere, such as the MCP servers', or null for none. Logs them all to
    //    "log" as step 2, with every definition as the detail. Throws if two tools have the
    //    same name, since the model could not tell them apart, or if a tool class cannot be
    //    created.
    //
    public Toolbox(Logger log, IEnumerable<Tool> more = null) {
        tools = Discovery.CreateAll<Tool>();
        foreach(Tool tool in more ?? Enumerable.Empty<Tool>()) {
            if(tools.Any(existing => existing.Name == tool.Name)) {
                throw new InvalidOperationException($"More than one tool is named '{tool.Name}'.");
            }
            tools.Add(tool);
        }
        log("2. Tools defined: " + string.Join(", ", Names),
            Definitions(tool => true).ToJsonString(Json.Readable));
    }

    // The names of all the tools, in order.
    public IEnumerable<string> Names => tools.Select(tool => tool.Name);


    // DEFINITIONS
    // 4. Returns the definitions of the tools that "offered" says to offer, as the request's
    //    "tools" field. The selector comes from SystemContext.Offers, so leaving out a part of
    //    the system context can also leave out its tools [see SystemContext.cs].
    //
    public JsonArray Definitions(Func<Tool, bool> offered) {
        return new JsonArray(tools.Where(offered)
                                  .Select(tool => (JsonNode)tool.Definition()).ToArray());
    }


    // EXECUTE
    // 6. Runs one tool call: the tool called "name", with "argumentsJson", the arguments the
    //    model passed as JSON text. Returns the text the model sees. A model can ask for a
    //    tool that does not exist, and it is told so, like any other error, so this does not
    //    throw.
    //
    public string Execute(string name, string argumentsJson) {
        Tool tool = tools.FirstOrDefault(candidate => candidate.Name == name);
        return tool is null ? "error: unknown tool" : tool.Execute(argumentsJson);
    }

    // The longest a parameter's value may be in a summary.
    public const int MaxSummaryValue = 40;


    // SUMMARIZE
    // Returns a short description for people of a call to the tool "name" with
    // "argumentsJson", such as `read(path: Program.cs, offset: 10)`, which a front end can
    // show in place of the call's id. Long values lose their middle, so a long path keeps both
    // its first folders and its file name. Arguments that are not a JSON object are shown as
    // they are, shortened the same way, so this does not throw.
    //
    public static string Summarize(string name, string argumentsJson) {
        string parameters;
        try {
            parameters = JsonNode.Parse(argumentsJson) is JsonObject args
                ? string.Join(", ", args.Select(arg =>
                    $"{arg.Key}: {Shorten(arg.Value?.ToString() ?? "null")}"))
                : Shorten(argumentsJson);
        } catch(Exception ex) when(ex is JsonException || ex is ArgumentException) {
            parameters = Shorten(argumentsJson); // not JSON, or a parameter given twice
        }
        return $"{name}({parameters})";
    }


    // SHORTEN
    // Returns "value" on one line, no longer than MaxSummaryValue: a longer one keeps its
    // start and its end, with … in place of the middle.
    //
    static string Shorten(string value) {
        value = value.ReplaceLineEndings(" ");
        if(value.Length <= MaxSummaryValue) return value;
        int head = (MaxSummaryValue - 1) / 2;
        int tail = MaxSummaryValue - 1 - head;
        return value.Substring(0, head) + "…" + value.Substring(value.Length - tail);
    }
}
