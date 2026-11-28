// SPDX-License-Identifier: MIT
//
// Tests for the price list (Pricing.cs) and the cost estimates (Cost.cs): each kind of token at
// its own rate, long-context tiers, unknown prices and counts, and the totals of a
// conversation. The prices here are made up, so editing pricing.json breaks no test.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

public class CostTests
{
    // Dollars per million: base rates, and double or more above 1,000 input tokens.
    const string Prices = """
        // Comments and trailing commas are allowed.
        { "verified": "2026-01-01", "sources": ["https://example.test/pricing"],
          "models": {
            "gpt-6-luna": { "effective": "2026-01-01", "tiers": [
              { "input": 10, "cachedInput": 1, "cacheWrite30m": 12.5,
                "cacheWrite12h": 20, "output": 50 },
              { "aboveInputTokens": 1000, "input": 20, "cachedInput": 2, "cacheWrite30m": 25,
                "cacheWrite12h": 40, "output": 75 },
            ] },
            "no-cached-rate": { "tiers": [ { "input": 10, "output": 50 } ] },
        } }
        """;

    static readonly TestSetup Setup = new TestSetup();
    static readonly ModelPrice Luna =
        new PriceList(Setup.WriteFile("prices.json", Prices)).Find("gpt-6-luna");

    static decimal? CostOf(InvocationCost cost, TokenCategory category)
    {
        return cost.Charges.Where(c => c.Category == category).Sum(c => c.Cost);
    }

    static decimal? Total(InvocationCost cost)
    {
        return cost.Charges.Sum(c => c.Cost);
    }

    static RequestStats Priced(Usage usage, ModelPrice price)
    {
        return new RequestStats(usage, 1, 0, InvocationCost.Of(usage, price));
    }

    // Cached and written tokens are taken out of the input, and reasoning out of the output:
    // every token is charged once.
    [Fact]
    public void EachToken_IsChargedOnce_AtItsOwnRate()
    {
        var usage = new Usage(1000, 600, 100, 80, 1100, CacheWrite: 300, CacheWrite12h: 100);

        InvocationCost cost = InvocationCost.Of(usage, Luna);

        Assert.True(cost.Complete);
        Assert.Equal(100 * 10m / 1_000_000, CostOf(cost, TokenCategory.OrdinaryInput));
        Assert.Equal(600 * 1m / 1_000_000, CostOf(cost, TokenCategory.CachedInput));
        Assert.Equal((200 * 12.5m + 100 * 20m) / 1_000_000,
                     CostOf(cost, TokenCategory.CacheWrite));
        Assert.Equal(20 * 50m / 1_000_000, CostOf(cost, TokenCategory.NonReasoningOutput));
        Assert.Equal(80 * 50m / 1_000_000, CostOf(cost, TokenCategory.ReasoningOutput));
        Assert.Equal(1100, cost.Charges.Sum(c => c.Tokens));
        // Cached reads saved 600 × 9; the writes cost 200 × 2.5 and 100 × 10 more.
        Assert.Equal((600 * 9m - 200 * 2.5m - 100 * 10m) / 1_000_000, cost.CacheSavings);
    }

    [Fact]
    public void CacheWritesNothingReadsBack_AreANetLoss()
    {
        InvocationCost cost =
            InvocationCost.Of(new Usage(400, 0, 0, 0, 400, CacheWrite: 400), Luna);

        Assert.Equal(-400 * 2.5m / 1_000_000, cost.CacheSavings);
    }

    // Input more than the threshold puts the whole request, output included, on the long tier.
    [Theory]
    [InlineData(1000, 10, 50)]
    [InlineData(1001, 20, 75)]
    public void LongContext_PricesTheWholeRequest(long input, int inputRate, int outputRate)
    {
        InvocationCost cost =
            InvocationCost.Of(new Usage(input, 0, 100, 0, input + 100, CacheWrite: 0), Luna);

        Assert.Equal((input * inputRate + 100m * outputRate) / 1_000_000, Total(cost));
    }

