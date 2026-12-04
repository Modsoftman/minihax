// SPDX-License-Identifier: MIT
//
// Tests for choosing a model and its reasoning settings: reading the endpoint's model catalog
// (Models.cs), fetching it as the agent starts, which efforts a model is offered, and the
// "reasoning" part of the request each choice produces. The fake server answers everything,
// so nothing reaches the network.

using System;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using Xunit;

public class ModelsTests {
    // The catalog's order, ids, names, visibility, efforts and replacements are read as the
    // endpoint gives them, and fields minihax does not use are ignored.
    [Fact]
    public void Parse_ReadsEachModel() {
        var models = Models.Parse(Sse.Catalog());

        Assert.Equal(new[] { "gpt-6-sol", "gpt-6-luna", "gpt-hidden" }, models.Select(m => m.Id));
        ModelInfo luna = models[1];
        Assert.Equal("GPT-6-LUNA", luna.DisplayName);
        Assert.Equal("The gpt-6-luna model.", luna.Description);
        Assert.True(luna.Listed);
        Assert.Equal(new[] { "low", "medium", "high", "xhigh", "max" }, luna.Efforts);
        Assert.Equal("medium", luna.DefaultEffort);
        Assert.Contains("ultra", models[0].Efforts);
        Assert.False(models[2].Listed);
        Assert.Equal(Sse.ModelGuidanceFor("gpt-6-luna"), luna.BaseInstructions);
        Assert.Null(models[2].BaseInstructions);
        Assert.Null(luna.UpgradeTo);
        Assert.Null(luna.UpgradeNote);
        Assert.Equal("gpt-6-sol", models[2].UpgradeTo);
        Assert.Equal("Retires soon.\n\nSwitch to gpt-6-sol.", models[2].UpgradeNote);
    }

    // Every field but the id may be missing. A model with no efforts gets an empty list.
    [Fact]
    public void Parse_ToleratesMissingFields_AndSkipsEntriesWithoutAnId() {
        var models = Models.Parse("""{"models":[{"slug":"bare"},{"display_name":"no slug"}]}""");

        ModelInfo bare = Assert.Single(models);
        Assert.Equal("bare", bare.DisplayName);
        Assert.True(bare.Listed);
        Assert.Empty(bare.Efforts);
        Assert.Null(bare.DefaultEffort);
        Assert.Null(bare.BaseInstructions);
        Assert.Null(bare.UpgradeTo);
    }

    // The agent fetches the catalog as it starts: a GET next to the responses URL, with the
    // login's headers and the client version the endpoint filters its list by. It sends
    // nothing to a model.
    [Fact]
    public void NewAgent_GetsTheCatalogWithTheLogin() {
        using var t = new TestSetup();
        Agent agent = t.CreateAgent();

        RecordedRequest request = Assert.Single(t.Server.ModelRequests);
        Assert.StartsWith("https://chatgpt.com/backend-api/codex/models?client_version=",
                          request.Url);
        Assert.Equal("Bearer " + TestSetup.AccessToken, request.Headers["Authorization"]);
        Assert.Equal(TestSetup.AccountId, request.Headers["chatgpt-account-id"]);
        Assert.Empty(t.Server.Requests);
        Assert.Equal(3, agent.Settings.AvailableModels.Count);
        Assert.Equal("gpt-6-luna", agent.Settings.ModelInfo.Id);
        // The login never appears in the log.
        Assert.DoesNotContain(t.Log, entry => (entry.Summary + entry.Detail)
                                                 .Contains(TestSetup.AccessToken));
    }

