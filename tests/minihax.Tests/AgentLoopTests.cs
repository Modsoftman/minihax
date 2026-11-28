// SPDX-License-Identifier: MIT
//
// Integration tests for the agent loop (Agent.cs). Each test runs the real loop, the real tools
// on real files and the real request building and stream parsing. Only the network is
// replaced, by FakeCodexServer. A test checks what the agent returned, what it sent to the
// server, and what it reported through its log callback: the same two channels the window uses.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using Xunit;

public class AgentLoopTests
{
    // Steps 3, 4, 5 and 9: a prompt goes out with everything the endpoint needs, and an answer
    // with no tool calls comes straight back.
    [Fact]
    public void AnswerWithoutToolCalls_IsReturnedAfterOneRequest()
    {
        using var t = new TestSetup();
        t.Server.Reply(Sse.Message("Hello there."));

        string answer = t.CreateAgent().Ask("Say hello");

        Assert.Equal("Hello there.\n", answer);
        RecordedRequest request = Assert.Single(t.Server.Requests);
        Assert.Equal("https://chatgpt.com/backend-api/codex/responses", request.Url);
        Assert.Equal("Bearer " + TestSetup.AccessToken, request.Headers["Authorization"]);
        Assert.Equal(TestSetup.AccountId, request.Headers["chatgpt-account-id"]);
        JsonNode body = request.Body;
        Assert.False((bool)body["store"]);
        Assert.True((bool)body["stream"]);
        Assert.StartsWith("You are minihax", (string)body["instructions"]);
        // The toolbox finds every Tool class and lists them by name.
        Assert.Equal(new[] { "delete_memory", "glob", "grep", "list", "read", "recall_memory",
                             "save_memory", "stat" },
                     body["tools"].AsArray().Select(tool => (string)tool["name"]));
        JsonNode prompt = Assert.Single(body["input"].AsArray());
        Assert.Equal("user", (string)prompt["role"]);
        Assert.Equal("Say hello", (string)prompt["content"]);
    }

    // Steps 6, 7 and 8: a tool call is run, its result goes back in a second request, and the
    // answer to that one is returned.
    [Fact]
    public void ToolCall_IsRunAndItsResultSentBack()
    {
        using var t = new TestSetup();
        string path = t.WriteFile("notes.txt", "first line\nsecond line\n");
        t.Server.Reply(Sse.Read("call_1", path))
                .Reply(Sse.Message("It has two lines."));

        string answer = t.CreateAgent().Ask("How many lines?");

        Assert.Equal("It has two lines.\n", answer);
        Assert.Equal(2, t.Server.Requests.Count);
        JsonArray input = t.Server.Requests[1].Body["input"].AsArray();
        Assert.Equal(new[] { "message", "function_call", "function_call_output" },
                     input.Select(item => (string)item["type"]));
        // Item ids refer to server-side storage, which store:false turns off.
        Assert.False(input[1].AsObject().ContainsKey("id"));
        Assert.Equal("call_1", (string)input[2]["call_id"]);
        Assert.Equal("     1→first line\n     2→second line\n", (string)input[2]["output"]);
    }

    // Step 4: each event of each reply reaches StreamEvent, in the order it was sent, before
    // Ask returns, and the agent's own result is unchanged by the deltas it ignores.
    [Fact]
    public void StreamEvents_AreReportedAsTheyArrive()
    {
        using var t = new TestSetup();
        string path = t.WriteFile("notes.txt", "one line\n");
        t.Server.Reply(Sse.Read("call_1", path))
                .Reply(Sse.Message("One line."));
        Agent agent = t.CreateAgent();
        var events = new List<string>();
        agent.StreamEvent = streamEvent => {
            string type = (string)streamEvent["type"];
            string itemType = (string)streamEvent["item"]?["type"];
            events.Add(itemType == null ? type : $"{type} {itemType}");
        };

        string answer = agent.Ask("How many lines?");

        Assert.Equal("One line.\n", answer);
        static string[] OneReply(string itemType) => new[] {
            "response.created",
            "response.output_text.delta",
            $"response.output_item.done {itemType}",
            "response.completed",
        };
        Assert.Equal(OneReply("function_call").Concat(OneReply("message")), events);
    }

