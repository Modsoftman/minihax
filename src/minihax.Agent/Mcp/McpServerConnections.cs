// SPDX-License-Identifier: MIT
//
// The MCP servers in ~/.minihax/mcp.json, in its order, each connected or with the reason it is
// not. The agent keeps them as it keeps its Toolbox: the toolbox holds every tool, the servers'
// included, and this holds the connections those tools need. It also gathers what the system
// prompt wants from all the servers at once: their tools and their instructions.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;


// MCP SERVER CONNECTIONS
// The list of MCP servers, made by ConnectAll, with what the agent needs from all of them
// together.
//
public class McpServerConnections: ReadOnlyCollection<McpServer>, IDisposable {
    McpServerConnections(IList<McpServer> servers): base(servers) {
    }


    // CONNECT ALL
    // Connects to every server in ~/.minihax/mcp.json, one after another, and logs it all to
    // "log". A server that cannot be reached is logged and kept, with no tools, so that /mcp
    // can say why; the whole file is logged and left out if it cannot be read. MCP servers add
    // tools, and minihax works without them, so this does not throw for any of that.
    // "httpHandler" is for tests, which answer in place of the network; otherwise it is null.
    // Returns the servers, in the file's order.
    //
    public static McpServerConnections ConnectAll(Logger log,
                                        HttpMessageHandler httpHandler) {
        var servers = new List<McpServer>();
        List<McpServerConfig> configs;
        try {
            configs = McpConfig.Load();
        } catch(InvalidOperationException ex) {
            log($"MCP: no servers, because {McpConfig.DisplayPath} cannot be used: {ex.Message}");
            return new McpServerConnections(servers);
        }
        if(configs.Count == 0) {
            log(File.Exists(McpConfig.FilePath)
                    ? $"MCP: no servers in {McpConfig.DisplayPath}"
                    : $"MCP: no servers, as there is no {McpConfig.DisplayPath}");
            return new McpServerConnections(servers);
        }
        log($"MCP: {configs.Count} server(s) in {McpConfig.DisplayPath}: " +
            string.Join(", ", configs.Select(config => config.Name)),
            File.ReadAllText(McpConfig.FilePath));
        foreach(McpServerConfig config in configs) {
            var server = new McpServer(config, log);
            server.Connect(httpHandler);
            servers.Add(server);
        }
        return new McpServerConnections(servers);
    }

    // Every server's tools, server by server. A server that is not connected has none.
    public IEnumerable<McpTool> Tools => this.SelectMany(server => server.Tools);

    // The servers' instructions for the model, each under a "## <server>" heading, or null if
    // none gave any. Step 1 puts them in the MCP Tools part of the system prompt.
    public string Instructions {
        get {
            List<string> sections = this
                .Where(server => server.Instructions != null)
                .Select(server => $"## {server.Name}\n\n{server.Instructions}")
                .ToList();
            return sections.Count == 0 ? null : string.Join("\n\n", sections);
        }
    }


    // DISPOSE
    // Ends the servers minihax started, and tells HTTP servers that keep sessions that this
    // one is over.
    //
    public void Dispose() {
        foreach(McpServer server in this) {
            server.Dispose();
        }
    }
}
