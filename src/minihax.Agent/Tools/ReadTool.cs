// SPDX-License-Identifier: MIT

using System.IO;
using System.Text;
using System.Text.Json.Nodes;

// Returns a file's lines in `cat -n` style, from hax's read tool (src/tools/read.c).
public class ReadTool : Tool
{
    const int MaxLines = 2000;   // the caps, as in hax
    const int MaxChars = 100000;

    public override string Name => "read";

    public override string Description =>
        "Read a file from disk and return its contents in `cat -n` style: each line is " +
        "prefixed with its 1-indexed line number, a → arrow, then the line's content. The " +
        "prefix is presentation only; it is NOT part of the file on disk. Optional 1-indexed " +
        "line `offset` and `limit` slice a range; without them, the whole file is returned " +
        "(at most 2000 lines).";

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

    protected override string Run(JsonObject args)
    {
        string path = Required(args, "path");
        int offset = (int?)args["offset"] ?? 1;
        int limit = (int?)args["limit"] ?? MaxLines;
        if(offset < 1) {
            offset = 1;
        }
        if(limit < 1 || limit > MaxLines) {
            limit = MaxLines;
        }

        var text = new StringBuilder();
        int number = 0;
        int shown = 0;
        foreach(string line in File.ReadLines(path)) {
            number++;
            if(number < offset) {
                continue;
            }
            if(shown == limit || text.Length > MaxChars) {
                text.Append($"\n[stopped at line {number - 1}; the file has more, " +
                            "so pass offset/limit to read more]");
                break;
            }
            text.Append($"{number,6}→{line}\n");
            shown++;
        }
        if(number == 0) {
            return "(empty file)";
        }
        if(shown == 0) {
            return $"(file has {number} lines; offset {offset} is past the end)";
        }
        return text.ToString();
    }
}
