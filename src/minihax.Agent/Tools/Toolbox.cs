// SPDX-License-Identifier: MIT
//
// The tools the agent offers the model. Step 2 of the loop sends their definitions with every
// request, and step 6 asks the toolbox to run each tool call by name.
//
// The toolbox finds the tools itself, by reflection (Discovery.cs): every class in this
// library that derives from Tool is one. No list of tools has to be kept anywhere, so adding a
// tool means only writing its class.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

// Every tool in this library, in name order and looked up by name.
public class Toolbox
{
    readonly List<Tool> tools;

    // Finds and creates one instance of each tool class, in name order.
    public Toolbox()
    {
        tools = Discovery.CreateAll<Tool>(tool => tool.Name);
    }

    public IEnumerable<string> Names => tools.Select(tool => tool.Name);

    // Every tool's definition, as the request's "tools" field.
    public JsonArray Definitions()
    {
        return new JsonArray(tools.Select(tool => (JsonNode)tool.Definition()).ToArray());
    }

    // Runs one tool call and returns the text the model sees. A model can ask for a tool that
    // does not exist, and it is told so, like any other error.
    public string Execute(string name, string argumentsJson)
    {
        Tool tool = tools.FirstOrDefault(candidate => candidate.Name == name);
        return tool == null ? "error: unknown tool" : tool.Execute(argumentsJson);
    }

    // The longest a parameter's value may be in a summary.
    public const int MaxSummaryValue = 40;

    // A short description of a tool call for people, such as `read(path: Program.cs,
    // offset: 10)`, which a front end can show in place of the call's id. Long values lose
    // their middle, so a long path keeps both its first folders and its file name. Arguments
    // that are not a JSON object are shown as they are, shortened the same way.
    public static string Summarize(string name, string argumentsJson)
    {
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

    // A value on one line, no longer than MaxSummaryValue.
    static string Shorten(string value)
    {
        value = value.ReplaceLineEndings(" ");
        if(value.Length <= MaxSummaryValue) {
            return value;
        }
        int head = (MaxSummaryValue - 1) / 2;
        int tail = MaxSummaryValue - 1 - head;
        return value.Substring(0, head) + "…" + value.Substring(value.Length - tail);
    }
}
