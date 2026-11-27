// SPDX-License-Identifier: MIT
//
// Tests for what the loop reports about each request (Usage.cs): the API's token counts, the
// parts minihax works out from them, timing and tool calls, the totals for a turn and a
// conversation, and the readable summaries inside reasoning items.

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

public class UsageTests
{
    // Cached tokens are part of the input, and reasoning tokens part of the output. minihax
    // subtracts to get the rest, and never adds the parts on top.
    [Fact]
    public void FromResponse_ReadsTheCounts_AndWorksOutTheRest()
    {
        var response = new JsonObject { ["usage"] = Sse.Usage(6378, 4096, 163, 100) };

        Usage usage = Usage.FromResponse(response);

        Assert.Equal(new Usage(6378, 4096, 163, 100, 6541), usage);
        Assert.Equal(2282, usage.Uncached);
        Assert.Equal(63, usage.NonReasoning);
    }

    // A count the API did not report is null, not 0, and so is anything worked out from it.
    [Fact]
    public void MissingCounts_StayMissing()
    {
        Usage none = Usage.FromResponse(new JsonObject());
        Usage some = Usage.FromResponse(
            new JsonObject { ["usage"] = Sse.Usage(100, null, 20, null) });

        Assert.Equal(new Usage(null, null, null, null, null), none);
        Assert.Null(some.Cached);
        Assert.Null(some.Uncached);
        Assert.Null(some.NonReasoning);
        Assert.Equal(120, some.Total);
    }

    [Fact]
    public void Describe_LabelsTheApisCountsApartFromMinihaxs()
    {
        var request = new RequestStats(new Usage(6378, 4096, 163, 100, 6541), 1.84, 1);

        Assert.Equal(
            "API: input 6,378 (cached 4,096) · output 163 (reasoning 100) · total 6,541 | " +
            "minihax: uncached input 2,282 · non-reasoning output 63 · 1.8 s · 1 tool call",
            RequestStats.Describe(new[] { request }));
    }

    // A sum over requests where some did not report a count says so, rather than passing off
    // what is known as the total. One where none did is n/a.
    [Fact]
    public void Describe_OfSeveralRequests_SumsOnlyWhatWasReported()
    {
        var requests = new List<RequestStats> {
            new RequestStats(new Usage(1000, 200, 50, 10, 1050), 1.0, 2),
            new RequestStats(new Usage(1500, null, 60, null, 1560), 2.0, 0),
        };

        string described = RequestStats.Describe(requests);

        Assert.StartsWith("2 requests · API: input 2,500 (cached 200 from 1 of 2 requests) · " +
                          "output 110 (reasoning 10 from 1 of 2 requests) · total 2,610 | ",
                          described);
        Assert.EndsWith("uncached input 800 from 1 of 2 requests · non-reasoning output 40 " +
                        "from 1 of 2 requests · 3.0 s · 2 tool calls", described);
        Assert.Equal("n/a", RequestStats.TotalTokens(new[] {
            new RequestStats(new Usage(null, null, null, null, null), 1, 0) }));
    }

    // For the usage bars: a request that reported a count but not its part is kept apart, and
    // one that reported neither is not counted.
    [Fact]
    public void TokenSplit_KeepsUnknownPartsApart()
    {
        var requests = new List<RequestStats> {
            new RequestStats(new Usage(1000, 200, 50, 10, 1050), 1.0, 0),
            new RequestStats(new Usage(1500, null, 60, 0, 1560), 1.0, 0),
            new RequestStats(new Usage(null, null, null, null, null), 1.0, 0),
        };

        TokenSplit input = TokenSplit.Of(requests, u => u.Input, u => u.Cached);

        Assert.Equal(new TokenSplit(200, 800, 1500, 2), input);
        Assert.Equal(2500, input.Total);
        Assert.Equal(new TokenSplit(10, 100, 0, 2),
                     TokenSplit.Of(requests, u => u.Output, u => u.Reasoning));
    }

