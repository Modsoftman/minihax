// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;

// Deletes a project memory (Memories.cs): its file and its line in the index.
public class DeleteMemoryTool : Tool
{
    public override string Name => "delete_memory";

    public override string Description =>
        "Delete a project memory that is wrong or no longer useful: its file and its line in " +
        "the index, MEMORY.md. Returns what changed and the index as it now stands.";

    protected override string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "name": {"type": "string", "description": "The memory's name, without .md"}
          },
          "required": ["name"]
        }
        """;

    protected override string Run(JsonObject args)
    {
        return Memories.Delete(Required(args, "name"));
    }
}