    // A catalog that cannot be had at startup is logged, with why, and the agent starts and
    // works with its defaults. /models says there is no catalog.
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}", "HTTP 500")]
    [InlineData(HttpStatusCode.OK, "<html>", "Could not read")]
    public void CatalogFailure_LeavesTheAgentUsable(HttpStatusCode status, string body,
                                                    string expected) {
        using var t = new TestSetup();
        t.Server.ModelsStatus = status;
        t.Server.ModelsBody = body;
        t.Server.Reply(Sse.Message("Still here."));
        Agent agent = t.CreateAgent();

        Assert.Contains(t.Log, entry => entry.Summary.StartsWith("Models: no catalog") &&
                                        entry.Summary.Contains(expected));
        Assert.Null(agent.Settings.AvailableModels);
        Assert.StartsWith("The model catalog could not be had", Commands.Run(agent, "/models").Reply);
        Assert.Equal("Still here.\n", agent.Ask("Hi"));
        Assert.Equal("medium", (string)t.Server.Requests[0].Body["reasoning"]["effort"]);
    }

    // Without a catalog, or for a model the catalog does not describe, only the two defaults
    // are offered: minihax's medium, and leaving effort out.
    [Fact]
    public void UnknownModel_IsOfferedOnlyTheDefaultEfforts() {
        using var t = new TestSetup();
        Agent agent = t.CreateAgent();
        agent.SetModel("gpt-unknown");

        Assert.Equal(new[] { "medium" },
                     ModelSettings.EffortValues.Where(agent.Settings.IsEffortAllowed));
        Assert.True(agent.Settings.IsEffortAllowed(null));
        var error = Assert.Throws<ArgumentException>(() => agent.Settings.SetEffort("high"));
        Assert.Contains("does not describe", error.Message);
        Assert.Equal("medium", agent.Settings.Effort);
    }

    // Once the catalog is known, a model is offered exactly the efforts it lists.
    [Fact]
    public void KnownModel_IsOfferedTheEffortsTheCatalogLists() {
        using var t = new TestSetup();
        Agent agent = t.CreateAgent();

        Assert.Equal(new[] { "low", "medium", "high", "xhigh", "max" },
                     ModelSettings.EffortValues.Where(agent.Settings.IsEffortAllowed));
        agent.SetModel("gpt-6-sol");
        Assert.Contains("ultra", ModelSettings.EffortValues.Where(agent.Settings.IsEffortAllowed));
        agent.Settings.SetEffort("ultra");
        Assert.Equal("ultra", agent.Settings.Effort);
        Assert.Throws<ArgumentException>(() => agent.Settings.SetEffort("minimal"));
        Assert.Throws<ArgumentException>(() => agent.Settings.SetEffort("turbo"));
        Assert.Equal("ultra", agent.Settings.Effort);
    }

    // A model that does not accept the chosen effort gets none instead, and minihax says so:
    // it never sends a different effort than the one asked for.
    [Fact]
    public void ChangingToAModelWithoutTheEffort_LeavesEffortOut_AndSaysSo() {
        using var t = new TestSetup();
        Agent agent = t.CreateAgent();
        agent.SetModel("gpt-6-sol");
        agent.Settings.SetEffort("ultra");

        agent.SetModel("gpt-6-luna");

        Assert.Null(agent.Settings.Effort);
        Assert.Equal("gpt-6-luna does not accept ultra", agent.Settings.EffortNote);
        Assert.Contains(t.Log, entry => entry.Summary.StartsWith(
            "Reasoning effort ultra is not one gpt-6-luna accepts"));
    }

    // A new model needs a new conversation, and builds the system prompt again, because the
    // prompt names the model.
    [Fact]
    public void SetModel_RefusesDuringAConversation_AndRebuildsThePrompt() {
        using var t = new TestSetup();
        t.Server.Reply(Sse.Message("One.")).Reply(Sse.Message("Two."));
        Agent agent = t.CreateAgent();
        agent.Ask("First");

        var error = Assert.Throws<InvalidOperationException>(() => agent.SetModel("gpt-6-sol"));
        Assert.Contains("/clear", error.Message);
        agent.SetModel("gpt-6-luna"); // the same model changes nothing, so it is allowed
        agent.Clear();
        agent.SetModel("gpt-6-sol");
        agent.Ask("Second");

        Assert.Equal("gpt-6-sol", (string)t.Server.Requests[1].Body["model"]);
        Assert.Contains("- Model: gpt-6-sol", (string)t.Server.Requests[1].Body["instructions"]);
        Assert.Contains("- Model: gpt-6-sol", agent.Instructions);
    }

    // The "reasoning" part of each request follows the settings. A setting at the model's own
    // default is left out, and with both left out there is no "reasoning" at all. The
    // encrypted reasoning is asked for whatever the settings, because the loop needs it.
    [Theory]
    [InlineData("default", "default", """{"effort":"medium","summary":"auto"}""")]
    [InlineData("high", "detailed", """{"effort":"high","summary":"detailed"}""")]
    [InlineData("model", "off", null)]
    public void Request_CarriesTheChosenReasoningSettings(string effort, string summary,
                                                         string expected) {
        using var t = new TestSetup();
        t.Server.Reply(Sse.Message("ok"));
        Agent agent = t.CreateAgent();
        Commands.Run(agent, $"/effort {effort}");
        Commands.Run(agent, $"/summary {summary}");

        agent.Ask("Hi");

        JsonNode body = t.Server.Requests[0].Body;
        if(expected == null) {
            Assert.False(body.AsObject().ContainsKey("reasoning"));
        } else {
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), body["reasoning"]));
        }
        Assert.Equal("reasoning.encrypted_content", (string)body["include"][0]);
        Assert.False((bool)body["store"]);
    }

    // The log shows what was asked for and, apart from it, what the API says it used.
    [Fact]
    public void Log_ShowsRequestedAndReportedSettingsApart() {
        using var t = new TestSetup();
        t.Server.ReplyWith(new JsonObject {
            ["reasoning"] = new JsonObject { ["effort"] = "low", ["summary"] = null },
        }, Sse.Message("ok"));
        Agent agent = t.CreateAgent();
        agent.Settings.SetEffort(null);

        agent.Ask("Hi");

        Assert.Contains(t.Log, entry => entry.Summary.StartsWith(
            "4. Request 1: sending") && entry.Summary.EndsWith(
            "asking for effort (left out), summary auto, verbosity low"));
        Assert.Contains(t.Log, entry => entry.Summary ==
            "5. Settings: asked for effort (left out), summary auto, verbosity low; the API " +
            "reports effort low, summary null, verbosity n/a");
    }

    // The "text" part of each request carries the chosen verbosity, low unless changed, and
    // is left out when verbosity is, so the API's default applies.
    [Theory]
    [InlineData(false, null, "low")]
    [InlineData(true, "high", "high")]
    [InlineData(true, null, null)]
    public void Request_CarriesTheChosenVerbosity(bool change, string verbosity,
                                                  string expected) {
        using var t = new TestSetup();
        t.Server.Reply(Sse.Message("ok"));
        Agent agent = t.CreateAgent();
        if(change) {
            agent.Settings.SetVerbosity(verbosity);
        }

        agent.Ask("Hi");

        JsonNode body = t.Server.Requests[0].Body;
        if(expected == null) {
            Assert.False(body.AsObject().ContainsKey("text"));
        } else {
            Assert.Equal(expected, (string)body["text"]["verbosity"]);
        }
    }

    // A verbosity the API does not know is refused, not sent.
    [Fact]
    public void SetVerbosity_RefusesAnUnknownValue() {
        using var t = new TestSetup();
        Agent agent = t.CreateAgent();

        var error = Assert.Throws<ArgumentException>(() => agent.Settings.SetVerbosity("terse"));
        Assert.Contains("low, medium, high", error.Message);
        Assert.Equal("low", agent.Settings.Verbosity);
    }

    // The setting commands refuse a value they cannot use, and say what they can.
    [Fact]
    public void SettingCommands_RefuseWhatTheModelCannotUse() {
        using var t = new TestSetup();
        Agent agent = t.CreateAgent();

        Assert.Contains("gpt-6-luna accepts effort low, medium, high, xhigh, max, not ultra",
                        Commands.Run(agent, "/effort ultra").Reply);
        Assert.Contains("not a summary setting", Commands.Run(agent, "/summary short").Reply);
        Assert.StartsWith("Reasoning effort: high",
                          Commands.Run(agent, "/effort high").Reply);
        Assert.StartsWith("Reasoning summary: off", Commands.Run(agent, "/summary off").Reply);
        Assert.Equal("high", agent.Settings.Effort);
        Assert.Null(agent.Settings.Summary);
        Assert.Contains("Model: gpt-6-sol", Commands.Run(agent, "/model gpt-6-sol").Reply);
        Assert.Contains("Model: gpt-6-luna (minihax default)",
                        Commands.Run(agent, "/model default").Reply);
    }

    // /models lists the catalog the agent fetched as it started, and marks the current model.
    // It fetches nothing itself.
    [Fact]
    public void ModelsCommand_ListsTheCatalog() {
        using var t = new TestSetup();
        Agent agent = t.CreateAgent();

        string reply = Commands.Run(agent, "/models").Reply;
        Commands.Run(agent, "/models");

        Assert.Contains("* gpt-6-luna  effort low, medium, high, xhigh, max " +
                        "(model default medium)", reply);
        Assert.Contains("gpt-hidden  effort low (model default low) (hidden)", reply);
        Assert.Single(t.Server.ModelRequests);
        Assert.Empty(t.Server.Requests);
    }
}
