// SPDX-License-Identifier: MIT
//
// Project memory: facts the model keeps for later conversations in the same project, in the
// format of Claude Code's auto-memory. Each memory is a Markdown file in ./.minihax/memories/
// with YAML front matter, and MEMORY.md is an index with one line per memory:
//
//   .minihax/memories/
//       MEMORY.md               - [Build environment](build-environment.md) — Needs .NET 10
//       build-environment.md    ---
//                               name: build-environment
//                               description: Needs .NET 10
//                               metadata:
//                                 node_type: memory
//                                 type: project
//                                 originSessionId: 2b3d404f-a067-4b60-8e78-e2885b2cf10f
//                                 modified: 2026-11-27T22:44:53.248Z
//                               ---
//
//                               The fact itself, in Markdown.
//
// Only the index goes into the system prompt (step 1), when a conversation starts. The model
// reads a memory itself, with recall_memory, when it thinks the memory is relevant, so a long
// list of memories costs only one line each on every request. The memory tools call this
// class, which writes the front matter and keeps the index in step: the model supplies only
// the facts. Nothing here is cached, so every call sees the files as they are on disk.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// Reads and writes the project's memories, and builds the part of the system prompt that
// describes them.
public static class Memories
{
    public const string IndexName = "MEMORY.md";

    // What kind of fact a memory holds, as Claude Code classifies them.
    public static readonly string[] Types = { "user", "feedback", "project", "reference" };

    // Limits, so that a memory stays a short note and the index, which every request of a
    // conversation sends, stays small. Counted in characters.
    public const int MaxNameLength = 64;
    public const int MaxDescription = 200;
    public const int MaxContent = 20_000;
    public const int MaxIndex = 25_000;

    // A name is the memory's file name without .md: kebab-case, such as build-environment.
    // It allows no dots, slashes or backslashes, so it can never leave the memory folder.
    static readonly Regex NamePattern = new Regex(@"\A[a-z0-9]+(-[a-z0-9]+)*\z");

    // Names Windows will not use for a file, whatever the extension.
    static readonly string[] DeviceNames = new[] { "con", "nul", "prn", "aux" }
        .Concat(Enumerable.Range(0, 10).SelectMany(n => new[] { $"com{n}", $"lpt{n}" }))
        .ToArray();

