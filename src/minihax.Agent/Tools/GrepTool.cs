// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;


// GREP TOOL
// Finds the lines that match a regular expression, in one file or in every file under a
// folder. It is how the model finds where something is used without reading every file.
//
public class GrepTool: Tool {
    const int MaxMatches = 200;
    const int MaxLineChars = 300; // longer lines, such as minified code, are shortened

    public override string Name => "grep";

    public override string Description =>
        "Search file contents for a .NET regular expression and return each matching line as " +
        "`path:line:text`. Start the pattern with (?i) to ignore case. `path` is a file, or a " +
        "folder searched with its subfolders except .git, bin, obj and node_modules. Binary " +
        "files are skipped. Returns at most 200 lines, and shortens long ones.";

    protected override string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "pattern": {"type": "string", "description": "Regular expression to search for."},
            "path":    {"type": "string",
                        "description": "File or folder to search. Default: the working directory."},
            "glob":    {"type": "string",
                        "description": "Only search files whose name matches this, such as *.cs."}
          },
          "required": ["pattern"]
        }
        """;


    // RUN
    // Searches "args" path, a file or a folder, for lines that match "args" pattern, in the
    // files whose name matches "args" glob if one is given. Returns each match as
    // path:line:text, at most MaxMatches of them. Throws if the pattern is missing or not a
    // regular expression, a match takes too long, or a file cannot be read; Execute turns
    // that into an error for the model.
    //
    protected override string Run(JsonObject args) {
        // A badly written pattern can take practically forever on some lines. The loop cannot
        // cancel a tool, so each match gets a time limit instead.
        var pattern = new Regex(Required(args, "pattern"), RegexOptions.None,
                                TimeSpan.FromSeconds(2));
        string path = (string)args["path"] ?? ".";
        string glob = (string)args["glob"];
        Regex nameFilter = glob is null ? null : Files.GlobToRegex(glob);

        IEnumerable<string> files;
        if(File.Exists(path)) {
            files = new[] { path };
        } else if(Directory.Exists(path)) {
            files = Files.Under(path).Where(file =>
                nameFilter is null || nameFilter.IsMatch(Path.GetFileName(file)));
        } else {
            return $"error: {path} does not exist";
        }

        var text = new StringBuilder();
        int found = 0;
        foreach(string file in files) {
            if(Files.IsBinary(file)) {
                continue;
            }
            int number = 0;
            foreach(string line in File.ReadLines(file)) {
                number++;
                if(!pattern.IsMatch(line)) {
                    continue;
                }
                if(found == MaxMatches) {
                    text.Append($"\n[stopped after {MaxMatches} matches; " +
                                "narrow the pattern, path or glob]");
                    return text.ToString();
                }
                string shown = line.Length > MaxLineChars
                    ? line.Substring(0, MaxLineChars) + "..."
                    : line;
                text.Append($"{Files.Display(file)}:{number}:{shown}\n");
                found++;
            }
        }
        return found == 0 ? "(no matches)" : text.ToString();
    }
}
