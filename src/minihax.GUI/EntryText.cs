// SPDX-License-Identifier: MIT
//
// Lays out a log entry's detail for reading in the Selected entry box. The detail is often
// JSON, such as a request body or a server-sent event, whose strings hold whole prompts and
// files with their line breaks written as \n. Here those strings are shown as the text they
// hold: escapes become the characters they stand for, \n breaks the line, and long lines wrap
// between words to fit the box. The result is not always valid JSON, and is not meant to be:
// the log file and the agent keep the exact text. A value that fits on what is left of a line
// stays on it, so short objects, like most server-sent events, take one line each.
//
// Text that is not JSON is wrapped the same way, each wrapped line indented like the line it
// came from, or under the text of a list item. A word too long for a line is kept whole, and
// the sideways scroll bar reaches it.
//
// Prose that was wrapped by hand, as in a system prompt written in source code, a Markdown
// file or a comment like this one, is joined back into paragraphs first (Reflow), so that it
// wraps once, at the box's width, instead of at both widths. Code and other text keep their
// line breaks. Telling them apart is a guess; the log file keeps the exact text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;

static class EntryText
{
    // Narrower than this, wrapping would make most lines a word or two.
    const int MinColumns = 20;

    // Lays out text to fit lines of the given number of characters. JSON is found where a line
    // starts with { or [, after any indent or an SSE "data: ", and its value ends a line.
    public static string Format(string text, int columns)
    {
        columns = Math.Max(MinColumns, columns);
        string[] lines = text.ReplaceLineEndings("\n").Split('\n');
        // JSON is read from UTF-8 bytes, so each line's start is also kept as a byte offset.
        byte[] bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines));
        var lineBytes = new int[lines.Length + 1];
        for(int i = 0; i < lines.Length; i++) {
            lineBytes[i + 1] = lineBytes[i] + Encoding.UTF8.GetByteCount(lines[i]) + 1;
        }

        var output = new StringBuilder();
        var plain = new List<string>(); // lines that are not JSON, reflowed together
        for(int i = 0; i < lines.Length; i++) {
            string line = lines[i];
            string lead = line.Substring(0, line.Length - line.TrimStart().Length);
            if(line.Substring(lead.Length).StartsWith("data: ")) {
                lead += "data: ";
            }
            int last = ReadJson(bytes, lineBytes, lines, i, lead, out JsonNode node);
            if(last >= 0) {
                AppendText(output, plain, columns);
                output.Append(lead);
                Value(output, node, lead.Length - (lead.EndsWith("data: ") ? 6 : 0),
                      lead.Length, columns);
                output.Append('\n');
                i = last;
                continue;
            }
            plain.Add(line);
        }
        AppendText(output, plain, columns);
        return output.ToString().TrimEnd('\n');
    }

    static void AppendText(StringBuilder output, List<string> lines, int columns)
    {
        foreach(string line in Reflow(lines)) {
            AppendWrapped(output, line, "", columns);
        }
        lines.Clear();
    }

    // If a JSON object or array starts on line i after lead and ends at the end of a line,
    // reads it and returns that last line's index. Otherwise returns -1.
    static int ReadJson(byte[] bytes, int[] lineBytes, string[] lines, int i, string lead,
                        out JsonNode node)
    {
        node = null;
        string rest = lines[i].Substring(lead.Length);
        if(!rest.StartsWith("{") && !rest.StartsWith("[")) {
            return -1;
        }
        int start = lineBytes[i] + Encoding.UTF8.GetByteCount(lead);
        try {
            var reader = new Utf8JsonReader(bytes.AsSpan(start));
            reader.Read();
            reader.Skip(); // to the end of the object or array
            int end = start + (int)reader.BytesConsumed;
            int last = i;
            while(lineBytes[last + 1] <= end - 1) {
                last++;
            }
            int column = Encoding.UTF8.GetString(bytes, lineBytes[last], end - lineBytes[last])
                                 .Length;
            if(lines[last].Substring(column).Trim() != "") {
                return -1; // more follows the value on its last line
            }
            node = JsonNode.Parse(bytes.AsSpan(start, end - start));
            return last;
        } catch(Exception) {
            return -1; // not JSON after all, such as a { in source code
        }
    }

    // Appends a JSON value that starts at column, with nested lines indented from indent.
    static void Value(StringBuilder output, JsonNode node, int indent, int column, int columns)
    {
        string flat = Flat(node);
        if(flat != null && column + flat.Length <= columns) {
            output.Append(flat);
            return;
        }
        string pad = new string(' ', indent + 2);
        if(node is JsonObject obj && obj.Count > 0) {
            output.Append("{\n");
            int n = 0;
            foreach(KeyValuePair<string, JsonNode> member in obj) {
                string key = $"\"{Unescaped(member.Key)}\": ";
                output.Append(pad).Append(key);
                Value(output, member.Value, indent + 2, indent + 2 + key.Length, columns);
                output.Append(++n < obj.Count ? ",\n" : "\n");
            }
            output.Append(' ', indent).Append('}');
        } else if(node is JsonArray array && array.Count > 0) {
            output.Append("[\n");
            for(int i = 0; i < array.Count; i++) {
                output.Append(pad);
                Value(output, array[i], indent + 2, indent + 2, columns);
                output.Append(i < array.Count - 1 ? ",\n" : "\n");
            }
            output.Append(' ', indent).Append(']');
        } else if(node is JsonValue value && value.GetValueKind() == JsonValueKind.String) {
            // The string's own lines, each wrapped. The first goes on after the opening quote;
            // the rest start under the key, indented one more step. Blank lines at the end
            // would only push the closing quote down, so they go.
            List<string> paragraphs = Reflow(Unescaped(value.GetValue<string>()).Split('\n'));
            var text = new StringBuilder("\"");
            for(int i = 0; i < paragraphs.Count; i++) {
                AppendWrapped(text, paragraphs[i], pad, columns, i == 0 ? column + 1 : -1);
            }
            output.Append(text.ToString().TrimEnd('\n')).Append('"');
        } else {
            output.Append(flat ?? node.ToJsonString());
        }
    }

    // A value on one line, as JSON with its strings unescaped, or null if a string in it has
    // more than one line.
    static string Flat(JsonNode node)
    {
        if(node is JsonObject obj) {
            var members = new List<string>();
            foreach(KeyValuePair<string, JsonNode> member in obj) {
                string flat = Flat(member.Value);
                if(flat == null) {
                    return null;
                }
                members.Add($"\"{Unescaped(member.Key)}\": {flat}");
            }
            return "{" + string.Join(", ", members) + "}";
        }
        if(node is JsonArray array) {
            var items = array.Select(Flat).ToList();
            return items.Contains(null) ? null : "[" + string.Join(", ", items) + "]";
        }
        if(node is JsonValue value && value.GetValueKind() == JsonValueKind.String) {
            string text = Unescaped(value.GetValue<string>());
            return text.Contains('\n') ? null : $"\"{text}\"";
        }
        return node == null ? "null" : node.ToJsonString();
    }

    // A string as it reads: one kind of line break, tabs as spaces, and only other control
    // characters escaped, since they would not show.
    static string Unescaped(string text)
    {
        var output = new StringBuilder();
        foreach(char c in text.ReplaceLineEndings("\n")) {
            if(c == '\t') {
                output.Append("    ");
            } else if(c < ' ' && c != '\n') {
                output.Append($"\\u{(int)c:x4}");
            } else {
                output.Append(c);
            }
        }
        return output.ToString();
    }

    // Appends one line, wrapped between words to fit, and a line break after each piece.
    // The first piece starts a new line with pad, or, if column is given, goes on from there
    // on a line the caller has started. The pieces it wraps onto start with pad and the line's
    // own indent, so they line up under its first word.
    static void AppendWrapped(StringBuilder output, string line, string pad, int columns,
                              int column = -1)
    {
        if(line == "") {
            output.Append('\n'); // an empty line, without trailing spaces
            return;
        }
        string lead = line.Substring(0, line.Length - line.TrimStart(' ').Length);
        string more = pad + new string(' ', Hang(line).Length);
        if(more.Length > columns - MinColumns / 2) {
            more = more.Substring(0, columns - MinColumns / 2); // deep indents still leave room
        }
        if(column < 0) {
            output.Append(pad);
            column = pad.Length;
        }
        output.Append(lead);
        int at = column + lead.Length;
        bool first = true;
        foreach(string word in line.Substring(lead.Length).Split(' ')) {
            if(!first && at + 1 + word.Length > columns && at > more.Length) {
                output.Append('\n').Append(more);
                at = more.Length;
                first = true;
            }
            if(first && word == "" && at == more.Length) {
                continue; // a run of spaces where the line wrapped
            }
            if(!first) {
                output.Append(' ');
                at++;
            }
            output.Append(word);
            at += word.Length;
            first = false;
        }
        output.Append('\n');
    }

    // Joins lines of prose that were wrapped by hand back into one line each, and returns the
    // lines. Markdown already reads a single line break inside a paragraph as a space; here a
    // break is also kept unless it looks like a wrap: both lines are prose, the first is long,
    // and the next line's first word would have reached, or nearly, the widest line of its
    // paragraph, which is where whatever wrapped it would have broken the line.
    static List<string> Reflow(IList<string> lines)
    {
        // The widest line of each paragraph: a run of lines that are not blank, up to the next
        // block, such as a list item, so that a long heading does not make prose look short.
        var widest = new int[lines.Count];
        for(int start = 0; start < lines.Count; ) {
            int end = start + 1;
            while(end < lines.Count && Body(lines[end]).Trim() != "" &&
                  !StartsBlock(Body(lines[end])) && !IsHeading(Body(lines[end - 1]))) {
                end++;
            }
            int width = 0;
            for(int i = start; i < end; i++) {
                width = Math.Max(width, Body(lines[i]).TrimEnd().Length);
            }
            for(int i = start; i < end; i++) {
                widest[i] = width;
            }
            start = end;
        }

        var joined = new List<string>();
        bool fenced = false; // inside a Markdown ``` code block, which is never joined
        bool joinable = false; // whether the line before may have the next one joined to it
        for(int i = 0; i < lines.Count; i++) {
            string line = lines[i];
            if(Regex.IsMatch(Body(line), @"^\s*(```|~~~)")) {
                fenced = !fenced;
                joined.Add(line);
                joinable = false;
                continue;
            }
            if(joinable && IsWrap(lines[i - 1], line, joined[^1], widest[i - 1])) {
                joined[^1] = joined[^1].TrimEnd() + " " + Body(line).Trim();
            } else {
                joined.Add(line);
            }
            joinable = !fenced;
        }
        return joined;
    }

    // Whether next continues the paragraph that line ended, where line wrapped it at width.
    // start is that paragraph's first line, which sets the indent next must have.
    static bool IsWrap(string line, string next, string start, int width)
    {
        // A file read with line numbers is joined only from one line to the next, and a
        // comment only to a comment that starts the same way.
        Match prefix = PrefixPattern.Match(line);
        Match nextPrefix = PrefixPattern.Match(next);
        Group number = prefix.Groups[1];
        Group nextNumber = nextPrefix.Groups[1];
        if(number.Success != nextNumber.Success || (number.Success &&
           int.Parse(number.Value) + 1 != int.Parse(nextNumber.Value)) ||
           prefix.Groups[2].Value != nextPrefix.Groups[2].Value) {
            return false;
        }
        string body = Body(line);
        string nextBody = Body(next);
        string text = nextBody.TrimStart();
        if(body.EndsWith("  ") || body.EndsWith("\\")) {
            return false; // a line break Markdown keeps
        }
        if(StartsBlock(nextBody) || IsHeading(body)) {
            return false;
        }
        if(nextBody.Length - text.Length != Hang(start).Length - Prefix(start).Length) {
            return false; // a line indented differently, as in code or a nested list
        }
        body = body.TrimEnd();
        string firstWord = text.Split(' ')[0];
        // People wrap by eye, so a line counts as full if the next word comes near the edge.
        return body.Length >= 50 && body.Length + 1 + firstWord.Length > 0.85 * width &&
               IsProse(body) && IsProse(text) && Regex.IsMatch(text, @"^[\p{L}\p{N}`*_\[(""']") &&
               !Regex.IsMatch(body, @"[{};=(\[+]$");
    }

    // Whether a line starts a Markdown block of its own: a heading, quote, table row, HTML,
    // fence or list item.
    static bool StartsBlock(string body)
    {
        string text = body.TrimStart();
        return Regex.IsMatch(text, @"^(#|>|\||<|```|~~~)") || ListItem.IsMatch(text);
    }

    // A heading is one line, so nothing is joined to it.
    static bool IsHeading(string body)
    {
        return body.TrimStart().StartsWith("#");
    }

    // Prose is mostly letters and digits, unlike paths and tables, and has none of the marks
    // of code, which can be just as wordy: a call, an operator, a string followed by a comma
    // or bracket, a chain of names such as a.b.c, or a // comment after something else.
    // Markdown's `code spans` are left out first, since prose often mentions code.
    static bool IsProse(string text)
    {
        text = Regex.Replace(text, "`[^`]*`", "x");
        if(Code.IsMatch(text)) {
            return false;
        }
        int shown = text.Count(c => !char.IsWhiteSpace(c));
        return shown > 0 && text.Count(char.IsLetterOrDigit) >= 0.7 * shown;
    }

    // What comes before a line's text: the number the read tool puts before each line of a
    // file, as "    12→", then the indent and slashes of a // comment, as in this one.
    static readonly Regex PrefixPattern = new Regex(@"^(?: *(\d+)→)?(\s*//+ ?)?");
    static readonly Regex ListItem = new Regex(@"^([-*+]|\d+[.)])\s+");
    static readonly Regex Code = new Regex(
        @"\w\(|\)\(|\w<\w|=>|[=!<>]=|&&|\|\||\?\.|\?\?|\s[=<>*+]\s|\$""|""\s*[:,)]|\);|;\s*$|" +
        @"\w\.\w+\.\w|\s//");

    static string Prefix(string line)
    {
        return PrefixPattern.Match(line).Value;
    }

    // A line without its line number and comment slashes.
    static string Body(string line)
    {
        return line.Substring(Prefix(line).Length);
    }

    // Where the text of a line starts, after any line number, comment, indent and list
    // marker. The lines it wraps onto start there too.
    static string Hang(string line)
    {
        string body = Body(line);
        string text = body.TrimStart(' ');
        return Prefix(line) + body.Substring(0, body.Length - text.Length) +
               ListItem.Match(text).Value;
    }
}
