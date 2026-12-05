// SPDX-License-Identifier: MIT
// STYLE: Literate
//
// minihax: a small agentic coding harness, for teaching.
// Copyright (c) 2026 David Penny.
//
// This file is one tool, read, which reads a file, and it is meant to be read from top to
// bottom.
//
// A coding agent spends much of its time reading. The model cannot see the project, so it
// asks for files, and reads them in the conversation. This tool is how. It is also the
// simplest whole example of a tool [see Tool.cs]: a name, a description written for the
// model, a schema for its arguments, and a Run method that does the work and returns text.
//
// Two things shape it. The context is not free: whatever a tool returns stays in the
// conversation, and is sent again with every later request, so a tool should not hand back
// more than the model needs. And the model needs to talk about what it has read, so each line
// comes back with its number. Both answers come from hax's read tool (src/tools/read.c),
// which this follows: lines numbered in `cat -n` style, an offset and a limit to read part of
// a file, and caps on how much one call returns.

using System.IO;               // File.ReadLines, which reads a file a line at a time
using System.Text;             // StringBuilder, for the text that goes back
using System.Text.Json.Nodes;  // JsonObject: the arguments


// READ TOOL
// Returns a file's lines in `cat -n` style, from hax's read tool (src/tools/read.c). The line
// numbers let the model point at a line, and offset and limit let it read a long file in
// pieces rather than fill the context with all of it. Like every tool, it gives a name, a
// description, a schema and a Run method [see Tool.cs].
//
public class ReadTool: Tool {
    const int MaxLines = 2000;   // the caps, as in hax
    const int MaxChars = 100000;

    public override string Name => "read";

    // What the model is told. It says the numbers and arrows are not part of the file, since
    // a model that took them for the file's text would get every edit and quote wrong.
    public override string Description =>
        "Read a file from disk and return its contents in `cat -n` style: each line is " +
        "prefixed with its 1-indexed line number, a → arrow, then the line's content. The " +
        "prefix is presentation only; it is NOT part of the file on disk. Optional 1-indexed " +
        "line `offset` and `limit` slice a range; without them, the whole file is returned " +
        "(at most 2000 lines).";

    // One argument the model must pass, the path, and two it may, which pick a range of lines.
    protected override string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "path":   {"type": "string", "description": "Path to the file."},
            "offset": {"type": "integer", "minimum": 1,
                       "description": "1-indexed first line to return. Default 1."},
            "limit":  {"type": "integer", "minimum": 1,
                       "description": "Maximum number of lines to return. Default: to EOF."}
          },
          "required": ["path"]
        }
        """;


    // RUN
    // Returns the lines of the file "args" path, numbered, from line "args" offset for at most
    // "args" limit lines, and never more than MaxLines lines or about MaxChars characters.
    // Throws if there is no path or the file cannot be read; Execute turns that into an error
    // for the model.
    //
    protected override string Run(JsonObject args) {
        // The model may leave out offset and limit, or pass numbers out of range. Neither is
        // an error: each falls back to the whole file, within the caps.
        string path = Required(args, "path");
        int offset = (int?)args["offset"] ?? 1;
        int limit = (int?)args["limit"] ?? MaxLines;
        if(offset < 1) offset = 1;
        if(limit < 1 || limit > MaxLines) limit = MaxLines;

        // A line at a time, so a large file is never read whole. Lines before the offset are
        // skipped. Reading stops at the limit, or once the text passes MaxChars, with a note
        // that tells the model there is more and how to read it.
        var text = new StringBuilder();
        int number = 0;
        int shown = 0;
        foreach(string line in File.ReadLines(path)) {
            number++;
            if(number < offset) continue;
            if(shown == limit || text.Length > MaxChars) {
                text.Append($"\n[stopped at line {number - 1}; the file has more, " +
                            "so pass offset/limit to read more]");
                break;
            }
            text.Append($"{number,6}→{line}\n");
            shown++;
        }

        // Nothing to show is still an answer the model can act on, never an empty string.
        if(number == 0) return "(empty file)";
        if(shown == 0) return $"(file has {number} lines; offset {offset} is past the end)";
        return text.ToString();
    }
}
