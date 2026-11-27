// SPDX-License-Identifier: MIT

using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// Finds files under a folder whose path, relative to that folder, matches a glob pattern.
public class GlobTool : Tool
{
    const int MaxFiles = 1000;

    public override string Name => "glob";

    public override string Description =>
        "Find files whose path matches a glob pattern, such as `**/*.cs` or " +
        "`src/*/Program.cs`. `*` matches within one folder or file name, `**/` matches any " +
        "number of folders, and `?` matches one character; case is ignored. The pattern is " +
        "matched against each file's path relative to `path`, so `*.cs` finds only the files " +
        "directly in it. Skips .git, bin, obj and node_modules. Returns at most 1000 paths.";

    protected override string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "pattern": {"type": "string", "description": "Glob pattern, such as **/*.cs."},
            "path":    {"type": "string",
                        "description": "Folder to search. Default: the working directory."}
          },
          "required": ["pattern"]
        }
        """;

    protected override string Run(JsonObject args)
    {
        Regex pattern = Files.GlobToRegex(Required(args, "pattern"));
        string path = (string)args["path"] ?? ".";

        var text = new StringBuilder();
        int found = 0;
        foreach(string file in Files.Under(path)) {
            string relative = Path.GetRelativePath(path, file).Replace('\\', '/');
            if(!pattern.IsMatch(relative)) {
                continue;
            }
            if(found == MaxFiles) {
                text.Append($"\n[stopped after {MaxFiles} files; narrow the pattern or path]");
                break;
            }
            text.Append(Files.Display(file)).Append('\n');
            found++;
        }
        return found == 0 ? "(no files match)" : text.ToString();
    }
}
