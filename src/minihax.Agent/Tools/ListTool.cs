// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

// Lists one folder's entries: folders first, then files.
public class ListTool : Tool
{
    const int MaxEntries = 1000;

    public override string Name => "list";

    public override string Description =>
        "List the entries of one folder, not its subfolders: folders first, each ending in /, " +
        "then files. Use glob to find files further down.";

    protected override string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "path": {"type": "string",
                     "description": "Folder to list. Default: the working directory."}
          }
        }
        """;

    protected override string Run(JsonObject args)
    {
        string path = (string)args["path"] ?? ".";
        List<string> entries = Directory.EnumerateDirectories(path, "*", Files.Enumeration)
            .Select(folder => Path.GetFileName(folder) + "/")
            .Order(StringComparer.OrdinalIgnoreCase)
            .Concat(Directory.EnumerateFiles(path, "*", Files.Enumeration)
                .Select(Path.GetFileName)
                .Order(StringComparer.OrdinalIgnoreCase))
            .ToList();
        if(entries.Count == 0) {
            return "(empty folder)";
        }
        string text = string.Join("\n", entries.Take(MaxEntries)) + "\n";
        if(entries.Count > MaxEntries) {
            text += $"\n[stopped after {MaxEntries} of {entries.Count} entries]";
        }
        return text;
    }
}