    // Without the input length the tier is unknown, so nothing can be priced.
    [Fact]
    public void UnknownInput_LeavesATieredPriceUnknown()
    {
        InvocationCost cost =
            InvocationCost.Of(new Usage(null, null, 100, 10, null), Luna);

        Assert.False(cost.Complete);
        Assert.All(cost.Charges, c => Assert.Null(c.Cost));
    }

    [Fact]
    public void UnknownModelOrRate_IsUnknown_NotFree()
    {
        var prices = new PriceList(Setup.WriteFile("prices.json", Prices));
        var usage = new Usage(100, 40, 10, 5, 110, CacheWrite: 0);

        InvocationCost unknown = InvocationCost.Of(usage, prices.Find("gpt-6-luna-2"));
        InvocationCost partly = InvocationCost.Of(usage, prices.Find("no-cached-rate"));

        Assert.All(unknown.Charges.Where(c => c.Tokens > 0), c => Assert.Null(c.Cost));
        Assert.False(unknown.Complete);
        Assert.Null(unknown.CacheSavings);
        Assert.False(partly.Complete);
        Assert.Null(partly.Charges.Single(c => c.Category == TokenCategory.CachedInput).Cost);
        Assert.Equal(60 * 10m / 1_000_000, CostOf(partly, TokenCategory.OrdinaryInput));
    }

    // A count the API left out leaves what depends on it unpriced.
    [Fact]
    public void MissingCounts_LeaveTheCostIncomplete()
    {
        InvocationCost noWrites = InvocationCost.Of(new Usage(100, 40, 10, 5, 110), Luna);
        InvocationCost nothing =
            InvocationCost.Of(new Usage(null, null, null, null, null), Luna);

        Assert.False(noWrites.Complete);
        Assert.Null(noWrites.Charges.Single(c => c.Category == TokenCategory.OrdinaryInput).Cost);
        Assert.Equal(40 * 1m / 1_000_000, CostOf(noWrites, TokenCategory.CachedInput));
        Assert.All(nothing.Charges, c => Assert.Null(c.Cost));
    }

    // Without the reasoning count the output still has a known cost, but no division.
    [Fact]
    public void MissingReasoningCount_PricesTheOutputUnsplit()
    {
        var usage = new Usage(100, 0, 10, null, 110, CacheWrite: 0);

        CostSummary summary = CostSummary.Of(new[] { Priced(usage, Luna) });

        Assert.Equal(1, summary.PricedRequests);
        Assert.Equal((100 * 10m + 10 * 50m) / 1_000_000, summary.Cost);
        Assert.Null(summary.ReasoningShare);
        Assert.False(summary.Categories[TokenCategory.ReasoningOutput].CostComplete);
        Assert.Equal(10, summary.Categories[TokenCategory.UnsplitOutput].Tokens);
    }

    // Each request is priced at its own rates before the costs are added.
    [Fact]
    public void Summary_AddsRequestCosts_AndAveragesTheRates()
    {
        var requests = new List<RequestStats> {
            Priced(new Usage(1000, 0, 100, 60, 1100, CacheWrite: 0), Luna),
            Priced(new Usage(3000, 1000, 300, 240, 3300, CacheWrite: 0), Luna),
        };

        CostSummary summary = CostSummary.Of(requests);

        Assert.Equal(2, summary.Requests);
        Assert.Equal(2, summary.PricedRequests);
        Assert.Equal((1000 * 10m + 100 * 50m +
                      2000 * 20m + 1000 * 2m + 300 * 75m) / 1_000_000, summary.Cost);
        CategoryTotal ordinary = summary.Categories[TokenCategory.OrdinaryInput];
        Assert.Equal(3000, ordinary.Tokens);
        Assert.Equal(new[] { 10m, 20m }, ordinary.Rates);
        Assert.Equal(50000m / 3000, ordinary.AverageRate.Value, 10);
        Assert.Equal(1000 * 18m / 1_000_000, summary.CacheSavings);
        // Reasoning: 60 × 50 + 240 × 75 of 100 × 50 + 300 × 75.
        Assert.Equal(21000m / 27500, summary.ReasoningShare);
    }

