// SPDX-License-Identifier: MIT
//
// Token usage and timing, per request and summed over a turn or a conversation.
//
// The API reports the token counts in the "usage" object of each completed response:
//
//   input_tokens                           everything the model read: instructions, tools, input
//     input_tokens_details.cached_tokens   the part of input_tokens served from the prompt cache
//     input_tokens_details.cache_write_tokens  the part of input_tokens written to the cache
//       cache_write_tokens_details.ttl_12h_tokens  the part of those to be kept 12 hours
//   output_tokens                          everything the model wrote, reasoning included
//     output_tokens_details.reasoning_tokens  the part of output_tokens spent on reasoning
//   total_tokens                           input_tokens + output_tokens
//
// Cached, cache-write and reasoning tokens are parts of input and output, not extra to them,
// so they are never added to anything. minihax works out the other parts by subtraction:
// uncached input and non-reasoning output. Those two, the elapsed time and the number of tool
// calls are minihax's own figures, and the log labels them so, apart from the API's.
//
// A count the API did not report is null, never 0: "n/a" in the log, and left out of a sum.
// What the tokens cost is worked out in Cost.cs.
//
// The Codex endpoint reports cache_write_tokens as 0 even when it has cached a prefix, so
// UsageTotals infers the writes from the reads. Whatever a request reads from the cache beyond
// what the request before it read was written by that earlier request:
//
//   written(N) = cached(N+1) - cached(N)
//
// It is a lower bound, since a write nothing reads back is not seen, and it is known one
// request late, so the latest request keeps the 0 the API reported until the next one arrives.

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;


// USAGE
// One request's token counts, as the API reported them. Any of them may be null.
// CacheWriteInferred is true once UsageTotals has replaced a reported 0 cache write with what
// a later request read back; CacheWrite is then minihax's figure, not the API's.
//
public record Usage(long? Input, long? Cached, long? Output, long? Reasoning, long? Total,
                    long? CacheWrite = null, long? CacheWrite12h = null,
                    bool CacheWriteInferred = false) {
    // Calculated by minihax, not reported. Null if either count they come from is missing.
    public long? Uncached => Input - Cached;
    public long? NonReasoning => Output - Reasoning;


    // FROM RESPONSE
    // 5. Reads the "usage" object of "response", a completed response. Returns its counts;
    //    every count is null if there is none, and a missing or odd count is null too, so
    //    this does not throw.
    //
    public static Usage FromResponse(JsonNode response) {
        JsonNode usage = response?["usage"];
        JsonNode written = usage?["input_tokens_details"]?["cache_write_tokens_details"];
        return new Usage(
            Count(usage?["input_tokens"]),
            Count(usage?["input_tokens_details"]?["cached_tokens"]),
            Count(usage?["output_tokens"]),
            Count(usage?["output_tokens_details"]?["reasoning_tokens"]),
            Count(usage?["total_tokens"]),
            Count(usage?["input_tokens_details"]?["cache_write_tokens"]),
            Count(written?["ttl_12h_tokens"]));
    }


    // COUNT
    // Returns "node" as a count, or null if it is missing or not a number.
    //
    static long? Count(JsonNode node) {
        return node is JsonValue value && value.TryGetValue(out long count) ? count : null;
    }
}