    // Through the loop: each request's usage is logged, then the turn's and the conversation's
    // totals. Clear starts the conversation's totals again.
    [Fact]
    public void Loop_LogsEachRequest_ThenTheTurnAndConversationTotals()
    {
        using var t = new TestSetup();
        string path = t.WriteFile("notes.txt", "text");
        t.Server.ReplyWith(new JsonObject { ["usage"] = Sse.Usage(1000, 0, 50, 30) },
                           Sse.Read("call_1", path))
                .ReplyWith(new JsonObject { ["usage"] = Sse.Usage(1200, 1000, 20, 0) },
                           Sse.Message("Done."))
                .Reply(Sse.Message("No usage here."));
        Agent agent = t.CreateAgent();

        agent.Ask("Read it");

        string[] usage = t.Log.Where(entry => entry.Summary.StartsWith("5. Usage"))
                              .Select(entry => entry.Summary).ToArray();
        Assert.Equal(2, usage.Length);
        Assert.StartsWith("5. Usage: API: input 1,000 (cached 0) · output 50 (reasoning 30) · " +
                          "total 1,050 | minihax: uncached input 1,000 · non-reasoning output 20",
                          usage[0]);
        Assert.EndsWith("1 tool call", usage[0]);
        Assert.Contains(t.Log, entry => entry.Summary.StartsWith(
            "9. This turn: 2 requests · API: input 2,200 (cached 1,000) · output 70 " +
            "(reasoning 30) · total 2,270"));
        Assert.Equal("2,270", RequestStats.TotalTokens(agent.Stats.Turn));

        agent.Ask("Again");
        Assert.Single(agent.Stats.Turn);
        Assert.Equal("n/a", RequestStats.TotalTokens(agent.Stats.Turn));
        Assert.Equal(3, agent.Stats.Conversation.Count);
        Assert.Equal("2,270 from 2 of 3 requests",
                     RequestStats.TotalTokens(agent.Stats.Conversation));

        agent.Clear();
        Assert.Empty(agent.Stats.Conversation);
    }

    // A reasoning summary is the text of the item's summary_text parts. An item without one,
    // as when no summary was asked for, gives "".
    [Fact]
    public void ReasoningSummary_JoinsTheSummaryParts()
    {
        Assert.Equal("Looked at the file.\n\nCounted the lines.",
                     ModelSettings.ReasoningSummary(Sse.Reasoning("SECRET", "Looked at the file.",
                                                          "Counted the lines.")));
        Assert.Equal("", ModelSettings.ReasoningSummary(Sse.Reasoning("SECRET")));
        Assert.Equal("", ModelSettings.ReasoningSummary(new JsonObject { ["type"] = "reasoning" }));
    }

    // A reasoning item with a summary goes back exactly as it came, summary and encrypted
    // content alike, less its id. The id is kept apart, for the window to show.
    [Fact]
    public void ReasoningWithASummary_IsSentBackWhole_AndItsIdKeptApart()
    {
        using var t = new TestSetup();
        JsonObject reasoning = Sse.Reasoning("SECRET-2", "Thought about it.");
        string id = (string)reasoning["id"];
        t.Server.Reply(reasoning, Sse.Message("First."))
                .Reply(Sse.Message("Second."));
        Agent agent = t.CreateAgent();
        IReadOnlyList<string> ids = null;
        agent.ContextChanged = (context, receivedIds) => ids = receivedIds;

        agent.Ask("One");
        agent.Ask("Two");

        JsonNode sent = t.Server.Requests[1].Body["input"][1];
        JsonObject expected = reasoning.DeepClone().AsObject();
        expected.Remove("id");
        Assert.True(JsonNode.DeepEquals(expected, sent));
        Assert.Equal(new[] { null, id }, ids.Take(2));
        Assert.Contains(t.Log, entry => entry.Summary ==
            "5. Output item: reasoning (summary 17 chars; encrypted content 8 chars)");
    }
}
