// SPDX-License-Identifier: MIT
//
// Which model the agent uses, how that model reasons and how long its answers are.
// These are the settings each request is made with, the endpoint's model catalog the effort is
// checked against, and the "reasoning" and "text" parts of a request built from them.
// The agent holds one of these as Agent.Settings; the loop in Agent.cs asks it for the reasoning
// and text objects to send (step 4) and for what to log about the reply (step 5).
//
// Reasoning effort says how hard the model thinks before it answers. A reasoning summary is
// readable text the server writes about that thinking. docs/reasoning.md explains both.
// Verbosity says how long the final answers are: a hint about how many words to use, not a
// limit on tokens, and it does not change how hard the model thinks.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;


// MODEL SETTINGS
// The model, its reasoning settings and its verbosity, kept together with the catalog that
// says which efforts the model accepts, so that a request never asks for an effort the model
// would refuse. The catalog does not say which summaries or verbosities a model accepts, so
// those are left for the API to refuse.
//
public class ModelSettings {
    const string StandardModel = "gpt-6-luna"; // override with MINIHAX_MODEL

    // What a new agent asks for: medium reasoning effort, a summary of the reasoning written
    // automatically at whatever length the server picks, and short final answers (the API's
    // own default verbosity is medium). Both front ends start here.
    public const string DefaultEffort = "medium";
    public const string DefaultSummary = "auto";
    public const string DefaultVerbosity = "low";

    // Every reasoning effort the Responses API knows, from least thinking to most. A model
    // accepts only some of them; its entry in the endpoint's catalog says which (Models.cs).
    public static readonly IReadOnlyList<string> EffortValues =
        new[] { "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra" };

    // Every reasoning summary setting. The catalog does not say which models accept them.
    public static readonly IReadOnlyList<string> SummaryValues =
        new[] { "auto", "concise", "detailed" };

    // Every verbosity, from the shortest answers to the longest. The catalog does not say
    // which models accept them, so all are offered.
    public static readonly IReadOnlyList<string> VerbosityValues =
        new[] { "low", "medium", "high" };

    readonly Logger log; // the agent's log callback


    // CONSTRUCTOR
    // Starts with minihax's defaults, then fetches the endpoint's model catalog with "codex",
    // the agent's login. That is a web request, made once, here. Every change is logged to
    // "log". A catalog that cannot be had is only logged, so this does not throw for it.
    //
    public ModelSettings(Logger log, CodexClient codex) {
        this.log = log;
        DefaultModel = Environment.GetEnvironmentVariable("MINIHAX_MODEL") ?? StandardModel;
        Model = DefaultModel;
        Discover(codex);
    }

    // The model a new agent uses: MINIHAX_MODEL if it is set, otherwise gpt-6-luna.
    public string DefaultModel { get; }

    // The settings each request is made with. Effort null means the request leaves effort
    // out, so the model uses its own default. Summary null means it asks for no summary.
    // Verbosity null means the request leaves it out, so the API's default applies. Change
    // the model with Agent.SetModel, which also needs a new conversation.
    public string Model { get; private set; }
    public string Effort { get; private set; } = DefaultEffort;
    public string Summary { get; private set; } = DefaultSummary;
    public string Verbosity { get; private set; } = DefaultVerbosity;

    // Why the effort was last changed by minihax rather than by you, or null. Set when a new
    // model, or a newly fetched catalog, does not accept the effort that was chosen.
    public string EffortNote { get; private set; }

    // The endpoint's model catalog, which the constructor fetches, or null if it could not be had.
    public IReadOnlyList<ModelInfo> AvailableModels { get; private set; }

    // The catalog's entry for the current model, or null if it has none.
    public ModelInfo ModelInfo => Models.Find(AvailableModels, Model);

    // The settings asked for, as the log shows them: "effort medium, summary auto, verbosity low".
    public string Requested =>
        $"effort {Effort ?? "(left out)"}, summary {Summary ?? "(left out)"}, " +
        $"verbosity {Verbosity ?? "(left out)"}";


    // SET MODEL
    // Switches to the model "id", and leaves effort out if the new model does not accept it.
    // Called by Agent.SetModel, once it has checked that there is no conversation. Any id is
    // accepted; the endpoint says whether it knows it on the next request. Does not throw.
    //
    public void SetModel(string id) {
        Model = id;
        log($"Model set to {id}" + (ModelInfo is null
                ? "; the endpoint's catalog does not describe it, so only the default efforts " +
                  "are offered"
                : $"; it accepts effort {string.Join(", ", ModelInfo.Efforts)}"));
        CheckEffort();
    }


