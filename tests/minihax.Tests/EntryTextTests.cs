// SPDX-License-Identifier: MIT
//
// Tests for how the Selected entry box lays out a log entry's detail (EntryText.cs in the
// window): JSON strings shown as the text they hold, values kept on one line when they fit,
// and everything wrapped between words to the box's width.

using System.Linq;
using Xunit;

public class EntryTextTests
{
    [Fact]
    public void StringsShowTheirLineBreaksAndQuotes()
    {
        string json = """{ "text": "line one\nsays \"hi\"\n\nline three" }""";
        Assert.Equal("""
            {
              "text": "line one
                says "hi"

                line three"
            }
            """.ReplaceLineEndings("\n"), EntryText.Format(json, 80));
    }

    [Fact]
    public void ValuesThatFitStayOnOneLine()
    {
        string json = """
            {
              "type": "message",
              "content": [ { "type": "input_text", "text": "Hello" } ]
            }
            """;
        string flat = """{"type": "message", "content": """ +
                      """[{"type": "input_text", "text": "Hello"}]}""";
        Assert.Equal(flat, EntryText.Format(json, 80));
        Assert.Equal("""
            {
              "type": "message",
              "content": [{"type": "input_text", "text": "Hello"}]
            }
            """.ReplaceLineEndings("\n"), EntryText.Format(json, 60));
    }

    [Fact]
    public void LongStringsWrapBetweenWordsUnderTheirKey()
    {
        string json = """{ "instructions": "You are minihax, a small coding agent." }""";
        Assert.Equal("""
            {
              "instructions": "You are minihax,
                a small coding agent."
            }
            """.ReplaceLineEndings("\n"), EntryText.Format(json, 36));
    }

    [Fact]
    public void ServerSentEventsAreLaidOutAfterData()
    {
        string stream = "event: response.output_text.delta\n" +
                        "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hi\\n\"}\n";
        Assert.Equal("""
            event: response.output_text.delta
            data: {
              "type": "response.output_text.delta",
              "delta": "Hi"
            }
            """.ReplaceLineEndings("\n"), EntryText.Format(stream, 80));
        string done = "data: {\"type\":\"response.completed\"}";
        Assert.Equal("data: {\"type\": \"response.completed\"}", EntryText.Format(done, 80));
    }

    [Fact]
    public void PlainTextWrapsAndKeepsItsIndent()
    {
        string text = "Context item [0], as minihax keeps it.\n    {\n    if(x) { y(); }";
        string[] lines = EntryText.Format(text, 24).Split('\n');
        Assert.Equal(new[] {
            "Context item [0], as",
            "minihax keeps it.",
            "    {",
            "    if(x) { y(); }",
        }, lines);
        Assert.All(lines, line => Assert.True(line.Length <= 24));
    }

    [Fact]
    public void AWordTooLongForALineIsKeptWhole()
    {
        string word = new string('x', 50);
        Assert.Equal($"short\n{word}\nend", EntryText.Format($"short {word} end", 30));
    }

    // Wrapped at 60 by hand, as a prompt in source code might be.
    const string Wrapped = """
        Use tools to find files and to find where something is, rather
        than reading file after file. Call several tools in one
        response when they are independent.

        Be concise.
        """;

    [Fact]
    public void ProseWrappedByHandIsJoinedIntoParagraphs()
    {
        Assert.Equal("Use tools to find files and to find where something is, rather than " +
                     "reading file after file. Call several tools in one response when they " +
                     "are independent.\n\nBe concise.", EntryText.Format(Wrapped, 200));
        // In a JSON string too, and then it wraps once, at the box's width.
        string json = new System.Text.Json.Nodes.JsonObject { ["text"] = Wrapped }.ToJsonString();
        Assert.Equal("""
            {
              "text": "Use tools to find files and to find where
                something is, rather than reading file after file. Call
                several tools in one response when they are independent.

                Be concise."
            }
            """.ReplaceLineEndings("\n"), EntryText.Format(json, 60));
    }

    [Fact]
    public void CodeAndShortLinesKeepTheirBreaks()
    {
        string code = """
            static string Body(string line) // the line without its number at the start
            {
                return line.Substring(Prefix(line).Length) + "and some more words to wrap";
            }
                selectModelItem, effortItem, summaryItem, new ToolStripSeparator(), refreshItem,
                viewPricesItem, aboutItem, helpItem, contextItem, usageItem, timelineItem,
                (TokenCategory.CachedInput, "Cached input", "cached"), and some more words
                more, words, here, to, wrap, the, line, if, they, were, prose, or, a, list
            Roses are red,
            violets are blue.
            """.ReplaceLineEndings("\n");
        Assert.Equal(code, EntryText.Format(code, 200));
    }

    [Fact]
    public void MarkdownBlocksKeepTheirBreaksAndListItemsHang()
    {
        string markdown = """
            # A heading that is long enough to be taken for a line of prose
            - A list item that was wrapped by hand when it was written,
              so its second line is indented under its text.
            - The next item.
            ```
            A line in a fence, which is long enough to be wrapped prose
            but is kept as it is.
            ```
            """;
        Assert.Equal("""
            # A heading that is long enough to be taken for a line of prose
            - A list item that was wrapped by hand when it was written, so its
              second line is indented under its text.
            - The next item.
            ```
            A line in a fence, which is long enough to be wrapped prose
            but is kept as it is.
            ```
            """.ReplaceLineEndings("\n"), EntryText.Format(markdown, 70));
    }

    [Fact]
    public void AFileReadWithLineNumbersKeepsTheFirstNumber()
    {
        string read = "     1→Use tools to find files and to find where something is, rather\n" +
                      "     2→than reading file after file.\n" +
                      "     3→\n" +
                      "     4→Be concise.";
        Assert.Equal("     1→Use tools to find files and to find where\n" +
                     "       something is, rather than reading file\n" +
                     "       after file.\n" +
                     "     3→\n" +
                     "     4→Be concise.", EntryText.Format(read, 50));
    }

    [Fact]
    public void CommentsAreJoinedUnderTheirSlashes()
    {
        string read = "    10→    // Ctrl+wheel over the log or the Selected entry box makes its " +
                      "text\n" +
                      "    11→    // bigger or smaller, a point a notch.\n" +
                      "    12→    void OnLogWheel(object sender, MouseEventArgs e)";
        Assert.Equal("    10→    // Ctrl+wheel over the log or the Selected entry\n" +
                     "              box makes its text bigger or smaller, a point\n" +
                     "              a notch.\n" +
                     "    12→    void OnLogWheel(object sender, MouseEventArgs e)",
                     EntryText.Format(read, 60));
    }
}
