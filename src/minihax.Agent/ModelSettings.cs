// SPDX-License-Identifier: MIT
//
// Which model the agent uses, and how that model reasons: the settings each request is made
// with, the endpoint's model catalog they are checked against, and the "reasoning" part of a
// request built from them. The agent holds one of these as Agent.Settings; the loop in Agent.cs
// asks it for the reasoning object to send (step 4) and for what to log about the reply
// (step 5).
//
// Reasoning effort says how hard the model thinks before it answers. A reasoning summary is
// readable text the server writes about that thinking. docs/reasoning.md explains both.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

public class ModelSettings {
    const string StandardModel = "gpt-6-luna"; // override with MINIHAX_MODEL

    // What a new agent asks for: medium reasoning effort, and a summary of the reasoning
    // written automatically at whatever length the server picks. Both front ends start here.
    public const string DefaultEffort = "medium";
    public const string DefaultSummary = "auto";

    // Every reasoning effort the Responses API knows, from least thinking to most. A model
    // accepts only some of them; its entry in the endpoint's catalog says which (Models.cs).
    public static readonly IReadOnlyList<string> EffortValues =
        new[] { "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra" };

    // Every reasoning summary setting. The catalog does not say which models accept them.
    public static readonly IReadOnlyList<string> SummaryValues =
        new[] { "auto", "concise", "detailed" };

    readonly Logger log; // the agent's log callback

    // Starts with minihax's defaults, then fetches the endpoint's model catalog with codex,
    // the agent's login. That is a web request, made once, here.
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
    // Change the model with Agent.SetModel, which also needs a new conversation.
    public string Model { get; private set; }
    public string Effort { get; private set; } = DefaultEffort;
    public string Summary { get; private set; } = DefaultSummary;

    // Why the effort was last changed by minihax rather than by you, or null. Set when a new
    // model, or a newly fetched catalog, does not accept the effort that was chosen.
    public string EffortNote { get; private set; }

    // The endpoint's model catalog, which the constructor fetches, or null if it could not be
    // had.
    public IReadOnlyList<ModelInfo> AvailableModels { get; private set; }

    // The catalog's entry for the current model, or null if it has none.
    public ModelInfo ModelInfo => Models.Find(AvailableModels, Model);

    // The settings asked for, as the log shows them: "effort medium, summary auto".
    public string Requested =>
        $"effort {Effort ?? "(left out)"}, summary {Summary ?? "(left out)"}";

    // Called by Agent.SetModel, once it has checked that there is no conversation. Any id is
    // accepted; the endpoint says whether it knows it on the next request.
    public void SetModel(string id) {
        Model = id;
        log($"Model set to {id}" + (ModelInfo == null
                ? "; the endpoint's catalog does not describe it, so only the default efforts " +
                  "are offered"
                : $"; it accepts effort {string.Join(", ", ModelInfo.Efforts)}"));
        CheckEffort();
    }

    // Whether a request may ask for this effort with the current model. Leaving effort out
    // (null) always may, and so may minihax's default for a model the catalog does not
    // describe. Otherwise the catalog must list the effort for this model.
    public bool IsEffortAllowed(string effort) {
        if(effort == null) {
            return true;
        }
        ModelInfo info = ModelInfo;
        return info == null ? effort == DefaultEffort : info.Efforts.Contains(effort);
    }

    // Choose the reasoning effort for the next request, or null to leave it out. Refuses one
    // the current model does not accept, rather than sending something else instead.
    public void SetEffort(string effort) {
        if(effort != null && !EffortValues.Contains(effort)) {
            throw new ArgumentException(
                $"{effort} is not a reasoning effort. They are: " +
                $"{string.Join(", ", EffortValues)}.");
        }
        if(!IsEffortAllowed(effort)) {
            throw new ArgumentException(ModelInfo == null
                ? $"The catalog does not describe {Model}, so only {DefaultEffort} or the " +
                  "model's default can be asked for."
                : $"{Model} accepts effort {string.Join(", ", ModelInfo.Efforts)}, not {effort}.");
        }
        Effort = effort;
        EffortNote = null;
        log($"Reasoning effort set to {effort ?? "the model's default (left out)"}; it applies " +
            "from the next request");
    }