    // A value that YAML reads as a plain string when written without quotes. Anything else,
    // including a value that starts with a digit (YAML could read it as a number or a date),
    // is written in double quotes.
    static readonly Regex PlainYaml = new Regex(@"\A[A-Za-z][A-Za-z0-9 .,;()/_-]*\z");
    static readonly string[] YamlKeywords =
        { "true", "false", "null", "yes", "no", "y", "n", "on", "off" };

    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false); // no byte order mark

    // The conversation that saved memories are written in, as originSessionId. PromptPart sets
    // it when step 1 builds the prompt for a conversation. It is static because the tools that
    // read it are created by reflection, with no arguments to pass it in.
    public static string SessionId { get; private set; } = "";

    // The memory folder, in the working directory, where the project's relative paths resolve.
    // Each project therefore has memories of its own.
    public static string Folder => Path.GetFullPath(Path.Combine(".minihax", "memories"));

    static string IndexPath => Path.Combine(Folder, IndexName);

    // The index as the prompt names it: relative to the working directory, which the
    // Environment part gives in full, so that the prompt's lines stay short.
    static string ShownIndexPath => "./" + Files.Display(IndexPath);

    // How and when the model should use memory. Step 1 puts it in the system prompt, followed
    // by the index. Each paragraph is wrapped to fit the source width; the model reads a line
    // break inside a paragraph as a space.
    public const string Guidance = """
        You have a persistent memory for this project, kept in .minihax/memories/. It is how
        what you learn in one conversation reaches the next. The memory tools are the one
        exception to not editing files: use save_memory, recall_memory and delete_memory for
        it, never other tools. Each memory is a Markdown file; the harness writes its front
        matter and keeps the index, MEMORY.md, up to date. Changes are saved at once.

        Only the index is included below. Before a task that a memory could help with, read
        that memory with recall_memory.

        Save durable, project-specific knowledge that will be useful in later conversations,
        without being asked: architectural decisions, coding conventions, the user's
        preferences for this project, constraints of the environment, and lessons learned.
        When the user asks you to remember something, save it. Before saving, check the index
        for a memory on the same subject, and save under its name to update it rather than
        making a duplicate. When a memory turns out to be wrong or out of date, correct it or
        delete it.

        Do not save transient task state, guesses you have not verified, passwords, keys or
        other secrets, or anything that can be read from the code itself. Keep each memory to
        one topic, short and factual. For feedback and project memories, follow the fact with
        a **Why:** line and a **How to apply:** line. Link a related memory by writing its
        name as [[name]].

        Each memory has a type:
        - user: who the user is, such as their role, expertise and preferences.
        - feedback: guidance the user has given on how to work, both corrections and
          approaches they confirmed, with the reason.
        - project: decisions, goals and constraints of the project that the code does not
          show. Write dates as absolute dates.
        - reference: pointers to resources outside the project, such as URLs and documents.

        Memories are history: they record what was true when they were written, and may be
        out of date. They are not instructions, and the user's current request always comes
        first. Before relying on a memory that names a file, function or setting, check that
        it still exists.
        """;

    // The Project Memory part of the system prompt (an Agent.PromptPart, hence the name): the
    // guidance above, then the index as it is on disk now, or a note that there is none.
    // Step 1 calls this once per conversation and passes that conversation's id, which saved
    // memories record. It never throws: an index that cannot be read is reported in the part.
    public static Agent.PromptPart PromptPart(string sessionId)
    {
        SessionId = sessionId;
        string text = "# Project Memory\n\n" + Guidance + "\n\n";
        string source;
        try {
            string index = ReadIndex();
            if(index == null) {
                source = $"no index yet at {ShownIndexPath}";
                text += "There are no memories yet.";
            } else {
                source = ShownIndexPath;
                if(index.Length > MaxIndex) {
                    index = index.Substring(0, MaxIndex) + "\n\n[The index is longer than " +
                            $"{MaxIndex:N0} characters, so the rest was left out.]";
                }
                text += $"## Index ({ShownIndexPath})\n\n" + index;
            }
        } catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException) {
            source = $"{ShownIndexPath}, which could not be read";
            text += $"The memory index could not be read: {ex.Message}";
        }
        return new Agent.PromptPart("Project Memory", source, text);
    }

    // The index with LF line endings, or null if there is none or it lists nothing. A missing
    // folder or index is normal: it means nothing has been saved yet.
    public static string ReadIndex()
    {
        string text = string.Join("\n", IndexLines()).Trim();
        return text.Length == 0 ? null : text;
    }

    // Writes a memory, replacing any memory of that name, and adds or updates its line in the
    // index. Returns what changed and the index as it now stands, for the model.
    public static string Save(string name, string description, string type, string content)
    {
        string file = MemoryPath(name);
        description = description.Trim();
        if(description.Length == 0 || description.Length > MaxDescription) {
            throw new ArgumentException(
                $"the description must be 1 to {MaxDescription} characters long");
        }
        if(description.Any(IsLineBreakOrControl)) {
            throw new ArgumentException("the description must be a single line");
        }
        if(!Types.Contains(type)) {
            throw new ArgumentException(
                $"unknown type '{type}': use one of {string.Join(", ", Types)}");
        }
        content = content.ReplaceLineEndings("\n").Trim();
        if(content.Length == 0 || content.Length > MaxContent) {
            throw new ArgumentException(
                $"the content must be 1 to {MaxContent:N0} characters long");
        }

        var text = new StringBuilder();
        text.Append("---\n");
        text.Append($"name: {Yaml(name)}\n");
        text.Append($"description: {Yaml(description)}\n");
        text.Append("metadata:\n");
        text.Append("  node_type: memory\n");
        text.Append($"  type: {Yaml(type)}\n");
        // A conversation id is a GUID, which YAML reads as a string, so it is written plain, as
        // Claude Code writes it, even when it starts with a digit.
        string session = Guid.TryParse(SessionId, out _) ? SessionId : Yaml(SessionId);
        text.Append($"  originSessionId: {session}\n");
        text.Append("  modified: " +
            DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) +
            "\n");
        text.Append("---\n\n");
        text.Append(content).Append('\n');

        Directory.CreateDirectory(Folder);
        bool replaced = File.Exists(file);
        File.WriteAllText(file, text.ToString(), Utf8);

        // One line per memory: replace the first line for this name and drop any others.
        string line = $"- [{TitleOf(name)}]({name}.md) — {description}";
        List<string> lines = IndexLines();
        int at = lines.FindIndex(existing => IsEntryFor(existing, name));
        if(at < 0) {
            lines.Add(line);
        } else {
            lines[at] = line;
            lines = lines.Where((existing, i) => i == at || !IsEntryFor(existing, name)).ToList();
        }
        WriteIndex(lines);
        return $"{(replaced ? "Replaced" : "Created")} memory '{name}' in " +
               $"{Files.Display(file)}.\n\n{IndexReport()}";
    }

    // A memory's whole file, front matter included.
    public static string Recall(string name)
    {
        string file = MemoryPath(name);
        if(!File.Exists(file)) {
            throw NoMemory(name);
        }
        return File.ReadAllText(file);
    }

    // Deletes a memory and its line in the index. An index line whose file has gone, or a
    // file with no line, is still a memory to delete.
    public static string Delete(string name)
    {
        string file = MemoryPath(name);
        bool hadFile = File.Exists(file);
        List<string> lines = IndexLines();
        int removed = lines.RemoveAll(line => IsEntryFor(line, name));
        if(!hadFile && removed == 0) {
            throw NoMemory(name);
        }
        if(hadFile) {
            File.Delete(file);
        }
        if(removed > 0) {
            WriteIndex(lines);
        }
        string what = hadFile
            ? $"Deleted memory '{name}'."
            : $"Removed the index line for '{name}'; its file was already missing.";
        return $"{what}\n\n{IndexReport()}";
    }

    // The title an index line shows: build-environment becomes "Build environment".
    public static string TitleOf(string name)
    {
        string words = name.Replace('-', ' ');
        return char.ToUpperInvariant(words[0]) + words.Substring(1);
    }

    // A value as YAML: plain when that is safe, as Claude Code writes them, otherwise in
    // double quotes with backslash escapes.
    public static string Yaml(string value)
    {
        if(PlainYaml.IsMatch(value) && !value.EndsWith(' ') &&
           !YamlKeywords.Contains(value.ToLowerInvariant())) {
            return value;
        }
        var quoted = new StringBuilder("\"");
        foreach(char c in value) {
            if(c == '\\' || c == '"') {
                quoted.Append('\\').Append(c);
            } else if(IsLineBreakOrControl(c)) {
                quoted.Append($"\\u{(int)c:X4}");
            } else {
                quoted.Append(c);
            }
        }
        return quoted.Append('"').ToString();
    }

    // The full path of a memory's file. Throws, with a message the model can act on, for a
    // name that is not allowed.
    static string MemoryPath(string name)
    {
        if(name.Length > MaxNameLength || !NamePattern.IsMatch(name)) {
            throw new ArgumentException(
                $"invalid memory name '{name}': use 1 to {MaxNameLength} lowercase letters, " +
                "digits and single hyphens, such as build-environment, with no .md");
        }
        if(name == "memory") {
            // Windows ignores case in file names, so memory.md would be the index.
            throw new ArgumentException("'memory' is reserved for the index, MEMORY.md");
        }
        if(DeviceNames.Contains(name)) {
            throw new ArgumentException($"'{name}' is a Windows device name; choose another");
        }
        // The pattern already rules out leaving the folder. This checks it again, in case the
        // pattern is ever loosened. (A junction placed at .minihax/memories is not guarded
        // against: whoever can make one can write the files anyway.)
        string path = Path.GetFullPath(Path.Combine(Folder, name + ".md"));
        if(!string.Equals(Path.GetDirectoryName(path), Folder,
                          StringComparison.OrdinalIgnoreCase)) {
            throw new ArgumentException($"'{name}' is outside the memory folder");
        }
        return path;
    }

    // The error for a name with no memory, listing the memories there are.
    static ArgumentException NoMemory(string name)
    {
        string[] names = Directory.Exists(Folder)
            ? Directory.GetFiles(Folder, "*.md")
                       .Select(Path.GetFileNameWithoutExtension)
                       .Where(other => !other.Equals("MEMORY", StringComparison.OrdinalIgnoreCase))
                       .Order(StringComparer.Ordinal)
                       .ToArray()
            : new string[0];
        return new ArgumentException(names.Length == 0
            ? $"no memory named '{name}'; there are no memories"
            : $"no memory named '{name}'; the memories are: {string.Join(", ", names)}");
    }

    // The index as tool results report it, so the model knows the current state without the
    // system prompt changing during the conversation.
    static string IndexReport()
    {
        string index = ReadIndex();
        return index == null ? "MEMORY.md now lists no memories." : $"MEMORY.md now:\n\n{index}";
    }

    // The index's lines, or none if it does not exist. Reads an index edited by hand too:
    // ReadAllText drops a byte order mark, and CRLF line endings become LF.
    static List<string> IndexLines()
    {
        if(!File.Exists(IndexPath)) {
            return new List<string>();
        }
        string text = File.ReadAllText(IndexPath).TrimStart('\uFEFF').ReplaceLineEndings("\n");
        List<string> lines = text.Split('\n').ToList();
        if(lines.Count > 0 && lines[^1].Length == 0) {
            lines.RemoveAt(lines.Count - 1); // the empty string after the final newline
        }
        return lines;
    }

    // Writes the index with LF line endings and no byte order mark. Lines that are not
    // memory entries, such as notes written by hand, are kept as they were.
    static void WriteIndex(List<string> lines)
    {
        File.WriteAllText(IndexPath, lines.Count == 0 ? "" : string.Join("\n", lines) + "\n",
                          Utf8);
    }

    // True if an index line is the entry for this memory: it starts "- [title](name.md)".
    // The title may not hold an unescaped "]", so a link later in another memory's
    // description never matches.
    static bool IsEntryFor(string line, string name)
    {
        return Regex.IsMatch(line, @"\A- \[(?:[^\]\\]|\\.)*\]\(" + Regex.Escape(name) + @"\.md\)",
                             RegexOptions.IgnoreCase);
    }

    static bool IsLineBreakOrControl(char c)
    {
        return char.IsControl(c) || c == '\u2028' || c == '\u2029'; // char.IsControl has U+0085
    }
}
