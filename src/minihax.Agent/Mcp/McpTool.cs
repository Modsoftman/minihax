// SPDX-License-Identifier: MIT
//
// One tool of an MCP server, as the model sees it: a Tool like minihax's own, whose Run asks
// the server to do the work. The model cannot tell the two kinds apart, except by the name.
//
// Its name is mcp__<server>__<tool>, as in Claude Code, so that two servers can each have a
// tool called search, and so that a reader of the log knows where a call went. The API
// allows only letters, digits, _ and - in a name, at most 64 characters, so any other
// character becomes _, and a tool whose name would still be too long is left out.
//
// Discovery does not create this class, as it does the other tools: an McpTool is made from
// what a server says, so it needs its server and definition (see Discovery.cs).

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;


// MCP TOOL
// One tool of one MCP server, offered to the model under a name that says which server.
//
[NotDiscovered]
public class McpTool: Tool {
    const int MaxNameLength = 64;

    readonly McpServer server;
    readonly string parametersJson;


    // CONSTRUCTOR
    // Keeps "server", which runs the tool, "name", the name the model sees, "serverName", the
    // name the server knows, "description" and "parametersJson", the tool's schema. Only From
    // calls it, once it has checked the definition.
    //
    McpTool(McpServer server, string name, string serverName, string description,
            string parametersJson) {
        this.server = server;
        Name = name;
        ServerName = serverName;
        Description = description;
        this.parametersJson = parametersJson;
    }

    public override string Name { get; }

    // The name the server knows the tool by, which tools/call sends.
    public string ServerName { get; }

    // As the server wrote it. Like everything a server sends, it reaches the model unchecked,
    // so a server can steer the model, for good or ill: connect only to servers you trust.
    public override string Description { get; }

    protected override string ParametersJson => parametersJson;

    protected override string Run(JsonObject args) => server.CallTool(ServerName, args);


    // FROM
    // Makes a tool of "server" from "definition", one entry of its tools/list reply. Returns
    // the tool, or null if it cannot be offered to the model, with "problem" set to the
    // reason; "problem" is null otherwise. Does not throw for a bad entry.
    //
    public static McpTool From(McpServer server, JsonObject definition, out string problem) {
        string serverName = (string)definition["name"];
        problem = null;
        if(string.IsNullOrEmpty(serverName)) {
            problem = "it has no name";
            return null;
        }
        string name = $"mcp__{server.Name}__" + Regex.Replace(serverName, "[^A-Za-z0-9_-]", "_");
        if(name.Length > MaxNameLength) {
            problem = $"{name} is longer than the {MaxNameLength} characters the API allows";
            return null;
        }
        // MCP's inputSchema is a JSON schema, as the API's parameters are. The API wants an
        // object with properties, even when there are none, and $schema means nothing to it.
        JsonObject schema = definition["inputSchema"]?.DeepClone() as JsonObject ??
                            new JsonObject { ["type"] = "object" };
        schema.Remove("$schema");
        if(!schema.ContainsKey("properties")) {
            schema["properties"] = new JsonObject();
        }
        string description = (string)definition["description"] ??
                             (string)definition["title"] ?? "";
        return new McpTool(server, name, serverName, description, schema.ToJsonString());
    }
}
