// SPDX-License-Identifier: MIT

using System.IO;
using System.Linq;
using System.Text.Json.Nodes;


// STAT TOOL
// Describes a file or folder without reading it, one `name: value` per line. A file's line
// count tells the model whether read will need offset and limit.
//
public class StatTool: Tool {
    public override string Name => "stat";

    public override string Description =>
        "Describe a file or folder without reading it. For a file: its size in bytes, its " +
        "number of lines (or that it is binary) and when it was last modified. For a folder: " +
        "how many files and folders it holds directly, and when it was last modified.";

    protected override string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "path": {"type": "string", "description": "Path to the file or folder."}
          },
          "required": ["path"]
        }
        """;


    // RUN
    // Returns a description of "args" path: for a file its size, lines and when it changed,
    // for a folder how much it holds directly. A path that does not exist gets an error as
    // text. Throws if there is no path or the file cannot be read; Execute turns that into an
    // error for the model.
    //
    protected override string Run(JsonObject args) {
        string path = Required(args, "path");
        if(File.Exists(path)) {
            var file = new FileInfo(path);
            string lines = Files.IsBinary(path)
                ? "none, it is binary"
                : $"{File.ReadLines(path).Count():N0}";
            return $"path: {Files.Display(path)}\n" +
                   "type: file\n" +
                   $"size: {file.Length:N0} bytes\n" +
                   $"lines: {lines}\n" +
                   $"modified: {file.LastWriteTime:yyyy-MM-dd HH:mm:ss}\n";
        }
        if(Directory.Exists(path)) {
            var folder = new DirectoryInfo(path);
            return $"path: {Files.Display(path)}\n" +
                   "type: folder\n" +
                   $"files: {folder.EnumerateFiles("*", Files.Enumeration).Count():N0}\n" +
                   $"folders: {folder.EnumerateDirectories("*", Files.Enumeration).Count():N0}\n" +
                   $"modified: {folder.LastWriteTime:yyyy-MM-dd HH:mm:ss}\n";
        }
        return $"error: {path} does not exist";
    }
}
