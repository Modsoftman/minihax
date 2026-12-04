// SPDX-License-Identifier: MIT
//
// minihax's own folder, ~/.minihax, which holds what belongs to the user rather than to one
// project, so it stays the same whichever folder minihax works in:
//
//   ~/.minihax/
//       mcp.json      the MCP servers to connect to (see McpConfig)
//       memories/     the memory, kept across conversations and projects (see Memories)
//       prefs.json    the window's preferences (see Prefs in minihax.GUI)
//
// Like codex's $CODEX_HOME, $MINIHAX_HOME puts it elsewhere; the tests use that, so they never
// touch the real one.

using System;
using System.IO;


// MINIHAX HOME
// Where ~/.minihax is, how to set it up, and how to show a path in it.
//
public static class MinihaxHome {
    // The folder's full path. Read each time, so a test can change $MINIHAX_HOME.
    public static string Folder =>
        Path.GetFullPath(Environment.GetEnvironmentVariable("MINIHAX_HOME") ??
                         Path.Combine(Environment.GetFolderPath(
                             Environment.SpecialFolder.UserProfile), ".minihax"));


    // ENSURE CREATED
    // Creates the folder if need be, and writes the default mcp.json, built into this library,
    // if there is no mcp.json. One that is there is left exactly as it is, so a server the
    // user took out stays out. Writing it is logged to "log", with the file as the detail.
    // Throws if the folder or the file cannot be written.
    //
    public static void EnsureCreated(Logger log) {
        Directory.CreateDirectory(Folder);
        string mcp = McpConfig.FilePath;
        if(File.Exists(mcp)) {
            return;
        }
        using(Stream source =
                  typeof(MinihaxHome).Assembly.GetManifestResourceStream("default-mcp.json"))
        using(FileStream target = File.Create(mcp)) {
            source.CopyTo(target);
        }
        log($"MCP: wrote the default {Display(mcp)}", File.ReadAllText(mcp));
    }


    // DISPLAY
    // Returns "path", if it is in the folder, as people see it, such as ~/.minihax/mcp.json,
    // with / between folders. Another path is returned as it is. Throws only if "path" is not
    // a valid path.
    //
    public static string Display(string path) {
        string relative = Path.GetRelativePath(Folder, path);
        if(relative == ".") {
            return "~/.minihax";
        }
        if(relative.StartsWith("..") || Path.IsPathRooted(relative)) {
            return path;
        }
        return "~/.minihax/" + relative.Replace('\\', '/');
    }
}
