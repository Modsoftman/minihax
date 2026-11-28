// SPDX-License-Identifier: MIT
//
// Tests for project memory (Memories.cs and the three memory tools). The tools are driven
// through the real loop, as the model would call them, in a temporary project folder; the
// tests then look at the files on disk and at the system prompt later requests send.

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

public class MemoryTests
{
    // Runs one tool call through the loop, as the model would make it, and returns the
    // result the model read back.
    static string Call(TestSetup t, Agent agent, string tool, JsonObject args)
    {
        t.Server.Reply(Sse.ToolCall("call_m", tool, args.ToJsonString()))
                .Reply(Sse.Message("ok"));
        agent.Ask("Go");
        return (string)t.Server.Requests[^1].Body["input"].AsArray()
            .Last(item => (string)item["type"] == "function_call_output")["output"];
    }

    static string Save(TestSetup t, Agent agent, string name, string description,
                       string content = "The fact.", string type = "project")
    {
        return Call(t, agent, "save_memory", new JsonObject {
            ["name"] = name, ["description"] = description, ["type"] = type,
            ["content"] = content,
        });
    }

    static string Folder(TestSetup t) => Path.Combine(t.Folder, ".minihax", "memories");
    static string IndexPath(TestSetup t) => Path.Combine(Folder(t), "MEMORY.md");

    static string MemoryPart(Agent agent) =>
        agent.InstructionParts.Single(part => part.Name == "Project Memory").Text;

    // The modified time changes with every save, so tests compare the rest of the file.
    static string WithoutTime(string file) =>
        Regex.Replace(file, @"(?m)^  modified: .*$", "  modified: <time>");

    // A project with no memories starts as usual. The prompt says there are none, and nothing
    // is created until something is saved.
    [Fact]
    public void NoMemories_IsNormal_AndCreatesNothing()
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        t.Server.Reply(Sse.Message("Hi."));

        Agent agent = t.CreateAgent();
        agent.Ask("Hi");

