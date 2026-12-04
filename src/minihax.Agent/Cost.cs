// SPDX-License-Identifier: MIT
//
// What a conversation's tokens would cost at API prices. InvocationCost.Of prices one request
// from the usage the API reported and the model's price (Pricing.cs), and CostSummary.Of adds
// requests up. Each request is priced on its own, as it completes, because its rates depend on
// its length and on what was cached. These are estimates, not a bill.
//
// As with the token counts (Usage.cs), unknown is null, never 0.

using System.Collections.Generic;
using System.Linq;


// TOKEN CATEGORY
// The kinds of token that are priced or shown apart. UnsplitOutput is the output of a request
// that did not report how much of it was reasoning: its cost is known, its division is not.
//
public enum TokenCategory {
    OrdinaryInput, CachedInput, CacheWrite, NonReasoningOutput, ReasoningOutput, UnsplitOutput,
}


// CHARGE
// Some tokens of one request at one rate, in US dollars per million tokens.
//
public record Charge(TokenCategory Category, long? Tokens, decimal? Rate) {
    // Null if the count or the rate is unknown. No tokens cost nothing at any rate.
    public decimal? Cost => Tokens == 0 ? 0m : Tokens * Rate / 1_000_000m;
}


// INVOCATION COST
// One request's charges, and what the prompt cache saved on it: what its cached and written
// tokens would have cost as ordinary input, less what they did cost. Negative when writing
// cost more than reading saved. Null if it cannot be worked out.
//
public record InvocationCost(IReadOnlyList<Charge> Charges, decimal? CacheSavings) {
    // OF
    // Prices one request from "usage", its token counts as the API reported them, at
    // "price", the model's entry in the price list; null means the model is not in it, and
    // every rate is then unknown. Returns the request's charges and cache savings. An unknown
    // count or rate makes that charge's cost null rather than throwing.
    //
    public static InvocationCost Of(Usage usage, ModelPrice price) {
        PriceTier tier = price?.TierFor(usage.Input);

        // The input is three parts, each at its own rate: read from the cache, written to
        // the cache, and the rest. A cache write is kept 30 minutes unless the API says 12
        // hours. minihax never asks for either, and 30 minutes is the API's default.
        long kept12h = usage.CacheWrite12h ?? 0;
        var charges = new List<Charge> {
            new Charge(TokenCategory.OrdinaryInput,
                       usage.Input - usage.Cached - usage.CacheWrite, tier?.Input),
            new Charge(TokenCategory.CachedInput, usage.Cached, tier?.CachedInput),
            new Charge(TokenCategory.CacheWrite, usage.CacheWrite - kept12h,
                       tier?.CacheWrite30m),
        };
        if(kept12h > 0) {
            charges.Add(new Charge(TokenCategory.CacheWrite, kept12h, tier?.CacheWrite12h));
        }
        decimal? savings = 0m;
        foreach(Charge charge in charges.Skip(1)) { // the cached and written input
            savings += charge.Tokens == 0 ? 0m
                     : charge.Tokens * (tier?.Input - charge.Rate) / 1_000_000m;
        }

        // Reasoning tokens are part of the output and billed at the output rate. They are
        // taken out of the output, not added to it.
        if(usage.Output is not null && usage.Reasoning is null) {
            charges.Add(new Charge(TokenCategory.UnsplitOutput, usage.Output, tier?.Output));
        } else {
            charges.Add(new Charge(TokenCategory.NonReasoningOutput, usage.NonReasoning,
                                   tier?.Output));
            charges.Add(new Charge(TokenCategory.ReasoningOutput, usage.Reasoning,
                                   tier?.Output));
        }
        return new InvocationCost(charges, savings);
    }

    // True if every token's cost is known.
    public bool Complete => Charges.All(charge => charge.Cost is not null);
}


// CATEGORY TOTAL
// One category summed over several requests. Tokens and Cost sum what is known; the two flags
// say whether anything is left out. Rates are the different rates that applied, and
// AverageRate their average weighted by tokens, or null if no priced tokens.
//
public record CategoryTotal(long Tokens, bool TokensComplete, decimal Cost, bool CostComplete,
                            IReadOnlyList<decimal> Rates, decimal? AverageRate);


// COST SUMMARY
// The requests of a conversation added up. Cost, CacheSavings and the reasoning share cover
// only what could be priced; PricedRequests and SavingsRequests say how many requests that is.
//
public record CostSummary(int Requests, int PricedRequests, decimal Cost,
                          decimal CacheSavings, int SavingsRequests,
                          decimal? ReasoningShare, int ShareRequests,
                          IReadOnlyDictionary<TokenCategory, CategoryTotal> Categories) {


    // OF
    // Adds up "requests", each already priced as it completed. Returns the totals, overall
    // and by category, with what is unknown left out and flagged rather than counted as 0.
    // Does not throw.
    //
    public static CostSummary Of(IReadOnlyList<RequestStats> requests) {
        List<InvocationCost> costs = requests.Select(request => request.Cost).ToList();
        List<Charge> charges = costs.SelectMany(cost => cost.Charges).ToList();
        bool unsplit = charges.Any(c => c.Category == TokenCategory.UnsplitOutput);

        var categories = new Dictionary<TokenCategory, CategoryTotal>();
        foreach(TokenCategory category in System.Enum.GetValues<TokenCategory>()) {
            List<Charge> own = charges.Where(c => c.Category == category).ToList();
            // Unsplit output is missing from both halves of the output.
            bool missing = unsplit && (category == TokenCategory.NonReasoningOutput ||
                                       category == TokenCategory.ReasoningOutput);
            List<Charge> priced = own.Where(c => c.Tokens > 0 && c.Rate is not null).ToList();
            long pricedTokens = priced.Sum(c => c.Tokens.Value);
            categories[category] = new CategoryTotal(
                own.Sum(c => c.Tokens ?? 0),
                !missing && own.All(c => c.Tokens is not null),
                own.Sum(c => c.Cost ?? 0),
                !missing && own.All(c => c.Cost is not null),
                // With no tokens at all, the listed rates are still worth showing.
                (pricedTokens > 0 ? priced : own).Where(c => c.Rate is not null)
                    .Select(c => c.Rate.Value).Distinct().ToList(),
                pricedTokens > 0 ? priced.Sum(c => c.Cost.Value) * 1_000_000m / pricedTokens
                                 : null);
        }

        // Reasoning's share of the output cost, over the requests where both halves are known.
        List<List<Charge>> split = costs
            .Select(cost => cost.Charges.Where(c =>
                c.Category == TokenCategory.NonReasoningOutput ||
                c.Category == TokenCategory.ReasoningOutput).ToList())
            .Where(halves => halves.Count == 2 && halves.All(c => c.Cost is not null))
            .ToList();
        decimal output = split.Sum(halves => halves.Sum(c => c.Cost.Value));
        decimal reasoning = split.Sum(halves => halves
            .Where(c => c.Category == TokenCategory.ReasoningOutput).Sum(c => c.Cost.Value));

        return new CostSummary(
            requests.Count,
            costs.Count(cost => cost.Complete),
            charges.Sum(charge => charge.Cost ?? 0),
            costs.Sum(cost => cost.CacheSavings ?? 0),
            costs.Count(cost => cost.CacheSavings is not null),
            output > 0 ? reasoning / output : null,
            split.Count,
            categories);
    }
}
