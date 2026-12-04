// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;


// RECALL MEMORY TOOL
// Reads one memory (Memories.cs). Only the index is in the system prompt, so this is
// how the model reads what a memory says.
//
public class RecallMemoryTool: MemoryTool {
    public override string Name => "recall_memory";

    public override string Description =>
        "Read a memory listed in the memory index. Returns its whole file, front " +
        "matter included, or an error listing the memories there are.";

    protected override string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "name": {"type": "string", "description": "The memory's name, without .md"}
          },
          "required": ["name"]
        }
        """;

    protected override string Run(JsonObject args) {
        return Memories.Recall(Required(args, "name"));
    }
}
