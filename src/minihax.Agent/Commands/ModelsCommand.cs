// SPDX-License-Identifier: MIT

using System.Linq;

// /models: lists the models in the endpoint's catalog, fetching it first if it has not been
// fetched yet. /models refresh fetches it again.
public class ModelsCommand : Command
{
    public override string Name => "/models";

    public override string Description => "list the endpoint's models: /models refresh";

    public override CommandResult Run(Agent agent, string parameter)
    {
        ModelSettings settings = agent.Settings;
        if(settings.AvailableModels == null || parameter == "refresh") {
            try {
                agent.DiscoverModels();
            } catch(System.InvalidOperationException ex) {
                return new CommandResult(
                    $"{ex.Message}\nminihax still works: the model is {settings.Model}.");
            }
        }
        int width = settings.AvailableModels.Select(model => model.Id.Length)
                                            .DefaultIfEmpty(0).Max();
        string lines = string.Join("\n", settings.AvailableModels.Select(model =>
            $"{(model.Id == settings.Model ? "*" : " ")} {model.Id.PadRight(width)}  " +
            $"effort {string.Join(", ", model.Efforts)}" +
            $" (model default {model.DefaultEffort ?? "not given"})" +
            (model.Listed ? "" : " (hidden)")));
        string current = settings.ModelInfo == null
            ? $"\n{settings.Model}, the current model, is not in the catalog."
            : "";
        return new CommandResult(
            $"Models in the endpoint's catalog (* is the current one):\n{lines}{current}\n" +
            "Type /model <id> to switch. Hidden models are left out of the codex CLI's own list.");
    }
}