    // IS EFFORT ALLOWED
    // Returns true if a request may ask for "effort" with the current model. Leaving effort
    // out (null) always may, and so may minihax's default for a model the catalog does not
    // describe. Otherwise the catalog must list the effort for this model. Does not throw.
    //
    public bool IsEffortAllowed(string effort) {
        if(effort is null) return true;
        ModelInfo info = ModelInfo;
        return (info is null) ? effort==DefaultEffort : info.Efforts.Contains(effort);
    }


    // SET EFFORT
    // Chooses "effort", the reasoning effort for the next request, or null to leave it out.
    // Throws if "effort" is not a reasoning effort at all, or if the current model does not
    // accept it: it refuses rather than sending something else instead.
    //
    public void SetEffort(string effort) {
        if(effort is not null && !EffortValues.Contains(effort)) {
            throw new ArgumentException(
                $"{effort} is not a reasoning effort. They are: " +
                $"{string.Join(", ", EffortValues)}.");
        }
        if(!IsEffortAllowed(effort)) {
            throw new ArgumentException(ModelInfo is null
                ? $"The catalog does not describe {Model}, so only {DefaultEffort} or the " +
                  "model's default can be asked for."
                : $"{Model} accepts effort {string.Join(", ", ModelInfo.Efforts)}, not {effort}.");
        }
        Effort = effort;
        EffortNote = null;
        log($"Reasoning effort set to {effort ?? "the model's default (left out)"}; it applies " +
            "from the next request");
    }


    // SET SUMMARY
    // Chooses "summary", the reasoning summary setting for the next request, or null to ask
    // for none. Throws if "summary" is not a summary setting.
    //
    public void SetSummary(string summary) {
        if(summary is not null && !SummaryValues.Contains(summary)) {
            throw new ArgumentException(
                $"{summary} is not a summary setting. They are: " +
                $"{string.Join(", ", SummaryValues)}.");
        }
        Summary = summary;
        log($"Reasoning summary set to {summary ?? "none (left out)"}; it applies from the next " +
            "request");
    }


    // SET VERBOSITY
    // Chooses "verbosity", how long the model's final answers are, for the next request, or
    // null to leave it out so the API's default applies. Throws if "verbosity" is not a
    // verbosity.
    //
    public void SetVerbosity(string verbosity) {
        if(verbosity is not null && !VerbosityValues.Contains(verbosity)) {
            throw new ArgumentException(
                $"{verbosity} is not a verbosity. They are: " +
                $"{string.Join(", ", VerbosityValues)}.");
        }
        Verbosity = verbosity;
        log($"Verbosity set to {verbosity ?? "the API's default (left out)"}; it applies from " +
            "the next request");
    }


    // DISCOVER
    // Fetches the endpoint's model catalog (see Models.cs) with "codex" and uses it. The
    // constructor calls this. minihax works without a catalog, offering only the default
    // efforts, so a failure is only logged, and AvailableModels stays null. Does not throw
    // for a catalog that cannot be had.
    //
    void Discover(CodexClient codex) {
        try {
            Fetch(codex);
        } catch(InvalidOperationException ex) {
            log($"Models: no catalog, so only the default efforts are offered: {ex.Message}");
        }
    }


    // FETCH
    // Discover's work: gets the catalog with "codex" and uses it. Each failure is logged with
    // its detail where it happens, then thrown for Discover to sum up. So this throws if the
    // request fails, the endpoint refuses it, or the reply is not a catalog.
    //
    void Fetch(CodexClient codex) {
        string url = codex.ModelsUrl;
        string body;
        int status;
        try {
            body = codex.GetModels(out status);
        } catch(Exception ex) when(ex is HttpRequestException ||
                                   ex is OperationCanceledException) {
            log($"Models: GET {url} failed: {ex.Message}", ex.ToString());
            throw new InvalidOperationException($"Could not list the models: {ex.Message}");
        }

        // The body as it came: the catalog is large, and indenting it would make it larger.
        // The entry after this one lists what minihax read from it.
        log($"Models: GET {url}: HTTP {status}, {body.Length:N0} chars", body);
        if(status != 200) {
            throw new InvalidOperationException(status == 401
                ? CodexClient.LoginExpired
                : $"Could not list the models (HTTP {status}). The log has the reply.");
        }

        UseCatalog(body);
    }


