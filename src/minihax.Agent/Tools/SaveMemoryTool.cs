// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;


// SAVE MEMORY TOOL
// Saves a memory (Memories.cs): writes its file, with front matter the harness makes,
// and adds or updates its line in the index. The model gives only the facts, so every
// memory file has the same shape whichever model wrote it.
//
public class SaveMemoryTool: MemoryTool {
    public override string Name => "save_memory";

    public override string Description =>
        "Save a memory for later conversations, or replace the memory of the same " +
        "name. Give only the facts: the harness writes the file's front matter and its line " +
        "in the index, MEMORY.md, whose title is made from the name. Types: user (who the user " +
        "is), feedback (guidance on how to work, with the reason), project (decisions, goals " +
        "and constraints the code does not show), reference (pointers to outside resources). " +
        "Returns what changed and the index as it now stands.";

    // JSON strings cannot be split across lines, so each description is kept short.
    protected override string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "name": {
              "type": "string",
              "description": "kebab-case file name without .md, such as build-environment"
            },
            "description": {
              "type": "string",
              "description": "One line, at most 200 characters, for the index"
            },
            "type": {
              "type": "string",
              "enum": ["user", "feedback", "project", "reference"]
            },
            "content": {
              "type": "string",
              "description": "The memory in Markdown, without front matter"
            }
          },
          "required": ["name", "description", "type", "content"]
        }
        """;

    protected override string Run(JsonObject args) {
        return Memories.Save(Required(args, "name"), Required(args, "description"),
                             Required(args, "type"), Required(args, "content"));
    }
}
