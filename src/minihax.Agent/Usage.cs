// SPDX-License-Identifier: MIT
//
// Token usage and timing, per request and summed over a turn or a conversation.
//
// The API reports the token counts in the "usage" object of each completed response:
//
//   input_tokens                           everything the model read: instructions, tools, input
//     input_tokens_details.cached_tokens   the part of input_tokens served from the prompt cache
//   output_tokens                          everything the model wrote, reasoning included
//     output_tokens_details.reasoning_tokens  the part of output_tokens spent on reasoning
//   total_tokens                           input_tokens + output_tokens
//
// Cached and reasoning tokens are parts of input and output, not extra to them, so they are
// never added to anything. minihax works out the other parts by subtraction: uncached input and
// non-reasoning output. Those two, the elapsed time and the number of tool calls are minihax's
// own figures, and the log labels them so, apart from the API's.
//
// A count the API did not report is null, never 0: "n/a" in the log, and left out of a sum.

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

// One request's token counts, as the API reported them. Any of them may be null.
public record Usage(long? Input, long? Cached, long? Output, long? Reasoning, long? Total)
{
    // Calculated by minihax, not reported. Null if either count they come from is missing.
    public long? Uncached => Input - Cached;
    public long? NonReasoning => Output - Reasoning;

    // Reads the "usage" object of a completed response. Every count is null if there is none.
    public static Usage FromResponse(JsonNode response)
    {
        JsonNode usage = response?["usage"];
        return new Usage(
            Count(usage?["input_tokens"]),
            Count(usage?["input_tokens_details"]?["cached_tokens"]),
            Count(usage?["output_tokens"]),
            Count(usage?["output_tokens_details"]?["reasoning_tokens"]),
            Count(usage?["total_tokens"]));
    }

    // A count, or null if it is missing or not a number.
    static long? Count(JsonNode node)
    {
        return node is JsonValue value && value.TryGetValue(out long count) ? count : null;
    }
}

// One request: the API's token counts, and what minihax measured itself, which is how long
// the request took from sending to the last byte and how many tool calls the reply asked for.
public record RequestStats(Usage Usage, double Seconds, int ToolCalls)
{
    // A one-line description of one request, or of several summed. For example:
    //   API: input 6,378 (cached 4,096) · output 163 (reasoning 100) · total 6,541 |
    //   minihax: uncached input 2,282 · non-reasoning output 63 · 1.8 s · 1 tool call
    public static string Describe(IReadOnlyList<RequestStats> requests)
    {
        if(requests.Count == 0) {
            return "no requests";
        }
        int toolCalls = requests.Sum(request => request.ToolCalls);
        string described =
            $"API: input {Sum(requests, r => r.Usage.Input)} " +
            $"(cached {Sum(requests, r => r.Usage.Cached)}) · " +
            $"output {Sum(requests, r => r.Usage.Output)} " +
            $"(reasoning {Sum(requests, r => r.Usage.Reasoning)}) · " +
            $"total {Sum(requests, r => r.Usage.Total)} | " +
            $"minihax: uncached input {Sum(requests, r => r.Usage.Uncached)} · " +
            $"non-reasoning output {Sum(requests, r => r.Usage.NonReasoning)} · " +
            $"{requests.Sum(request => request.Seconds):0.0} s · " +
            $"{toolCalls} tool call{(toolCalls == 1 ? "" : "s")}";
        return requests.Count == 1 ? described : $"{requests.Count} requests · {described}";
    }

    // The total tokens of these requests, for a status bar: "6,541", or "n/a".
    public static string TotalTokens(IReadOnlyList<RequestStats> requests)
    {
        return Sum(requests, r => r.Usage.Total);
    }

    // One count summed over the requests that reported it. If only some did, says how many,
    // because a sum of what is known is not the total.
    static string Sum(IReadOnlyList<RequestStats> requests,
                      System.Func<RequestStats, long?> count)
    {
        List<long> reported = requests.Select(count).Where(value => value != null)
                                      .Select(value => value.Value).ToList();
        if(reported.Count == 0) {
            return "n/a";
        }
        string sum = reported.Sum().ToString("N0");
        return reported.Count == requests.Count
            ? sum
            : $"{sum} from {reported.Count} of {requests.Count} requests";
    }
}

// One count summed over several requests and divided into one of its parts and the rest, such
// as input into cached and uncached, for drawing as a bar. A request that reported the count
// but not the part goes into Unsplit, because its part is unknown, not 0. Reported is how many
// requests reported the count at all; the others are in none of the sums.
public record TokenSplit(long Part, long Rest, long Unsplit, int Reported)
{
    public long Total => Part + Rest + Unsplit;

    public static TokenSplit Of(IReadOnlyList<RequestStats> requests,
                                System.Func<Usage, long?> total, System.Func<Usage, long?> part)
    {
        long parts = 0, rest = 0, unsplit = 0;
        int reported = 0;
        foreach(RequestStats request in requests) {
            long? whole = total(request.Usage);
            if(whole == null) {
                continue;
            }
            reported++;
            long? known = part(request.Usage);
            if(known == null) {
                unsplit += whole.Value;
            } else {
                parts += known.Value;
                rest += whole.Value - known.Value;
            }
        }
        return new TokenSplit(parts, rest, unsplit, reported);
    }
}

// The requests of one conversation, and where the current turn's requests begin. The agent
// adds one RequestStats per request and starts a new turn with each prompt; Clear forgets them.
public class UsageTotals
{
    List<RequestStats> requests = new List<RequestStats>();
    int turnStart;

    // Copies, so a front end can read them while the loop goes on adding.
    public IReadOnlyList<RequestStats> Turn => requests.Skip(turnStart).ToList();
    public IReadOnlyList<RequestStats> Conversation => requests.ToList();

    public void StartTurn()
    {
        turnStart = requests.Count;
    }

    public void Add(RequestStats request)
    {
        requests.Add(request);
    }

    public void Clear()
    {
        requests = new List<RequestStats>();
        turnStart = 0;
    }
}
