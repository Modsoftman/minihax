// SPDX-License-Identifier: MIT

using System.Linq;


// MODELS COMMAND
// /models: lists the models in the endpoint's catalog, which the agent fetched as it started.
//
public class ModelsCommand: Command {
    public override string Name => "/models";

    public override string Description => "list the endpoint's models";


    // RUN
    // Lists the models in the catalog of "agent", one line each with the efforts it accepts,
    // and marks the current one. "parameter" is ignored. Returns the reply, which says so if
    // there is no catalog. Does not throw.
    //
    public override CommandResult Run(Agent agent, string parameter) {
        ModelSettings settings = agent.Settings;
        if(settings.AvailableModels is null) {
            return new CommandResult(
                "The model catalog could not be had when minihax started (the log says why).\n" +
                $"minihax still works: the model is {settings.Model}.");
        }
        int width = settings.AvailableModels.Select(model => model.Id.Length)
                                            .DefaultIfEmpty(0).Max();
        string lines = string.Join("\n", settings.AvailableModels.Select(model =>
            $"{(model.Id == settings.Model ? "*" : " ")} {model.Id.PadRight(width)}  " +
            $"effort {string.Join(", ", model.Efforts)}" +
            $" (model default {model.DefaultEffort ?? "not given"})" +
            (model.Listed ? "" : " (hidden)")));
        string current = settings.ModelInfo is null
            ? $"\n{settings.Model}, the current model, is not in the catalog."
            : "";
        return new CommandResult(
            $"Models in the endpoint's catalog (* is the current one):\n{lines}{current}\n" +
            "Type /model <id> to switch. Hidden models are left out of the codex CLI's own list.");
    }
}
