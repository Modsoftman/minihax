// SPDX-License-Identifier: MIT
//
// Model discovery: which models the endpoint offers, and which reasoning efforts each accepts.
//
// The public OpenAI Models API (GET https://api.openai.com/v1/models) needs an API key, and
// lists model ids without saying what each one can do. minihax has no API key: it uses the
// codex CLI's ChatGPT login. So it asks the place the codex CLI asks, the Codex backend's own
// catalog, GET https://chatgpt.com/backend-api/codex/models?client_version=..., with the same
// headers as every other request. That catalog is not publicly documented, but it does
// describe each model's reasoning efforts, so minihax keeps no table of its own. The agent
// fetches the catalog as it starts and ModelSettings keeps it; this file only reads it.
//
// The catalog has many more fields than these, most of them for the codex CLI's own features.
// It says nothing about reasoning summaries, so minihax offers every summary setting and lets
// the API refuse one it does not accept.
//
// Each entry also has base_instructions: the system prompt the codex CLI sends that model,
// some 18,000 to 28,000 characters written for the codex CLI's own tools. minihax can send it
// in place of its own guidance (the Model guidance part, Agent.cs).

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;


// MODEL INFO
// One model in the endpoint's catalog. Listed is false for the models the catalog marks
// "hide", which the codex CLI leaves out of its own model picker; they can still be chosen.
// Efforts are the reasoning effort values the catalog says the model accepts, and
// DefaultEffort the one it uses when a request leaves effort out (null if the catalog does
// not say). BaseInstructions is the model's own guidance, or null if the catalog has none.
// UpgradeTo is the model that replaces this one, and UpgradeNote what the catalog says about
// it, such as when this one retires; both are null for a model that is not being replaced.
//
public record ModelInfo(string Id, string DisplayName, string Description, bool Listed,
                        IReadOnlyList<string> Efforts, string DefaultEffort,
                        string BaseInstructions = null, string UpgradeTo = null,
                        string UpgradeNote = null);


// MODELS
// Reads the endpoint's model catalog, and finds a model in it.
//
public static class Models {
    // PARSE
    // Reads "json", the catalog's JSON: {"models": [{"slug": ..., "supported_reasoning_levels":
    // [{"effort": ...}], ...}]}. Returns one ModelInfo for each entry, in the catalog's order.
    // Entries without a slug are skipped, and every other field may be missing. Throws if the
    // text is not JSON or has no "models".
    //
    public static List<ModelInfo> Parse(string json) {
        JsonArray models = JsonNode.Parse(json)?["models"]?.AsArray()
            ?? throw new System.FormatException("The reply has no \"models\" list.");

        var result = new List<ModelInfo>();

        foreach(JsonNode model in models) {
            string id = (string)model?["slug"];
            if(string.IsNullOrEmpty(id)) continue;

            var efforts = new List<string>();

            foreach( JsonNode level in
                model["supported_reasoning_levels"]?.AsArray() ?? new JsonArray() )
            {
                string effort = (string)level?["effort"];
                if(effort is not null) efforts.Add(effort);
            }

            string instructions = (string)model["base_instructions"];
            string note         = (string)model["upgrade"]?["migration_markdown"];
            result.Add(new ModelInfo(
                id,
                (string)model["display_name"] ?? id,
                (string)model["description"] ?? "",
                (string)model["visibility"] != "hide",
                efforts,
                (string)model["default_reasoning_level"],
                string.IsNullOrWhiteSpace(instructions) ? null : instructions,
                (string)model["upgrade"]?["model"],
                string.IsNullOrWhiteSpace(note) ? null : note.Trim()));
        }

        return result;
    }


    // FIND
    // Returns the entry in "catalog" for the model "id", or null if the catalog has none, or
    // if "catalog" is null because discovery has not run or failed. Does not throw.
    //
    public static ModelInfo Find(IReadOnlyList<ModelInfo> catalog, string id) {
        return catalog?.FirstOrDefault(model => model.Id == id);
    }
}