    // USE CATALOG
    // Reads "body", a fetched catalog, keeps it as AvailableModels and logs what it holds.
    // Then leaves effort out if the current model does not accept it. Throws if the text is
    // not a catalog.
    //
    void UseCatalog(string body) {
        List<ModelInfo> models;
        try {
            models = Models.Parse(body);
        } catch(Exception ex) when(ex is JsonException || ex is FormatException ||
                                   ex is InvalidOperationException) {
            log($"Models: the reply is not a model catalog: {ex.Message}", ex.ToString());
            throw new InvalidOperationException($"Could not read the model list: {ex.Message}");
        }

        AvailableModels = models;

        int listed = models.Count(m => m.Listed);

        log($"Models: {models.Count} in the catalog ({listed} marked visible, " +
            $"{models.Count - listed} marked hidden)",
            string.Join("\n", models.Select(m =>
                $"{m.Id}{(m.Listed ? "" : " (hidden)")}: effort " +
                $"{string.Join(", ", m.Efforts)}; default {m.DefaultEffort ?? "not given"}")));
        if(ModelInfo is null) {
            log($"Models: {Model} is not in the catalog, so only the default efforts are " +
                "offered for it");
        }
        CheckEffort();
    }


    // CHECK EFFORT
    // After the model or the catalog changes: if the current model does not accept the chosen
    // effort, leave effort out instead, and say so in the log and EffortNote. Sending it would
    // only fail.
    //
    void CheckEffort() {
        if(IsEffortAllowed(Effort)) return;
        EffortNote = $"{Model} does not accept {Effort}";
        log($"Reasoning effort {Effort} is not one {Model} accepts, so requests now leave " +
            "effort out and the model uses its own default");
        Effort = null;
    }


    // REASONING
    // 4. Returns the "reasoning" object a request sends: how hard the model thinks, and
    //    whether it writes a readable summary of that thinking. A setting left at the model's
    //    default is left out, so the server picks; with both left out there is no object at
    //    all, and this returns null.
    //
    public JsonObject Reasoning() {
        var reasoning = new JsonObject();
        if(Effort is not null) reasoning["effort"] = Effort;
        if(Summary is not null) reasoning["summary"] = Summary;
        return (reasoning.Count > 0) ? reasoning : null;
    }


    // TEXT
    // 4. Returns the "text" object a request sends: how long the final answers are. Verbosity
    //    is a hint, not a limit on tokens, and does not change how hard the model reasons.
    //    Left out, there is no object at all, and this returns null.
    //
    public JsonObject Text() {
        return (Verbosity is null) ? null : new JsonObject {["verbosity"]=Verbosity};
    }


    // COMPARE
    // 5. Returns what was asked for and what "response" says the server used, side by side,
    //    for step 5's log. They can differ, as when effort was left out and the model chose
    //    its own. Does not throw.
    //
    public string Compare(JsonNode response) {
        JsonNode reported = response["reasoning"];
        return $"asked for {Requested}; the API reports effort {Field(reported, "effort")}, " +
               $"summary {Field(reported, "summary")}, " +
               $"verbosity {Field(response["text"], "verbosity")}";
    }


    // FIELD
    // Returns the field "name" of "settings", the response's "reasoning" or "text" object, as
    // text: "null" if the server sent null, and "n/a" if it sent no such field.
    //
    static string Field(JsonNode settings, string name) {
        if(settings is not JsonObject fields || !fields.ContainsKey(name)) return "n/a";
        return fields[name]?.ToString() ?? "null";
    }


    // REASONING SUMMARY
    // Returns the readable summary of "item", a reasoning item: the text of its "summary_text"
    // parts, joined by blank lines, or "" if it has none. A summary is written for people by
    // the server from the model's reasoning. It is not the reasoning itself, which stays
    // encrypted. Does not throw.
    //
    public static string ReasoningSummary(JsonNode item) {
        if(item?["summary"] is not JsonArray parts) return "";
        return string.Join("\n\n", parts
            .Where(part => (string)part?["type"] == "summary_text")
            .Select(part => (string)part["text"]));
    }


    // DESCRIBE ITEM
    // 5. Returns the type of "item", an output item, and for reasoning what it holds, for
    //    step 5's log. Does not throw.
    //
    public static string DescribeItem(JsonObject item) {
        string type = (string)item["type"];
        if(type != "reasoning") return type;
        string summary = ReasoningSummary(item);
        string encrypted = (string)item["encrypted_content"] ?? "";
        string summarySize = (summary.Length == 0) ? "none" : $"{summary.Length:N0} chars";
        return $"reasoning (summary {summarySize}; " +
               $"encrypted content {encrypted.Length:N0} chars)";
    }
}