    [Fact]
    public void Summary_SaysWhenItsTotalIsPartial()
    {
        var usage = new Usage(100, 0, 10, 5, 110, CacheWrite: 0);

        CostSummary summary =
            CostSummary.Of(new[] { Priced(usage, Luna), Priced(usage, null) });

        Assert.Equal(1, summary.PricedRequests);
        // Neither used the cache, so both saved nothing, whatever the price.
        Assert.Equal(2, summary.SavingsRequests);
        Assert.Equal(1, summary.ShareRequests);
        Assert.Equal((100 * 10m + 10 * 50m) / 1_000_000, summary.Cost);
        CategoryTotal ordinary = summary.Categories[TokenCategory.OrdinaryInput];
        Assert.Equal(200, ordinary.Tokens);
        Assert.True(ordinary.TokensComplete);
        Assert.False(ordinary.CostComplete);
    }

    [Fact]
    public void Usage_ReadsCacheWrites()
    {
        var response = JsonNode.Parse("""
            { "usage": { "input_tokens": 12000, "input_tokens_details": {
                "cached_tokens": 4000, "cache_write_tokens": 7000,
                "cache_write_tokens_details": { "ttl_30m_tokens": 3000,
                                                "ttl_12h_tokens": 4000 } } } }
            """);

        Usage usage = Usage.FromResponse(response);

        Assert.Equal(7000, usage.CacheWrite);
        Assert.Equal(4000, usage.CacheWrite12h);
    }

    // Through the loop: every request is priced and kept, over turns. New prices apply only to
    // later requests, a file that cannot be read changes nothing, and Clear starts again.
    [Fact]
    public void Loop_AccumulatesCosts_AndReloadingLeavesEarlierOnesAlone()
    {
        using var t = new TestSetup();
        string notes = t.WriteFile("notes.txt", "text");
        var usage = new JsonObject { ["usage"] = Sse.Usage(100, 0, 10, 5) };
        usage["usage"]["input_tokens_details"]["cache_write_tokens"] = 0;
        t.Server.ReplyWith(usage, Sse.Read("call_1", notes))
                .ReplyWith(usage, Sse.Message("One."))
                .ReplyWith(usage, Sse.Message("Two."));
        Agent agent = t.CreateAgent();
        PriceList prices = agent.Stats.Prices;
        prices.FilePath = t.WriteFile("prices.json", Prices);
        Assert.True(prices.Reload());

        agent.Ask("Read it"); // two requests at 10 and 50
        File.WriteAllText(prices.FilePath, "not JSON");
        Assert.False(prices.Reload());
        Assert.NotNull(prices.Find("gpt-6-luna"));
        File.WriteAllText(prices.FilePath, Prices.Replace("\"output\": 50", "\"output\": 150"));
        Assert.True(prices.Reload());

        decimal before = 2 * (100 * 10m + 10 * 50m) / 1_000_000;
        Assert.Equal(before, CostSummary.Of(agent.Stats.Conversation).Cost);

        agent.Ask("Again");

        Assert.Equal(before + (100 * 10m + 10 * 150m) / 1_000_000,
                     CostSummary.Of(agent.Stats.Conversation).Cost);

        agent.Clear();
        Assert.Equal(0, CostSummary.Of(agent.Stats.Conversation).Requests);
        Assert.Equal(0m, CostSummary.Of(agent.Stats.Conversation).Cost);
    }

    [Fact]
    public void PriceList_ThatCannotBeUsed_SaysWhy()
    {
        var missing = new PriceList(Path.Combine(Setup.Folder, "none.json"));
        var misspelled = new PriceList(Setup.WriteFile("bad.json",
            """{ "models": { "m": { "tiers": [ { "inptu": 1 } ] } } }"""));

        Assert.NotNull(missing.Error);
        Assert.Null(missing.Find("gpt-6-luna"));
        Assert.NotNull(misspelled.Error);
        Assert.Contains("every cost is unknown", misspelled.Describe());
    }

    // The file minihax ships loads, covers its default model, and names its sources.
    [Fact]
    public void ShippedPriceList_Loads()
    {
        var prices = new PriceList();

        Assert.Null(prices.Error);
        Assert.NotNull(prices.Find("gpt-6-luna"));
        Assert.Contains("https://developers.openai.com/api/docs/pricing", prices.Describe());
        Assert.Contains("effective 2026-09-22", prices.Describe());
    }
}