    // Step 7: when one response asks for several tools, all its items go into the context
    // first, then all the results.
    [Fact]
    public void SeveralToolCalls_AreAllAnsweredInTheNextRequest()
    {
        using var t = new TestSetup();
        string a = t.WriteFile("a.txt", "alpha");
        string b = t.WriteFile("b.txt", "beta");
        t.Server.Reply(Sse.Read("call_a", a), Sse.Read("call_b", b))
                .Reply(Sse.Message("Done."));

        t.CreateAgent().Ask("Read both");

        JsonArray input = t.Server.Requests[1].Body["input"].AsArray();
        Assert.Equal(
            new[] { "message", "function_call", "function_call", "function_call_output",
                    "function_call_output" },
            input.Select(item => (string)item["type"]));
        Assert.Equal("call_a", (string)input[3]["call_id"]);
        Assert.Contains("alpha", (string)input[3]["output"]);
        Assert.Equal("call_b", (string)input[4]["call_id"]);
        Assert.Contains("beta", (string)input[4]["output"]);
    }

    // "Chat memory" is step 3 on a context that still holds the earlier exchange. Clear empties
    // it.
    [Fact]
    public void LaterPrompts_ResendTheConversation_UntilCleared()
    {
        using var t = new TestSetup();
        t.Server.Reply(Sse.Message("Blue."))
                .Reply(Sse.Message("Your favourite colour."))
                .Reply(Sse.Message("I don't know."));
        Agent agent = t.CreateAgent();

        agent.Ask("Favourite colour?");
        agent.Ask("What did I ask?");
        JsonArray second = t.Server.Requests[1].Body["input"].AsArray();
        Assert.Equal(new[] { "user", "assistant", "user" },
                     second.Select(item => (string)item["role"]));
        Assert.Equal("Favourite colour?", (string)second[0]["content"]);

        agent.Clear();
        agent.Ask("What did I ask?");
        JsonNode only = Assert.Single(t.Server.Requests[2].Body["input"].AsArray());
        Assert.Equal("What did I ask?", (string)only["content"]);
    }

    // The requests of one conversation share a prompt cache key, which is what lets the server
    // find their common prefix in its cache. Clear starts a conversation with a new key.
    [Fact]
    public void PromptCacheKey_IsTheSameUntilCleared()
    {
        using var t = new TestSetup();
        t.Server.Reply(Sse.Message("One."))
                .Reply(Sse.Message("Two."))
                .Reply(Sse.Message("Three."));
        Agent agent = t.CreateAgent();

        agent.Ask("First");
        agent.Ask("Second");
        agent.Clear();
        agent.Ask("Third");

        List<string> keys = t.Server.Requests
            .Select(request => (string)request.Body["prompt_cache_key"]).ToList();
        Assert.False(string.IsNullOrEmpty(keys[0]));
        Assert.Equal(keys[0], keys[1]);
        Assert.NotEqual(keys[0], keys[2]);
        Assert.Equal(keys, t.Server.Requests.Select(request => request.Headers["session-id"]));
    }

