// SPDX-License-Identifier: MIT
//
// The price list: what each model's tokens cost, read from pricing.json, which sits next to
// the program and is edited by hand. The prices are data and live only in that file; what is
// done with them is in Cost.cs. Nothing here fetches anything from the network.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;


// PRICE TIER
// The rates, in US dollars per million tokens, for requests whose input is more than
// AboveInputTokens long (0 for the base tier). A null rate is unknown, never free.
//
public record PriceTier(long AboveInputTokens, decimal? Input, decimal? CachedInput,
                        decimal? CacheWrite30m, decimal? CacheWrite12h, decimal? Output);


// MODEL PRICE
// One model's entry: when its price took effect, anything to know about it, and its tiers.
//
public record ModelPrice(string Effective, string Note, IReadOnlyList<PriceTier> Tiers) {


    // TIER FOR
    // Returns the tier that prices a whole request with "input" tokens of input, or null if
    // that cannot be told: there is no tier for it, or "input" is null, the length unknown,
    // and the price depends on it. Does not throw.
    //
    public PriceTier TierFor(long? input) {
        if(input == null) {
            return Tiers.Count == 1 && Tiers[0].AboveInputTokens == 0 ? Tiers[0] : null;
        }
        return Tiers
            .Where(tier => tier.AboveInputTokens == 0 || input > tier.AboveInputTokens)
            .MaxBy(tier => tier.AboveInputTokens);
    }
}


// PRICE FILE
// The whole of pricing.json.
//
public record PriceFile(string Verified, IReadOnlyList<string> Sources,
                        IReadOnlyDictionary<string, ModelPrice> Models);


// PRICE LIST
// The prices currently loaded. The agent's usage totals hold one (agent.Stats.Prices) and
// price each request with it as the request completes.
//
public class PriceList {
    // Comments and trailing commas make the file easier to edit by hand. A misspelled name is
    // an error, because otherwise its rate would silently count as missing.
    static readonly JsonSerializerOptions Options = new JsonSerializerOptions {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    PriceFile file; // null until a load has succeeded


    // CONSTRUCTOR
    // Loads pricing.json from beside the program.
    //
    public PriceList(): this(Path.Combine(AppContext.BaseDirectory, "pricing.json")) {
    }


    // CONSTRUCTOR
    // Loads the price list at "path"; the tests pass their own. A file that cannot be used
    // does not throw: Error says why, and every cost is unknown.
    //
    public PriceList(string path) {
        FilePath = path;
        Reload();
    }

    public string FilePath { get; set; }

    // Why the last load failed, or null if it worked.
    public string Error { get; private set; }


    // RELOAD
    // Reads the file at FilePath again, so prices edited by hand take effect without a
    // restart. Returns true if it worked. If the file cannot be used, returns false, says why
    // in Error and keeps the prices loaded before, rather than throwing.
    //
    public bool Reload() {
        try {
            PriceFile read =
                JsonSerializer.Deserialize<PriceFile>(File.ReadAllText(FilePath), Options);
            if(read?.Models == null ||
               read.Models.Values.Any(model => model?.Tiers == null ||
                                               model.Tiers.Any(Invalid))) {
                throw new JsonException(
                    "It needs \"models\", each with \"tiers\" whose rates are not negative.");
            }
            file = read;
            Error = null;
        } catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException ||
                                   ex is JsonException) {
            Error = $"Could not load {FilePath}: {ex.Message}";
        }
        return Error == null;
    }


    // INVALID
    // Returns true if "tier" is missing or has a negative rate or threshold, which can only
    // be a mistake in the file.
    //
    static bool Invalid(PriceTier tier) {
        return tier == null || tier.AboveInputTokens < 0 || tier.Input < 0 ||
               tier.CachedInput < 0 || tier.CacheWrite30m < 0 || tier.CacheWrite12h < 0 ||
               tier.Output < 0;
    }


    // FIND
    // Returns the entry for the model "model", or null if the list has none or none is
    // loaded. Ids must match exactly: a price is never guessed from a similar name. Does not
    // throw.
    //
    public ModelPrice Find(string model) {
        return file != null && model != null && file.Models.TryGetValue(model, out ModelPrice p)
            ? p
            : null;
    }


    // DESCRIBE
    // Returns the loaded prices as text, for a front end to show: where they came from, any
    // error, and each model's tiers. Does not throw.
    //
    public string Describe() {
        var text = new StringBuilder($"File: {FilePath}\n");
        if(Error != null) {
            text.Append($"{Error}\n");
        }
        if(file == null) {
            return text.Append("No prices are loaded, so every cost is unknown.\n").ToString();
        }
        text.Append($"Prices verified: {file.Verified ?? "not given"}\n");
        foreach(string source in file.Sources ?? new string[0]) {
            text.Append($"Source: {source}\n");
        }
        text.Append("All rates are US dollars per million tokens.\n");
        foreach((string id, ModelPrice model) in file.Models) {
            text.Append($"\n{id}   effective {model.Effective ?? "date not given"}\n");
            if(model.Note != null) {
                text.Append($"  {model.Note}\n");
            }
            foreach(PriceTier tier in model.Tiers) {
                string when = tier.AboveInputTokens == 0
                    ? "base rates"
                    : $"input over {tier.AboveInputTokens:N0} tokens (whole request)";
                text.Append(
                    $"  {when}:\n" +
                    $"    input {Rate(tier.Input)} · cached input {Rate(tier.CachedInput)} · " +
                    $"output {Rate(tier.Output)}\n" +
                    $"    cache write, 30 min {Rate(tier.CacheWrite30m)} · " +
                    $"cache write, 12 h {Rate(tier.CacheWrite12h)}\n");
            }
        }
        return text.ToString();
    }


    // RATE
    // Returns "rate" as text, such as "0.125", or "not listed" if it is null.
    //
    public static string Rate(decimal? rate) {
        return rate?.ToString("0.00####") ?? "not listed";
    }
}