        Assert.Contains("# Project Memory", MemoryPart(agent));
        Assert.EndsWith("There are no memories yet.", MemoryPart(agent));
        Assert.StartsWith("no index yet", agent.InstructionParts[^1].Source);
        Assert.False(Directory.Exists(Path.Combine(t.Folder, ".minihax")));
    }

    // A save writes the memory in Claude Code's format, with front matter the harness made,
    // and its line in the index. This is one of the Claude Code sample memories, saved again.
    [Fact]
    public void Save_WritesTheFileAndIndexLine_InClaudeCodesFormat()
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        Agent agent = t.CreateAgent();
        const string content =
            "Don't run `dotnet test` for a change that only touches `.md` files.\r\n" +
            "\r\n" +
            "**Why:** the user said so directly.\r\n";

        string result = Save(t, agent, "no-tests-for-docs-changes",
                             "Don't run dotnet test when a change only touches Markdown/docs",
                             content, "feedback");

        string session = (string)t.Server.Requests[0].Body["prompt_cache_key"];
        string file = File.ReadAllText(Path.Combine(Folder(t), "no-tests-for-docs-changes.md"));
        Assert.Equal(
            "---\n" +
            "name: no-tests-for-docs-changes\n" +
            "description: \"Don't run dotnet test when a change only touches Markdown/docs\"\n" +
            "metadata:\n" +
            "  node_type: memory\n" +
            "  type: feedback\n" +
            $"  originSessionId: {session}\n" +
            "  modified: <time>\n" +
            "---\n" +
            "\n" +
            "Don't run `dotnet test` for a change that only touches `.md` files.\n" +
            "\n" +
            "**Why:** the user said so directly.\n",
            WithoutTime(file));
        Assert.Matches(@"(?m)^  modified: \d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$", file);
        Assert.Equal(
            "- [No tests for docs changes](no-tests-for-docs-changes.md) — Don't run dotnet " +
            "test when a change only touches Markdown/docs\n",
            File.ReadAllText(IndexPath(t)));
        Assert.StartsWith("Created memory 'no-tests-for-docs-changes' in " +
                          ".minihax/memories/no-tests-for-docs-changes.md.", result);
        Assert.Contains("MEMORY.md now:\n\n- [No tests for docs changes]", result);
        // Written as UTF-8 with no byte order mark, like the samples.
        Assert.NotEqual(0xEF, File.ReadAllBytes(IndexPath(t))[0]);
    }

    // YAML values are plain when that is safe, as in the samples, and double-quoted with
    // escapes otherwise, including values YAML would read as booleans, nulls or numbers.
    [Theory]
    [InlineData("Do not rerun the test suite repeatedly to chase a failure; the user stopped a " +
                "4x loop of GUI tests",
                "Do not rerun the test suite repeatedly to chase a failure; the user stopped a " +
                "4x loop of GUI tests")]
    [InlineData("Don't run dotnet test when a change only touches Markdown/docs",
                "\"Don't run dotnet test when a change only touches Markdown/docs\"")]
    [InlineData("build-environment", "build-environment")]
    [InlineData("key: value", "\"key: value\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData("back\\slash", "\"back\\\\slash\"")]
    [InlineData("a # comment", "\"a # comment\"")]
    [InlineData("- a list?", "\"- a list?\"")]
    [InlineData("true", "\"true\"")]
    [InlineData("No", "\"No\"")]
    [InlineData("null", "\"null\"")]
    [InlineData("2026-11-28", "\"2026-11-28\"")]
    [InlineData("123", "\"123\"")]
    [InlineData("tab\there", "\"tab\\u0009here\"")]
    [InlineData("", "\"\"")]
    public void Yaml_QuotesOnlyWhenNeeded(string value, string expected)
    {
        Assert.Equal(expected, Memories.Yaml(value));
    }

    // Names that YAML would misread are quoted in the front matter too.
    [Fact]
    public void Save_QuotesANameYamlWouldMisread()
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        Agent agent = t.CreateAgent();

        Save(t, agent, "true", "A boolean-looking name");
        Save(t, agent, "2026-11-28", "A date-looking name");

        Assert.StartsWith("---\nname: \"true\"\n",
                          File.ReadAllText(Path.Combine(Folder(t), "true.md")));
        Assert.StartsWith("---\nname: \"2026-11-28\"\n",
                          File.ReadAllText(Path.Combine(Folder(t), "2026-11-28.md")));
    }

    // originSessionId is the conversation that saved the memory: the id each of its requests
    // sends as prompt_cache_key. Clear starts a new one; SetModel, between conversations,
    // does not.
    [Fact]
    public void OriginSessionId_IsTheConversationsId()
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        Agent agent = t.CreateAgent();
        agent.SetModel("gpt-other");
        string SessionOf(string name) => Regex.Match(
            File.ReadAllText(Path.Combine(Folder(t), name + ".md")),
            @"originSessionId: (\S+)").Groups[1].Value;

        Save(t, agent, "first", "First");
        agent.Clear();
        Save(t, agent, "second", "Second");

        Assert.Equal((string)t.Server.Requests[0].Body["prompt_cache_key"], SessionOf("first"));
        Assert.Equal((string)t.Server.Requests[2].Body["prompt_cache_key"], SessionOf("second"));
        Assert.NotEqual(SessionOf("first"), SessionOf("second"));
    }

    // Saving under an existing name replaces the memory and its index line, without adding
    // another line. Lines that are not this memory's, even ones that link to it, are kept.
    [Fact]
    public void SaveAgain_ReplacesTheMemory_WithoutDuplicatingItsIndexLine()
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        Directory.CreateDirectory(Folder(t));
        // An index edited by hand, with a byte order mark and Windows line endings.
        File.WriteAllText(IndexPath(t),
            "# Notes kept by hand\r\n- [Other](other.md) — see also [x](x.md)\r\n",
            new UTF8Encoding(true));
        Agent agent = t.CreateAgent();

        Assert.StartsWith("Created", Save(t, agent, "x", "Old", "Old fact."));
        string result = Save(t, agent, "x", "New", "New fact.");

        Assert.StartsWith("Replaced memory 'x'", result);
        Assert.Equal("# Notes kept by hand\n" +
                     "- [Other](other.md) — see also [x](x.md)\n" +
                     "- [X](x.md) — New\n",
                     File.ReadAllText(IndexPath(t)));
        Assert.EndsWith("---\n\nNew fact.\n", File.ReadAllText(Path.Combine(Folder(t), "x.md")));
    }

    // Recall returns the whole file, front matter included. An unknown name is an error that
    // lists the memories there are.
    [Fact]
    public void Recall_ReturnsTheWholeFile_OrListsTheMemories()
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        Agent agent = t.CreateAgent();
        Save(t, agent, "alpha", "Alpha", "Alpha fact.");
        Save(t, agent, "beta", "Beta", "Beta fact.");

        string recalled = Call(t, agent, "recall_memory", new JsonObject { ["name"] = "alpha" });
        string missing = Call(t, agent, "recall_memory", new JsonObject { ["name"] = "gamma" });

        Assert.Equal(File.ReadAllText(Path.Combine(Folder(t), "alpha.md")), recalled);
        Assert.StartsWith("---\nname: alpha\n", recalled);
        Assert.Equal("error: no memory named 'gamma'; the memories are: alpha, beta", missing);
    }

    // Delete removes the file and its index line. The next conversation has no memories.
    [Fact]
    public void Delete_RemovesTheFileAndItsIndexLine()
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        Agent agent = t.CreateAgent();
        Save(t, agent, "keep", "Keep");
        Save(t, agent, "drop", "Drop");

        string result = Call(t, agent, "delete_memory", new JsonObject { ["name"] = "drop" });

        Assert.StartsWith("Deleted memory 'drop'.", result);
        Assert.False(File.Exists(Path.Combine(Folder(t), "drop.md")));
        Assert.Equal("- [Keep](keep.md) — Keep\n", File.ReadAllText(IndexPath(t)));

        result = Call(t, agent, "delete_memory", new JsonObject { ["name"] = "keep" });
        Assert.EndsWith("MEMORY.md now lists no memories.", result);
        Assert.Equal("error: no memory named 'keep'; there are no memories",
                     Call(t, agent, "delete_memory", new JsonObject { ["name"] = "keep" }));
        agent.Clear();
        Assert.EndsWith("There are no memories yet.", MemoryPart(agent));
    }

    // A memory is the file or its index line: either alone can still be deleted, and a file
    // with no line can still be recalled.
    [Fact]
    public void Delete_HandlesAFileOrALineThatIsMissing()
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        Directory.CreateDirectory(Folder(t));
        File.WriteAllText(IndexPath(t), "- [Stale](stale.md) — Its file is gone\n");
        File.WriteAllText(Path.Combine(Folder(t), "loose.md"), "---\nname: loose\n---\n\nX\n");
        Agent agent = t.CreateAgent();

        string stale = Call(t, agent, "delete_memory", new JsonObject { ["name"] = "stale" });
        string loose = Call(t, agent, "recall_memory", new JsonObject { ["name"] = "loose" });
        string deleted = Call(t, agent, "delete_memory", new JsonObject { ["name"] = "loose" });

        Assert.StartsWith("Removed the index line for 'stale'; its file was already missing.",
                          stale);
        Assert.Equal("", File.ReadAllText(IndexPath(t)));
        Assert.Equal("---\nname: loose\n---\n\nX\n", loose);
        Assert.StartsWith("Deleted memory 'loose'.", deleted);
        Assert.False(File.Exists(Path.Combine(Folder(t), "loose.md")));
    }

    // Only the index goes into the system prompt, and only when a conversation starts: after a
    // restart (a new Agent) or Clear. A save leaves the prompt of the conversation it happened
    // in as it was, so the prompt cache stays valid; the tool result tells the model instead.
    [Fact]
    public void TheIndex_IsLoadedWhenAConversationStarts_AndOnlyTheIndex()
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        Agent agent = t.CreateAgent();
        string before = agent.Instructions;

        Save(t, agent, "style", "Tabs, not spaces", "The secret body of the memory.");
        t.Server.Reply(Sse.Message("ok"));
        agent.Ask("Same conversation");

        const string line = "- [Style](style.md) — Tabs, not spaces";
        Assert.Equal(before, (string)t.Server.Requests[^1].Body["instructions"]);
        Assert.DoesNotContain(line, before);

        agent.Clear();
        t.Server.Reply(Sse.Message("ok"));
        agent.Ask("New conversation");
        string afterClear = (string)t.Server.Requests[^1].Body["instructions"];
        Assert.Contains("## Index (./.minihax/memories/MEMORY.md)\n\n" + line, afterClear);
        Assert.DoesNotContain("The secret body", afterClear);

        // A restart reads the same files.
        Agent restarted = t.CreateAgent();
        Assert.Equal(afterClear, restarted.Instructions);
        Assert.Equal("./.minihax/memories/MEMORY.md", restarted.InstructionParts[^1].Source);
    }

    // An index with nothing in it counts as no memories, and one that is too long is cut.
    [Fact]
    public void TheIndex_WhenEmpty_OrTooLong()
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        Directory.CreateDirectory(Folder(t));
        File.WriteAllText(IndexPath(t), " \r\n\n");
        Assert.EndsWith("There are no memories yet.", MemoryPart(t.CreateAgent()));

        File.WriteAllText(IndexPath(t), new string('x', Memories.MaxIndex + 10));
        string part = MemoryPart(t.CreateAgent());
        Assert.EndsWith("so the rest was left out.]", part);
        Assert.DoesNotContain(new string('x', Memories.MaxIndex + 1), part);
    }

    // The memories belong to the project in whose folder minihax runs.
    [Fact]
    public void Memories_AreSeparatePerProject()
    {
        using var t = new TestSetup();
        string a = Directory.CreateDirectory(Path.Combine(t.Folder, "a")).FullName;
        string b = Directory.CreateDirectory(Path.Combine(t.Folder, "b")).FullName;
        Environment.CurrentDirectory = a;
        Save(t, t.CreateAgent(), "only-in-a", "Belongs to A");
        Assert.Contains("Belongs to A", t.CreateAgent().Instructions);

        Environment.CurrentDirectory = b;
        Agent inB = t.CreateAgent();

        Assert.DoesNotContain("Belongs to A", inB.Instructions);
        Assert.StartsWith("error: no memory named 'only-in-a'",
                          Call(t, inB, "recall_memory", new JsonObject { ["name"] = "only-in-a" }));
    }

    // Names that could leave the memory folder, overwrite the index or upset Windows are
    // refused, as are arguments that would make a broken file. Nothing is written.
    [Theory]
    [InlineData("../x", "x", "project", "fact", "error: invalid memory name '../x'")]
    [InlineData("a/b", "x", "project", "fact", "error: invalid memory name")]
    [InlineData("a\\b", "x", "project", "fact", "error: invalid memory name")]
    [InlineData("x.md", "x", "project", "fact", "error: invalid memory name")]
    [InlineData("MEMORY", "x", "project", "fact", "error: invalid memory name")]
    [InlineData("memory", "x", "project", "fact", "error: 'memory' is reserved")]
    [InlineData("Upper", "x", "project", "fact", "error: invalid memory name")]
    [InlineData("-x", "x", "project", "fact", "error: invalid memory name")]
    [InlineData("a--b", "x", "project", "fact", "error: invalid memory name")]
    [InlineData("x\n", "x", "project", "fact", "error: invalid memory name")]
    [InlineData("", "x", "project", "fact", "error: invalid memory name")]
    [InlineData("con", "x", "project", "fact", "error: 'con' is a Windows device name")]
    [InlineData("lpt0", "x", "project", "fact", "error: 'lpt0' is a Windows device name")]
    [InlineData("ok", "x", "secret", "fact", "error: unknown type 'secret'")]
    [InlineData("ok", "two\nlines", "project", "fact", "error: the description must be a single")]
    [InlineData("ok", "two\u2028lines", "project", "fact", "error: the description must be a")]
    [InlineData("ok", "  ", "project", "fact", "error: the description must be 1 to 200")]
    [InlineData("ok", "x", "project", " \n ", "error: the content must be 1 to")]
    public void Save_RefusesBadArguments(string name, string description, string type,
                                         string content, string expected)
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;

        string result = Save(t, t.CreateAgent(), name, description, content, type);

        Assert.StartsWith(expected, result);
        Assert.Equal(new[] { t.AuthPath },
                     Directory.GetFiles(t.Folder, "*", SearchOption.AllDirectories));
    }

    // The limits on a name, a description and the content.
    [Fact]
    public void Save_RefusesWhatIsTooLong()
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        Agent agent = t.CreateAgent();

        Assert.StartsWith("error: invalid memory name", Save(t, agent, new string('a', 65), "x"));
        Assert.StartsWith("error: the description must be",
                          Save(t, agent, "ok", new string('d', Memories.MaxDescription + 1)));
        Assert.StartsWith("error: the content must be",
                          Save(t, agent, "ok", "x", new string('c', Memories.MaxContent + 1)));
        Assert.StartsWith("Created", Save(t, agent, new string('a', 64), "x"));
    }

    // recall_memory and delete_memory check names the same way.
    [Theory]
    [InlineData("recall_memory", "../../auth")]
    [InlineData("delete_memory", "../../auth")]
    [InlineData("delete_memory", "MEMORY")]
    [InlineData("recall_memory", "memory")]
    public void RecallAndDelete_RefuseBadNames(string tool, string name)
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        Agent agent = t.CreateAgent();
        Save(t, agent, "real", "Real");

        string result = Call(t, agent, tool, new JsonObject { ["name"] = name });

        Assert.StartsWith("error: ", result);
        Assert.True(File.Exists(t.AuthPath));
        Assert.True(File.Exists(IndexPath(t)));
    }
}