    // ContextChanged hands out a copy of the context after steps 3 and 7 and on Clear, so a
    // front end can show it. The copies are the context as each request sent it, and the agent
    // changing its own context afterwards leaves them as they were.
    [Fact]
    public void ContextChanged_ReportsACopyAfterEachChange()
    {
        using var t = new TestSetup();
        string path = t.WriteFile("notes.txt", "text");
        t.Server.Reply(Sse.Read("call_1", path))
                .Reply(Sse.Message("Done."));
        Agent agent = t.CreateAgent();
        var copies = new List<JsonArray>();
        agent.ContextChanged = (context, receivedIds) => copies.Add(context);

        agent.Ask("Read it");
        agent.Clear();

        Assert.Equal(new[] { 1, 3, 4, 0 }, copies.Select(copy => copy.Count));
        Assert.True(JsonNode.DeepEquals(copies[1], t.Server.Requests[1].Body["input"]));
        Assert.Equal("Done.", (string)copies[2][3]["content"][0]["text"]);
        Assert.StartsWith("You are minihax", agent.Instructions);
        Assert.Equal((string)t.Server.Requests[0].Body["instructions"], agent.Instructions);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(agent.ToolDefinitions),
                                        t.Server.Requests[0].Body["tools"]));
    }

    // With store:false the model's encrypted reasoning must be sent back for it to keep its
    // train of thought.
    [Fact]
    public void ReasoningItems_AreSentBackUnchanged()
    {
        using var t = new TestSetup();
        t.Server.Reply(Sse.Reasoning("SECRET-1"), Sse.Message("First."))
                .Reply(Sse.Message("Second."));
        Agent agent = t.CreateAgent();

        agent.Ask("One");
        agent.Ask("Two");

        JsonNode reasoning = t.Server.Requests[1].Body["input"][1];
        Assert.Equal("reasoning", (string)reasoning["type"]);
        Assert.Equal("SECRET-1", (string)reasoning["encrypted_content"]);
        Assert.False(reasoning.AsObject().ContainsKey("id"));
    }

    // Step 5: the stream's delta events repeat what the done events carry, so they are
    // ignored.
    [Fact]
    public void DeltaEvents_AreIgnored()
    {
        using var t = new TestSetup();
        t.Server.Reply(Sse.Message("Only this."));

        string answer = t.CreateAgent().Ask("Hi");

        Assert.Equal("Only this.\n", answer);
        Assert.DoesNotContain("partial", answer);
        Assert.Single(t.Server.Requests);
    }

    // Step 6: the read tool, driven through the loop. Paths are relative, so they resolve
    // against the working directory, as they do in the app.
    [Theory]
    [InlineData("read", """{"path":"five.txt"}""",
                "     1→a\n     2→b\n     3→c\n     4→d\n     5→e\n")]
    [InlineData("read", """{"path":"five.txt","offset":2,"limit":2}""",
                "     2→b\n     3→c\n\n[stopped at line 3; the file has more, " +
                "so pass offset/limit to read more]")]
    [InlineData("read", """{"path":"five.txt","offset":9}""",
                "(file has 5 lines; offset 9 is past the end)")]
    [InlineData("read", """{"path":"empty.txt"}""", "(empty file)")]
    [InlineData("read", """{"path":"missing.txt"}""", "error: Could not find file")]
    [InlineData("read", """{"offset":1}""", "error: missing 'path' argument")]
    [InlineData("write", """{"path":"five.txt"}""", "error: unknown tool")]
    public void ReadTool_ReturnsWhatTheModelSees(string tool, string arguments, string expected)
    {
        using var t = new TestSetup();
        t.WriteFile("five.txt", "a\nb\nc\nd\ne\n");
        t.WriteFile("empty.txt", "");
        Environment.CurrentDirectory = t.Folder;
        t.Server.Reply(Sse.ToolCall("call_1", tool, arguments))
                .Reply(Sse.Message("ok"));

        t.CreateAgent().Ask("Go");

        string output = (string)t.Server.Requests[1].Body["input"][2]["output"];
        Assert.StartsWith(expected, output);
    }

    // Step 6: the list, glob, grep and stat tools, driven through the loop on a small project:
    //
    //   bin/out.cs        a build folder, which glob and grep skip
    //   empty/
    //   src/app.cs
    //   src/lib/util.cs
    //   data.bin          binary, which grep skips
    //   notes.txt
    [Theory]
    [InlineData("list", "{}", "bin/\nempty/\nsrc/\ndata.bin\nnotes.txt\n")]
    [InlineData("list", """{"path":"src"}""", "lib/\napp.cs\n")]
    [InlineData("list", """{"path":"empty"}""", "(empty folder)")]
    [InlineData("list", """{"path":"missing"}""", "error: Could not find a part of the path")]
    [InlineData("glob", """{"pattern":"**/*.cs"}""", "src/app.cs\nsrc/lib/util.cs\n")]
    [InlineData("glob", """{"pattern":"*.cs","path":"src"}""", "src/app.cs\n")]
    [InlineData("glob", """{"pattern":"src/*/*.CS"}""", "src/lib/util.cs\n")]
    [InlineData("glob", """{"pattern":"bin/*.cs"}""", "(no files match)")]
    [InlineData("glob", """{"pattern":"*.cs","path":"bin"}""", "bin/out.cs\n")]
    [InlineData("glob", """{"path":"src"}""", "error: missing 'pattern' argument")]
    [InlineData("grep", """{"pattern":"TODO"}""",
                "src/app.cs:3:    // TODO tidy\nsrc/lib/util.cs:1:// TODO one\n")]
    [InlineData("grep", """{"pattern":"(?i)todo","glob":"*.txt"}""", "notes.txt:1:todo later\n")]
    [InlineData("grep", """{"pattern":"TODO","path":"src/lib/util.cs"}""",
                "src/lib/util.cs:1:// TODO one\n")]
    [InlineData("grep", """{"pattern":"nowhere"}""", "(no matches)")]
    [InlineData("grep", """{"pattern":"TODO","path":"missing"}""", "error: missing does not exist")]
    [InlineData("grep", """{"pattern":"("}""", "error: Invalid pattern '('")]
    [InlineData("stat", """{"path":"notes.txt"}""",
                "path: notes.txt\ntype: file\nsize: 11 bytes\nlines: 1\nmodified: ")]
    [InlineData("stat", """{"path":"data.bin"}""",
                "path: data.bin\ntype: file\nsize: 5 bytes\nlines: none, it is binary\n")]
    [InlineData("stat", """{"path":"src"}""",
                "path: src\ntype: folder\nfiles: 1\nfolders: 1\nmodified: ")]
    [InlineData("stat", """{"path":"missing"}""", "error: missing does not exist")]
    [InlineData("stat", "{}", "error: missing 'path' argument")]
    public void SearchTools_ReturnWhatTheModelSees(string tool, string arguments, string expected)
    {
        using var t = new TestSetup();
        string project = Path.Combine(t.Folder, "project");
        Directory.CreateDirectory(Path.Combine(project, "bin"));
        Directory.CreateDirectory(Path.Combine(project, "empty"));
        Directory.CreateDirectory(Path.Combine(project, "src", "lib"));
        File.WriteAllText(Path.Combine(project, "bin", "out.cs"), "// TODO built\n");
        File.WriteAllText(Path.Combine(project, "src", "app.cs"),
                          "class App\n{\n    // TODO tidy\n}\n");
        File.WriteAllText(Path.Combine(project, "src", "lib", "util.cs"),
                          "// TODO one\nstatic class Util {}\n");
        File.WriteAllBytes(Path.Combine(project, "data.bin"), new byte[] { 84, 79, 68, 79, 0 });
        File.WriteAllText(Path.Combine(project, "notes.txt"), "todo later\n");
        Environment.CurrentDirectory = project;
        t.Server.Reply(Sse.ToolCall("call_1", tool, arguments))
                .Reply(Sse.Message("ok"));

        t.CreateAgent().Ask("Go");

        string output = (string)t.Server.Requests[1].Body["input"][2]["output"];
        Assert.StartsWith(expected, output);
    }

    // Step 6: grep stops at 200 matching lines and says how to see the rest.
    [Fact]
    public void Grep_StopsAfter200Matches()
    {
        using var t = new TestSetup();
        t.WriteFile("many.txt", string.Concat(Enumerable.Repeat("match\n", 250)));
        Environment.CurrentDirectory = t.Folder;
        t.Server.Reply(Sse.ToolCall("call_1", "grep", """{"pattern":"match"}"""))
                .Reply(Sse.Message("ok"));

        t.CreateAgent().Ask("Go");

        string output = (string)t.Server.Requests[1].Body["input"][2]["output"];
        Assert.Equal(200, output.Split('\n').Count(line => line.StartsWith("many.txt:")));
        Assert.EndsWith("[stopped after 200 matches; narrow the pattern, path or glob]", output);
    }

    // Step 1: ./AGENTS.md, when there is one, is appended to the system prompt.
    [Fact]
    public void AgentsMd_InTheWorkingDirectory_IsAddedToTheSystemPrompt()
    {
        using var t = new TestSetup();
        t.WriteFile("AGENTS.md", "Always answer in French.");
        Environment.CurrentDirectory = t.Folder;
        t.Server.Reply(Sse.Message("Bonjour."));

        t.CreateAgent().Ask("Hi");

        string instructions = (string)t.Server.Requests[0].Body["instructions"];
        Assert.Contains("# Project Context", instructions);
        Assert.Contains("no need to read it", instructions);
        // AGENTS.md comes in full, and the project memory part follows it.
        Assert.Contains("Always answer in French.\n\n# Project Memory", instructions);
    }

    [Fact]
    public void WithoutAgentsMd_TheSystemPromptHasNoProjectContext()
    {
        using var t = new TestSetup();
        Environment.CurrentDirectory = t.Folder;
        t.Server.Reply(Sse.Message("Hi."));

        t.CreateAgent().Ask("Hi");

        string instructions = (string)t.Server.Requests[0].Body["instructions"];
        Assert.DoesNotContain("# Project Context", instructions);
        Assert.Contains(t.Log, entry => entry.Summary.StartsWith("1. No Project Context part"));
    }

    // Step 1: the system prompt is its parts joined by blank lines, and each part is logged
    // with where it came from, for the window to show how the prompt was built.
    [Fact]
    public void SystemPrompt_IsItsPartsJoined_AndEachPartIsLogged()
    {
        using var t = new TestSetup();
        t.WriteFile("AGENTS.md", "Always answer in French.");
        Environment.CurrentDirectory = t.Folder;

        Agent agent = t.CreateAgent();

        Assert.Equal(new[] { "Fixed guidance", "Environment", "Project Context", "Project Memory" },
                     agent.InstructionParts.Select(part => part.Name));
        // Named relative to the working directory, which Environment gives in full.
        Assert.Equal("./AGENTS.md", agent.InstructionParts[2].Source);
        Assert.Contains("## ./AGENTS.md\n\n", agent.InstructionParts[2].Text);
        Assert.Equal(string.Join("\n\n", agent.InstructionParts.Select(part => part.Text)),
                     agent.Instructions);
        foreach(Agent.PromptPart part in agent.InstructionParts) {
            Assert.Contains(t.Log, entry =>
                entry.Summary.StartsWith($"1. System prompt part: {part.Name}, from {part.Source}")
                && entry.Detail == part.Text);
        }
    }

    // The log is how the window shows the loop. Its entries are numbered by step, and the
    // logged request is exactly what was sent.
    [Fact]
    public void Log_ReportsEachStepInOrder()
    {
        using var t = new TestSetup();
        string path = t.WriteFile("notes.txt", "text");
        t.Server.Reply(Sse.Read("call_1", path))
                .Reply(Sse.Message("Done."));

        t.CreateAgent().Ask("Read it");

        string[] steps = t.Log
            .Where(entry => char.IsDigit(entry.Summary[0]))
            .Select(entry => entry.Summary.Substring(0, entry.Summary.IndexOf('.')))
            .ToArray();
        Assert.Equal(
            new[] { "1", "1", "1", "1", "1", "2", "3",
                    "4", "5", "5", "5", "5", "5", "6", "7", "8",
                    "4", "5", "5", "5", "5", "5", "7", "8-9", "9", "9" },
            steps);
        JsonNode loggedRequest =
            JsonNode.Parse(t.Log.First(entry => entry.Summary.StartsWith("4.")).Detail);
        Assert.True(JsonNode.DeepEquals(loggedRequest, t.Server.Requests[0].Body));
    }

    // The context panel labels a tool result with a summary of its call instead of an id.
    [Fact]
    public void ToolCallSummary_NamesTheParameters_AndShortensLongValues()
    {
        Assert.Equal("read(path: a.txt, offset: 10)",
                     Toolbox.Summarize("read", "{\"path\":\"a.txt\",\"offset\":10}"));
        Assert.Equal("list()", Toolbox.Summarize("list", "{}"));
        Assert.Equal("read(not json)", Toolbox.Summarize("read", "not json"));

        string path = "src/" + new string('x', 100) + "/Program.cs";
        string summary = Toolbox.Summarize("read", $"{{\"path\":\"{path}\"}}");

        Assert.Equal("read(path: )".Length + Toolbox.MaxSummaryValue, summary.Length);
        Assert.StartsWith("read(path: src/", summary);
        Assert.EndsWith("/Program.cs)", summary);
        Assert.Contains("…", summary);
    }

    [Fact]
    public void MissingLogin_Throws()
    {
        using var t = new TestSetup();
        File.Delete(t.AuthPath);

        var error = Assert.Throws<InvalidOperationException>(() => t.CreateAgent());

        Assert.Contains("ChatGPT app", error.Message);
    }

    [Fact]
    public void ExpiredLogin_Throws()
    {
        using var t = new TestSetup();
        t.Server.ReplyRaw(HttpStatusCode.Unauthorized, "{\"error\":\"expired\"}");

        var error = Assert.Throws<InvalidOperationException>(() => t.CreateAgent().Ask("Hi"));

        Assert.Contains("expired", error.Message);
    }

    [Fact]
    public void FailedResponse_Throws()
    {
        using var t = new TestSetup();
        t.Server.ReplyRaw(HttpStatusCode.OK, Sse.Stream("failed"));

        var error = Assert.Throws<InvalidOperationException>(() => t.CreateAgent().Ask("Hi"));

        Assert.Contains("request failed", error.Message);
    }

    // Step 8 has a limit, so a model that never stops calling tools cannot loop forever.
    [Fact]
    public void ModelThatNeverStopsCallingTools_IsStoppedAfter20Requests()
    {
        using var t = new TestSetup();
        string path = t.WriteFile("notes.txt", "text");
        for(int i = 0; i < 25; i++) {
            t.Server.Reply(Sse.Read($"call_{i}", path));
        }

        var error = Assert.Throws<InvalidOperationException>(() => t.CreateAgent().Ask("Loop"));

        Assert.Contains("after 20 requests", error.Message);
        Assert.Equal(20, t.Server.Requests.Count);
    }
}
