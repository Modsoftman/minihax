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

public class AgentLoopTests {
    // Steps 3, 4, 5 and 9: a prompt goes out with everything the endpoint needs, and an answer
    // with no tool calls comes straight back.
    [Fact]
    public void AnswerWithoutToolCalls_IsReturnedAfterOneRequest() {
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
    public void ToolCall_IsRunAndItsResultSentBack() {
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
    // A model that never stops calling tools is stopped after 20 requests (MaxRequests), and
    // the log says so as step 8 before the error reaches the caller.
    [Fact]
    public void ModelThatKeepsCallingTools_IsStopped_AndTheLogSaysSo() {
        using var t = new TestSetup();
        string path = t.WriteFile("notes.txt", "one line\n");
        for(int i = 1; i <= 20; i++) {
            t.Server.Reply(Sse.Read($"call_{i}", path));
        }
        Agent agent = t.CreateAgent();

        var error = Assert.Throws<InvalidOperationException>(() => agent.Ask("Read it forever."));

        Assert.Contains("after 20 requests", error.Message);
        Assert.Equal(20, t.Server.Requests.Count);
        Assert.Contains(t.Log, entry =>
            entry.Summary.StartsWith("8. The model was still calling tools after 20 requests"));
    }

    [Fact]
    public void StreamEvents_AreReportedAsTheyArrive() {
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
    public void SeveralToolCalls_AreAllAnsweredInTheNextRequest() {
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

    // "Chat memory" is step 3 on a context that still holds the earlier exchange, and the
    // requests of one conversation share a prompt cache key, which is what lets the server find
    // their common prefix in its cache. /clear empties the context and starts a new key.
    [Fact]
    public void LaterPrompts_ResendTheConversation_WithOneCacheKey_UntilCleared() {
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

        CommandResult cleared = Commands.Run(agent, "/clear");
        agent.Ask("What did I ask?");
        Assert.True(cleared.Cleared);
        Assert.False(cleared.Exit);
        JsonNode only = Assert.Single(t.Server.Requests[2].Body["input"].AsArray());
        Assert.Equal("What did I ask?", (string)only["content"]);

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
    public void ContextChanged_ReportsACopyAfterEachChange() {
        using var t = new TestSetup();
        string path = t.WriteFile("notes.txt", "text");
        t.Server.Reply(Sse.Read("call_1", path))
                .Reply(Sse.Message("Done."));
        Agent agent = t.CreateAgent();
        var copies = new List<JsonArray>();
        agent.ContextChanged = (context, places) => copies.Add(context);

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

    // ContextChanged also says where each item belongs, as the request timeline numbers it:
    // a prompt or tool result by the request that first sends it, an output item by the one
    // that returned it. Requests are numbered for the whole conversation, and Clear starts
    // both numbers again.
    [Fact]
    public void ContextChanged_NumbersEachItemByTurnAndRequest() {
        using var t = new TestSetup();
        string path = t.WriteFile("notes.txt", "text");
        t.Server.Reply(Sse.Read("call_1", path))
                .Reply(Sse.Message("Done."))
                .Reply(Sse.Message("Again."))
                .Reply(Sse.Message("After clearing."));
        Agent agent = t.CreateAgent();
        IReadOnlyList<Agent.ItemPlace> last = null;
        agent.ContextChanged = (context, places) => last = places;

        agent.Ask("Read it");
        agent.Ask("Once more");

        Assert.Equal(new[] {
            new Agent.ItemPlace(1, 1), // the prompt
            new Agent.ItemPlace(1, 1), // the read call
            new Agent.ItemPlace(1, 2), // its result
            new Agent.ItemPlace(1, 2), // "Done."
            new Agent.ItemPlace(2, 3), // the second prompt
            new Agent.ItemPlace(2, 3), // "Again."
        }, last);

        agent.Clear();
        agent.Ask("Fresh");
        Assert.Equal(new[] { new Agent.ItemPlace(1, 1), new Agent.ItemPlace(1, 1) }, last);
    }

    // Step 6: the read tool, driven through the loop. Paths are relative, so they resolve
    // against the working directory, as they do in the app. A tool that fails, or one that
    // does not exist, gives the model an error to read instead of ending the turn.
    [Theory]
    [InlineData("read", """{"path":"five.txt","offset":2,"limit":2}""",
                "     2→b\n     3→c\n\n[stopped at line 3; the file has more, " +
                "so pass offset/limit to read more]")]
    [InlineData("read", """{"path":"missing.txt"}""", "error: Could not find file")]
    [InlineData("write", """{"path":"five.txt"}""", "error: unknown tool")]
    public void ReadTool_ReturnsWhatTheModelSees(string tool, string arguments, string expected) {
        using var t = new TestSetup();
        t.WriteFile("five.txt", "a\nb\nc\nd\ne\n");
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
    [InlineData("glob", """{"pattern":"**/*.cs"}""", "src/app.cs\nsrc/lib/util.cs\n")]
    [InlineData("glob", """{"pattern":"*.cs","path":"src"}""", "src/app.cs\n")]
    [InlineData("glob", """{"pattern":"src/*/*.CS"}""", "src/lib/util.cs\n")]
    [InlineData("grep", """{"pattern":"TODO"}""",
                "src/app.cs:3:    // TODO tidy\nsrc/lib/util.cs:1:// TODO one\n")]
    [InlineData("grep", """{"pattern":"(?i)todo","glob":"*.txt"}""", "notes.txt:1:todo later\n")]
    [InlineData("stat", """{"path":"data.bin"}""",
                "path: data.bin\ntype: file\nsize: 5 bytes\nlines: none, it is binary\n")]
    [InlineData("stat", """{"path":"src"}""",
                "path: src\ntype: folder\nfiles: 1\nfolders: 1\nmodified: ")]
    public void SearchTools_ReturnWhatTheModelSees(string tool, string arguments, string expected) {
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
    public void Grep_StopsAfter200Matches() {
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

    // Step 1: the system prompt is its parts joined by blank lines, ./AGENTS.md among them in
    // full, and each part is logged with where it came from, for the window to show how the
    // prompt was built.
    [Fact]
    public void SystemPrompt_IsItsPartsJoined_AndEachPartIsLogged() {
        using var t = new TestSetup();
        t.WriteFile("AGENTS.md", "Always answer in French.");
        Environment.CurrentDirectory = t.Folder;
        t.Server.Reply(Sse.Message("Bonjour."));

        Agent agent = t.CreateAgent();
        agent.Ask("Hi");

        Assert.Equal(new[] { "Fixed guidance", "Environment", "Project Context", "Memory" },
                     agent.InstructionParts.Select(part => part.Name));
        // Named relative to the working directory, which Environment gives in full.
        PromptPart project =
            agent.InstructionParts.Single(part => part.Name == "Project Context");
        Assert.Equal("./AGENTS.md", project.Source);
        Assert.Contains("## ./AGENTS.md\n\n", project.Text);
        Assert.EndsWith("Always answer in French.", project.Text);
        Assert.Equal(string.Join("\n\n", agent.InstructionParts.Select(part => part.Text)),
                     agent.Instructions);
        Assert.Equal(agent.Instructions, (string)t.Server.Requests[0].Body["instructions"]);
        foreach(PromptPart part in agent.InstructionParts) {
            Assert.Contains(t.Log, entry =>
                entry.Summary.StartsWith($"1. System prompt part: {part.Name}, from {part.Source}")
                && entry.Detail == part.Text);
        }
    }

    // Each of the parts can be left out between conversations: an omitted prompt part is
    // not in the instructions, and omitted tool definitions leave the tools out of requests.
    // With all of them left out, the instructions are empty. During a conversation it is refused.
    [Fact]
    public void OmittedParts_AreLeftOutOfRequests_OnlyBetweenConversations() {
        using var t = new TestSetup();
        t.Server.Reply(Sse.Message("One.")).Reply(Sse.Message("Two."));
        Agent agent = t.CreateAgent();

        agent.IncludePart(SystemContext.EnvironmentPart, false);
        agent.IncludePart(SystemContext.ToolDefinitionsPart, false);
        agent.IncludePart(SystemContext.MemoryPart, false);
        agent.Ask("Hi");

        Assert.DoesNotContain(agent.InstructionParts, part => part.Name == SystemContext.EnvironmentPart);
        Assert.DoesNotContain("# Environment", agent.Instructions);
        JsonObject body = t.Server.Requests[0].Body.AsObject();
        Assert.False(body.ContainsKey("tools"));
        Assert.False(body.ContainsKey("tool_choice"));
        Assert.Contains(t.Log, entry =>
            entry.Summary.StartsWith("1. System prompt part omitted: Environment"));
        Assert.Throws<InvalidOperationException>(
            () => agent.IncludePart(SystemContext.FixedGuidance, false));

        agent.Clear();
        foreach(string name in SystemContext.PartNames) {
            agent.IncludePart(name, false);
        }
        agent.Ask("Hi again");

        Assert.Empty(agent.InstructionParts);
        Assert.Equal("", (string)t.Server.Requests[1].Body["instructions"]);
    }

    // The Memory part alone decides whether the memory tools are offered: leaving it out
    // leaves out only them, and with Local Tools and MCP Tools left out they are still offered
    // while Memory is in.
    [Fact]
    public void OmittedMemoryPart_LeavesOutTheMemoryTools() {
        using var t = new TestSetup();
        t.Server.Reply(Sse.Message("One.")).Reply(Sse.Message("Two."));
        Agent agent = t.CreateAgent();
        string[] Offered(int request) => t.Server.Requests[request].Body["tools"].AsArray()
            .Select(tool => (string)tool["name"]).ToArray();
        string[] memoryTools = { "delete_memory", "recall_memory", "save_memory" };

        agent.IncludePart(SystemContext.MemoryPart, false);
        agent.Ask("Hi");
        Assert.Equal(new[] { "glob", "grep", "list", "read", "stat" }, Offered(0));
        Assert.Contains(t.Log, entry =>
            entry.Summary == "2. Memory omitted: requests leave out the memory tools");

        agent.Clear();
        agent.IncludePart(SystemContext.MemoryPart, true);
        agent.IncludePart(SystemContext.ToolDefinitionsPart, false);
        agent.IncludePart(SystemContext.McpToolsPart, false);
        agent.Ask("Hi again");
        Assert.Equal(memoryTools, Offered(1));
    }

    // Model guidance is the catalog's base_instructions for the model, in place of Fixed
    // guidance: including either guidance part leaves the other out, and both can be out.
    // Without a catalog, or for a model with no guidance, it cannot be included; a switch to
    // such a model leaves it out, with nothing in its place.
    [Fact]
    public void ModelGuidance_ReplacesFixedGuidance_WhenTheModelHasSome() {
        using var t = new TestSetup();
        t.Server.Reply(Sse.Message("One."));
        t.Server.ModelsStatus = HttpStatusCode.InternalServerError;
        Agent noCatalog = t.CreateAgent();

        Assert.False(noCatalog.SystemContext.IsIncluded(SystemContext.ModelGuidance));
        Assert.False(noCatalog.SystemContext.IsAvailable(SystemContext.ModelGuidance));
        Assert.Throws<InvalidOperationException>(
            () => noCatalog.IncludePart(SystemContext.ModelGuidance, true));

        t.Server.ModelsStatus = HttpStatusCode.OK;
        Agent agent = t.CreateAgent();
        Assert.False(agent.SystemContext.IsIncluded(SystemContext.ModelGuidance));
        Assert.True(agent.SystemContext.IsAvailable(SystemContext.ModelGuidance));
        agent.IncludePart(SystemContext.ModelGuidance, true);
        Assert.False(agent.SystemContext.IsIncluded(SystemContext.FixedGuidance));
        agent.Ask("Hi");

        Assert.Equal(SystemContext.ModelGuidance, agent.InstructionParts[0].Name);
        Assert.DoesNotContain(agent.InstructionParts, part => part.Name == SystemContext.FixedGuidance);
        Assert.StartsWith(Sse.ModelGuidanceFor("gpt-6-luna") + "\n\n",
                          (string)t.Server.Requests[0].Body["instructions"]);

        agent.Clear();
        agent.IncludePart(SystemContext.FixedGuidance, true);
        Assert.False(agent.SystemContext.IsIncluded(SystemContext.ModelGuidance));
        agent.IncludePart(SystemContext.FixedGuidance, false);
        Assert.DoesNotContain(agent.InstructionParts, part =>
            part.Name == SystemContext.FixedGuidance || part.Name == SystemContext.ModelGuidance);

        agent.IncludePart(SystemContext.ModelGuidance, true);
        agent.SetModel("gpt-hidden");
        Assert.False(agent.SystemContext.IsAvailable(SystemContext.ModelGuidance));
        Assert.False(agent.SystemContext.IsIncluded(SystemContext.ModelGuidance));
        Assert.False(agent.SystemContext.IsIncluded(SystemContext.FixedGuidance));
        Assert.DoesNotContain(agent.InstructionParts, part =>
            part.Name == SystemContext.FixedGuidance || part.Name == SystemContext.ModelGuidance);
        Assert.Contains(t.Log, entry =>
            entry.Summary.StartsWith("1. Model guidance omitted") &&
            entry.Summary.Contains("gpt-hidden"));
    }

    // The log is how the window shows the loop. Its entries are numbered by step, and the
    // logged request is exactly what was sent.
    [Fact]
    public void Log_ReportsEachStepInOrder() {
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
            new[] { "1", "1", "1", "1", "1", "1", "2", "3",
                    "4", "5", "5", "5", "5", "5", "6", "7", "8",
                    "4", "5", "5", "5", "5", "5", "7", "8-9", "9", "9" },
            steps);
        JsonNode loggedRequest =
            JsonNode.Parse(t.Log.First(entry => entry.Summary.StartsWith("4.")).Detail);
        Assert.True(JsonNode.DeepEquals(loggedRequest, t.Server.Requests[0].Body));
    }

    // The context panel labels a tool result with a summary of its call instead of an id.
    [Fact]
    public void ToolCallSummary_NamesTheParameters_AndShortensLongValues() {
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
    public void MissingLogin_Throws() {
        using var t = new TestSetup();
        File.Delete(t.AuthPath);

        var error = Assert.Throws<InvalidOperationException>(() => t.CreateAgent());

        Assert.Contains("ChatGPT app", error.Message);
    }

    [Fact]
    public void ExpiredLogin_Throws() {
        using var t = new TestSetup();
        t.Server.ReplyRaw(HttpStatusCode.Unauthorized, "{\"error\":\"expired\"}");

        var error = Assert.Throws<InvalidOperationException>(() => t.CreateAgent().Ask("Hi"));

        Assert.Contains("expired", error.Message);
    }

    [Fact]
    public void FailedResponse_Throws() {
        using var t = new TestSetup();
        t.Server.ReplyRaw(HttpStatusCode.OK, Sse.Stream("failed"));

        var error = Assert.Throws<InvalidOperationException>(() => t.CreateAgent().Ask("Hi"));

        Assert.Contains("request failed", error.Message);
    }

    // Step 8 has a limit, so a model that never stops calling tools cannot loop forever.
    [Fact]
    public void ModelThatNeverStopsCallingTools_IsStoppedAfter20Requests() {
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
