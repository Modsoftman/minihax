// SPDX-License-Identifier: MIT

using System.Linq;
using System.Text;

// /mcp: lists the MCP servers in ~/.minihax/mcp.json, whether each is connected, and its tools.
// The servers are connected when minihax starts; to change them, edit the file and restart.
public class McpCommand : Command
{
    public override string Name => "/mcp";

    public override string Description => "list the MCP servers and their tools";

    public override CommandResult Run(Agent agent, string parameter)
    {
        if(agent.McpServers.Count == 0) {
            return new CommandResult(
                $"No MCP servers. List them in {McpConfig.DisplayPath} and start minihax again.");
        }
        var text = new StringBuilder($"MCP servers in {McpConfig.DisplayPath}:\n");
        foreach(McpServer server in agent.McpServers) {
            text.Append($"\n{server.Name}: {server.Config.Where}\n");
            if(!server.Connected) {
                text.Append($"  not connected: {server.Error}\n");
                continue;
            }
            text.Append($"  connected to {server.ServerInfo}, protocol {server.AgreedVersion}, " +
                        $"{server.Tools.Count} tool(s)" +
                        (server.Instructions == null ? "" : ", with instructions") + "\n");
            foreach(McpTool tool in server.Tools) {
                string firstLine = tool.Description.Split('\n').First();
                text.Append($"  {tool.Name}: {firstLine}\n");
            }
        }
        if(!agent.SystemContext.IsIncluded(SystemContext.McpToolsPart)) {
            text.Append($"\n{SystemContext.McpToolsPart} is left out of the system context, so the " +
                        "model is offered none of these tools.\n");
        }
        return new CommandResult(text.ToString().TrimEnd());
    }
}
