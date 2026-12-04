// SPDX-License-Identifier: MIT
//
// Which MCP servers to connect to, read from ~/.minihax/mcp.json (see MinihaxHome).
// The file has the shape Claude Code's .mcp.json has, so a server's entry can be copied from
// one to the other:
//
//   {
//     "mcpServers": {
//       "time":  { "type": "http", "url": "https://time.now/mcp" },
//       "notes": { "type": "stdio", "command": "cmd", "args": ["/c", "npx", "notes-mcp"] },
//       "api":   { "type": "http", "url": "https://example.com/mcp",
//                  "headers": { "Authorization": "Bearer ${EXAMPLE_TOKEN}" } }
//     }
//   }
//
// minihax does no OAuth. A server that needs a key gets it from a header, and ${NAME} in a
// header, url, argument or env value is replaced by the environment variable NAME, so the key
// itself can stay out of the file.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;


// MCP SERVER CONFIG
// One server's entry. An "http" server has Url and Headers; a "stdio" server has Command, Args
// and Env, the environment variables its process gets besides minihax's own. An entry that
// cannot be used has only its Name and the Error that says why, so the other servers still
// connect.
//
public record McpServerConfig(
    string Name, string Type,
    string Url, IReadOnlyDictionary<string, string> Headers,
    string Command, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string> Env,
    string Error = null) {
    // Where the server is, for people: its URL, or its command line.
    public string Where => Type == "http" ? Url
                         : Type == "stdio" ? string.Join(" ", new[] { Command }.Concat(Args))
                         : McpConfig.DisplayPath;
}


// MCP CONFIG
// Reads ~/.minihax/mcp.json into one McpServerConfig per server.
//
public static class McpConfig {
    // The file's full path, and as it is shown to people and the model: ~/.minihax/mcp.json.
    public static string FilePath => Path.Combine(MinihaxHome.Folder, "mcp.json");
    public static string DisplayPath => MinihaxHome.Display(FilePath);

    // A server's name becomes part of each of its tools' names, mcp__<server>__<tool>, and
    // the API allows only these characters in a tool's name.
    static readonly Regex ServerName = new Regex("^[A-Za-z0-9_-]{1,32}$");


    // LOAD
    // Reads the file at "path", or at FilePath if it is null; the tests pass their own.
    // Returns its servers, in the file's order; no file means no servers. An entry that
    // cannot be used comes back with its Error. Throws, with a message that says what is
    // wrong, only for a file that cannot be used at all.
    //
    public static List<McpServerConfig> Load(string path = null) {
        path ??= FilePath;
        string shown = MinihaxHome.Display(path);
        var servers = new List<McpServerConfig>();
        if(!File.Exists(path)) {
            return servers;
        }
        JsonObject root;
        try {
            root = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
        } catch(Exception ex) when(ex is JsonException || ex is InvalidOperationException) {
            throw new InvalidOperationException($"{shown} is not a JSON object: {ex.Message}");
        }
        if(root?["mcpServers"] is not JsonObject entries) {
            throw new InvalidOperationException($"{shown} has no \"mcpServers\" object.");
        }
        foreach(var (name, value) in entries) {
            try {
                servers.Add(Parse(name, value as JsonObject));
            } catch(InvalidOperationException ex) {
                servers.Add(new McpServerConfig(name, null, null, null, null, null, null,
                                                ex.Message));
            }
        }
        return servers;
    }


    // PARSE
    // Reads "entry", the JSON of the server called "name", with each ${NAME} expanded.
    // Returns the server's config. Throws, with a message that names the server, if the name
    // or the entry cannot be used, so that Load can keep the message as the entry's Error.
    //
    static McpServerConfig Parse(string name, JsonObject entry) {
        string where = $"Server \"{name}\" in {DisplayPath}";
        if(!ServerName.IsMatch(name)) {
            throw new InvalidOperationException(
                $"{where}: a name may have only letters, digits, - and _, at most 32.");
        }
        if(entry == null) {
            throw new InvalidOperationException($"{where} is not an object.");
        }
        string url = Expand((string)entry["url"]);
        string command = Expand((string)entry["command"]);
        // Claude Code lets the type be left out when the entry makes it plain.
        string type = (string)entry["type"] ?? (command != null ? "stdio" : "http");
        if(type == "sse") {
            throw new InvalidOperationException(
                $"{where}: the old HTTP+SSE transport is not supported. Most servers that " +
                "offer it also offer Streamable HTTP, \"type\": \"http\", at another URL.");
        }
        if(type == "http" && url == null) {
            throw new InvalidOperationException($"{where} has no \"url\".");
        }
        if(type == "stdio" && command == null) {
            throw new InvalidOperationException($"{where} has no \"command\".");
        }
        if(type != "http" && type != "stdio") {
            throw new InvalidOperationException(
                $"{where}: \"type\" must be \"http\" or \"stdio\", not \"{type}\".");
        }
        List<string> args = (entry["args"] as JsonArray ?? new JsonArray())
            .Select(arg => Expand((string)arg)).ToList();
        return new McpServerConfig(name, type, url, Strings(entry["headers"]),
                                   command, args, Strings(entry["env"]));
    }


    // STRINGS
    // Returns "node", a JSON object of strings such as "headers" or "env", as a dictionary,
    // with each value expanded; an empty one if "node" is not an object. Throws if a value
    // uses an environment variable that is not set.
    //
    static Dictionary<string, string> Strings(JsonNode node) {
        var strings = new Dictionary<string, string>();
        foreach(var (key, value) in node as JsonObject ?? new JsonObject()) {
            strings[key] = Expand((string)value);
        }
        return strings;
    }


    // EXPAND
    // Returns "value" with each ${NAME} replaced by the environment variable NAME, or null if
    // "value" is null. Throws if a variable is not set, because a header such as "Bearer "
    // with no key would only fail later, and less clearly.
    //
    static string Expand(string value) {
        if(value == null) {
            return null;
        }
        return Regex.Replace(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", match =>
            Environment.GetEnvironmentVariable(match.Groups[1].Value) ??
            throw new InvalidOperationException(
                $"{DisplayPath} uses ${{{match.Groups[1].Value}}}, which is not set."));
    }
}