// REQUEST STATS
// One request: the API's token counts, and what minihax measured itself, which is how long
// the request took from sending to the last byte and how many tool calls the reply asked for.
// Cost and Turn (which turn of the conversation it belongs to, from 1) are filled in by
// UsageTotals.Add.
//
public record RequestStats(Usage Usage, double Seconds, int ToolCalls, InvocationCost Cost = null,
                           int Turn = 0) {


    // DESCRIBE
    // Returns a one-line description of "requests", one request or several summed. For
    // example:
    //   API: input 6,378 (cached 4,096) · output 163 (reasoning 100) · total 6,541 |
    //   minihax: uncached input 2,282 · non-reasoning output 63 · 1.8 s · 1 tool call
    // Does not throw.
    //
    public static string Describe(IReadOnlyList<RequestStats> requests) {
        if(requests.Count == 0) return "no requests";

        int toolCalls = requests.Sum(request => request.ToolCalls);
        string described =
            $"API: input {Sum(requests, r => r.Usage.Input)} " +
            $"(cached {Sum(requests, r => r.Usage.Cached)}) · " +
            $"output {Sum(requests, r => r.Usage.Output)} " +
            $"(reasoning {Sum(requests, r => r.Usage.Reasoning)}) · " +
            $"total {Sum(requests, r => r.Usage.Total)} | " +
            $"minihax: uncached input {Sum(requests, r => r.Usage.Uncached)} · " +
            $"non-reasoning output {Sum(requests, r => r.Usage.NonReasoning)} · " +
            InferredWrites(requests) +
            $"{requests.Sum(request => request.Seconds):0.0} s · " +
            $"{toolCalls} tool call{(toolCalls == 1 ? "" : "s")}";
        return (requests.Count==1) ? described : $"{requests.Count} requests · {described}";
    }


    // DESCRIBE LINES
    // Returns the same figures for "requests" as Describe, one to a line, for a log entry's
    // detail. For example:
    //   API input: 6,378 (cached 4,096)
    //   API output: 163 (reasoning 100)
    //   API total: 6,541
    //   minihax uncached input: 2,282
    //   minihax non-reasoning output: 63
    //   Time: 1.8 s
    //   Tool calls: 1
    // Does not throw.
    //
    public static string DescribeLines(IReadOnlyList<RequestStats> requests) {
        if(requests.Count == 0) return "No requests";

        List<RequestStats> inferred =
            requests.Where(request => request.Usage.CacheWriteInferred).ToList();

        var lines = new List<string>();

        if(requests.Count > 1) lines.Add($"Requests: {requests.Count}");

        lines.Add($"API input: {Sum(requests, r => r.Usage.Input)} " +
                  $"(cached {Sum(requests, r => r.Usage.Cached)})");

        lines.Add($"API output: {Sum(requests, r => r.Usage.Output)} " +
                  $"(reasoning {Sum(requests, r => r.Usage.Reasoning)})");

        lines.Add($"API total: {Sum(requests, r => r.Usage.Total)}");

        lines.Add($"minihax uncached input: {Sum(requests, r => r.Usage.Uncached)}");

        lines.Add($"minihax non-reasoning output: {Sum(requests, r => r.Usage.NonReasoning)}");

        if(inferred.Count > 0) {
            lines.Add("minihax inferred cache writes: " +
                      $"{inferred.Sum(r => r.Usage.CacheWrite.Value):N0}");
        }

        lines.Add($"Time: {requests.Sum(request => request.Seconds):0.0} s");

        lines.Add($"Tool calls: {requests.Sum(request => request.ToolCalls)}");

        return string.Join("\n", lines);
    }


    // INFERRED WRITES
    // Returns the cache writes inferred for "requests" as part of a Describe line, such as
    // "inferred cache writes 19,072 · ", or "" if no request has an inferred write.
    //
    static string InferredWrites(IReadOnlyList<RequestStats> requests) {
        List<RequestStats> inferred =
            requests.Where(request => request.Usage.CacheWriteInferred).ToList();
        return (inferred.Count==0) ?
                    "" :
                    $"inferred cache writes {inferred.Sum(r => r.Usage.CacheWrite.Value):N0} · ";
    }


    // TOTAL TOKENS
    // Returns the total tokens of "requests", for a status bar: "6,541", or "n/a".
    //
    public static string TotalTokens(IReadOnlyList<RequestStats> requests) {
        return Sum(requests, r => r.Usage.Total);
    }


    // SUM
    // Returns "count", one count of a request, summed over those of "requests" that reported
    // it, as text, or "n/a" if none did. If only some did, says how many, because a sum of
    // what is known is not the total.
    //
    static string Sum(IReadOnlyList<RequestStats> requests,
                      System.Func<RequestStats, long?> count) {
        List<long> reported = requests.Select(count).Where(value => value is not null)
                                      .Select(value => value.Value).ToList();
        if(reported.Count == 0) return "n/a";

        string sum = reported.Sum().ToString("N0");

        return (reported.Count==requests.Count) ?
              sum : $"{sum} from {reported.Count} of {requests.Count} requests";
    }
}