    // Choose the reasoning summary for the next request, or null to ask for none.
    public void SetSummary(string summary) {
        if(summary != null && !SummaryValues.Contains(summary)) {
            throw new ArgumentException(
                $"{summary} is not a summary setting. They are: " +
                $"{string.Join(", ", SummaryValues)}.");
        }
        Summary = summary;
        log($"Reasoning summary set to {summary ?? "none (left out)"}; it applies from the next " +
            "request");
    }

    // Fetches the endpoint's model catalog (see Models.cs) and uses it. The constructor calls
    // this. minihax works without a catalog, offering only the default efforts, so a failure
    // is only logged, and AvailableModels stays null.
    void Discover(CodexClient codex) {
        try {
            Fetch(codex);
        } catch(InvalidOperationException ex) {
            log($"Models: no catalog, so only the default efforts are offered: {ex.Message}");
        }
    }

    // Discover's work. Each failure is logged with its detail where it happens, then thrown
    // for Discover to sum up.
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

    // Reads a fetched catalog and keeps it. Throws if the text is not a catalog.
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
        log($"Models: {models.Count} in the catalog, {models.Count(m => m.Listed)} listed",
            string.Join("\n", models.Select(m =>
                $"{m.Id}{(m.Listed ? "" : " (hidden)")}: effort " +
                $"{string.Join(", ", m.Efforts)}; default {m.DefaultEffort ?? "not given"}")));
        if(ModelInfo == null) {
            log($"Models: {Model} is not in the catalog, so only the default efforts are " +
                "offered for it");
        }
        CheckEffort();
    }

    // After the model or the catalog changes: if the current model does not accept the chosen
    // effort, leave effort out instead, and say so. Sending it would only fail.
    void CheckEffort() {
        if(IsEffortAllowed(Effort)) {
            return;
        }
        EffortNote = $"{Model} does not accept {Effort}";
        log($"Reasoning effort {Effort} is not one {Model} accepts, so requests now leave " +
            "effort out and the model uses its own default");
        Effort = null;
    }

    // The "reasoning" object a request sends: how hard the model thinks, and whether it writes
    // a readable summary of that thinking. A setting left at the model's default is left out,
    // so the server picks; with both left out there is no object at all, and this is null.
    public JsonObject Reasoning() {
        var reasoning = new JsonObject();
        if(Effort != null) {
            reasoning["effort"] = Effort;
        }
        if(Summary != null) {
            reasoning["summary"] = Summary;
        }
        return reasoning.Count > 0 ? reasoning : null;
    }

    // What was asked for and what the server says it used, side by side, for step 5's log.
    // They can differ, as when effort was left out and the model chose its own.
    public string Compare(JsonNode response) {
        JsonNode reported = response["reasoning"];
        return $"asked for {Requested}; the API reports effort {Field(reported, "effort")}, " +
               $"summary {Field(reported, "summary")}";
    }

    // A field of the response's "reasoning" object as text: "null" if the server sent null,
    // and "n/a" if it sent no such field.
    static string Field(JsonNode reasoning, string name) {
        if(reasoning is not JsonObject fields || !fields.ContainsKey(name)) {
            return "n/a";
        }
        return fields[name]?.ToString() ?? "null";
    }

    // The readable summary of a reasoning item: the text of its "summary_text" parts, joined
    // by blank lines, or "" if it has none. A summary is written for people by the server
    // from the model's reasoning. It is not the reasoning itself, which stays encrypted.
    public static string ReasoningSummary(JsonNode item) {
        if(item?["summary"] is not JsonArray parts) {
            return "";
        }
        return string.Join("\n\n", parts
            .Where(part => (string)part?["type"] == "summary_text")
            .Select(part => (string)part["text"]));
    }

    // An output item's type, and for reasoning what it holds, for step 5's log.
    public static string DescribeItem(JsonObject item) {
        string type = (string)item["type"];
        if(type != "reasoning") {
            return type;
        }
        string summary = ReasoningSummary(item);
        string encrypted = (string)item["encrypted_content"] ?? "";
        string summarySize = summary.Length == 0 ? "none" : $"{summary.Length:N0} chars";
        return $"reasoning (summary {summarySize}; " +
               $"encrypted content {encrypted.Length:N0} chars)";
    }
}
