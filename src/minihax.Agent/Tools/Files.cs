// SPDX-License-Identifier: MIT
//
// What the file tools share: walking a folder tree, matching glob patterns, spotting binary
// files and showing paths the same way.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;


// FILES
// Helpers for the tools that look at files.
//
public static class Files {
    // Folders that Under() does not walk into: version control data and build output. They
    // are large and almost never what the model is looking for. The list tool still shows
    // them, and a path that points inside one is searched as usual.
    public static readonly string[] SkippedFolders = { ".git", "bin", "obj", "node_modules" };

    // How the tools enumerate a folder: skip what cannot be opened instead of failing, and
    // include hidden entries, because on Windows a dot-folder such as .github can be hidden.
    public static readonly EnumerationOptions Enumeration = new EnumerationOptions {
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
    };


    // UNDER
    // Returns every file under "folder", depth first: the folder's own files in name order,
    // then each subfolder in name order, leaving out SkippedFolders. It yields as it goes, so
    // a caller can stop early. Throws, as the caller reads it, if "folder" does not exist.
    //
    public static IEnumerable<string> Under(string folder) {
        foreach(string file in Directory.EnumerateFiles(folder, "*", Enumeration)
                                        .Order(StringComparer.OrdinalIgnoreCase)) {
            yield return file;
        }
        foreach(string subfolder in Directory.EnumerateDirectories(folder, "*", Enumeration)
                                             .Order(StringComparer.OrdinalIgnoreCase)) {
            if(SkippedFolders.Contains(Path.GetFileName(subfolder))) {
                continue;
            }
            foreach(string file in Under(subfolder)) {
                yield return file;
            }
        }
    }


    // GLOB TO REGEX
    // Returns "glob", a glob pattern, as a regular expression that must match a whole path,
    // with / between folders. "**/" may match no folders at all, so **/*.cs also finds a .cs
    // file at the top. Every other character matches only itself, so this does not throw.
    //
    public static Regex GlobToRegex(string glob) {
        glob = glob.Replace('\\', '/');
        var regex = new StringBuilder("^");
        for(int i = 0; i < glob.Length; i++) {
            if(glob[i] == '*' && i + 1 < glob.Length && glob[i + 1] == '*') {
                i++;
                if(i + 1 < glob.Length && glob[i + 1] == '/') {
                    i++;
                    regex.Append("(.*/)?");
                } else {
                    regex.Append(".*");
                }
            } else if(glob[i] == '*') {
                regex.Append("[^/]*");
            } else if(glob[i] == '?') {
                regex.Append("[^/]");
            } else {
                regex.Append(Regex.Escape(glob[i].ToString()));
            }
        }
        regex.Append('$');
        // Windows file names ignore case, so the pattern does too.
        return new Regex(regex.ToString(), RegexOptions.IgnoreCase);
    }


    // IS BINARY
    // Returns true if "file" is treated as binary: its first 8 KB hold a zero byte, which text
    // almost never does. Its "lines" would only be noise to the model. Throws if the file
    // cannot be opened.
    //
    public static bool IsBinary(string file) {
        var buffer = new byte[8192];
        using FileStream stream = File.OpenRead(file);
        int count = stream.Read(buffer, 0, buffer.Length);
        return Array.IndexOf(buffer, (byte)0, 0, count) >= 0;
    }


    // DISPLAY
    // Returns "path" as tool results show it: relative to the working directory, where the
    // model's own relative paths resolve, with / between folders. A path outside it is shown
    // in full. Throws only if "path" is not a valid path.
    //
    public static string Display(string path) {
        string relative = Path.GetRelativePath(Environment.CurrentDirectory, path);
        if(relative.StartsWith("..")) {
            relative = Path.GetFullPath(path);
        }
        return relative.Replace('\\', '/');
    }
}