// USAGE TOTALS
// The requests of one conversation, and where the current turn's requests begin. The agent
// adds one RequestStats per request and starts a new turn with each prompt; Clear forgets
// them. Each request is priced as it is added, and keeps that price: reloading the price list
// changes only what later requests cost. The one change to an earlier request is an inferred
// cache write (see the top of this file), and it is priced at the rates the request was
// priced at.
//
public class UsageTotals {
    List<RequestStats> requests = new List<RequestStats>();
    List<ModelPrice> pricedAt = new List<ModelPrice>(); // pricedAt[i] priced requests[i]
    int turnStart;
    int turns; // how many turns have started, so the current turn's number

    public PriceList Prices { get; } = new PriceList();

    // Copies, so a front end can read them while the loop goes on adding.
    public IReadOnlyList<RequestStats> Turn => requests.Skip(turnStart).ToList();
    public IReadOnlyList<RequestStats> Conversation => requests.ToList();

    // The current turn's number, from 1; 0 before the first prompt and after Clear.
    public int TurnNumber => turns;


    // START TURN
    // 3. Starts a new turn, as a prompt is appended: the requests that follow belong to it.
    //
    public void StartTurn() {
        turnStart = requests.Count;
        turns++;
    }


    // ADD
    // 5. Prices "request" at the price of "model", the model it was made with, and keeps it
    //    as part of the current turn. Returns the cache write this request showed the
    //    previous request made, or null if it inferred none. Does not throw; an unpriced
    //    model only leaves the cost unknown.
    //
    public long? Add(RequestStats request, string model) {
        long? inferred = InferCacheWrite(request.Usage);
        ModelPrice price = Prices.Find(model);
        requests.Add(request with { Cost = InvocationCost.Of(request.Usage, price), Turn = turns });
        pricedAt.Add(price);
        return inferred;
    }


    // INFER CACHE WRITE
    // If the previous request reported writing nothing to the cache, but "next", the usage of
    // the request after it, reads more from it than that one did, the difference is what the
    // previous one wrote. It cannot have written more than it did not read itself. Updates
    // the previous request, and its cost, with that figure. Returns it, or null if none could
    // be inferred. Nothing is inferred if the previous request did not report its cache writes
    // at all: only a reported 0 is taken to mean the API missed them. Nor is anything inferred
    // if either request did not report what it read, or the next one read the same or less,
    // as when the cache entry expired.
    //
    long? InferCacheWrite(Usage next) {
        if(requests.Count == 0) return null;

        RequestStats prev = requests[^1];
        Usage usage = prev.Usage;

        long? written = next.Cached - usage.Cached; // null if either was not reported
        if(   usage.CacheWrite != 0
           || usage.CacheWriteInferred
           || usage.Uncached is null
           || written is null || written <= 0) return null;

        written = System.Math.Min(written.Value, usage.Uncached.Value);

        Usage inferred = usage with {CacheWrite=written, CacheWriteInferred=true};
        requests[^1] = prev with {Usage=inferred, Cost=InvocationCost.Of(inferred, pricedAt[^1])};

        return written;
    }


    // CLEAR
    // Forgets every request and turn, for a new conversation. The price list stays.
    //
    public void Clear() {
        requests  = new List<RequestStats>();
        pricedAt  = new List<ModelPrice>();
        turnStart = 0;
        turns     = 0;
    }
}
