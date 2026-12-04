// SPDX-License-Identifier: MIT


// MODEL COMMAND
// /model: shows the model, or switches to another. A new model needs a new conversation, so
// this refuses while there is one; /clear first.
//
public class ModelCommand: Command {
    public override string Name => "/model";

    public override string Description => "show or set the model: /model <id>, /model default";


    // RUN
    // Switches "agent" to the model "parameter", if one was typed, then shows the model and
    // its reasoning settings. Returns the reply. A refusal, such as a switch in the middle of
    // a conversation, becomes the reply, so this does not throw for it.
    //
    public override CommandResult Run(Agent agent, string parameter) {
        ModelSettings settings = agent.Settings;
        if(parameter.Length > 0) {
            try {
                agent.SetModel(Parse(agent, parameter));
            } catch(System.Exception ex) when(ex is System.ArgumentException ||
                                              ex is System.InvalidOperationException) {
                return new CommandResult(ex.Message);
            }
        }
        string effort = settings.EffortNote is null ? "" : $" ({settings.EffortNote})";
        string isDefault = settings.Model == settings.DefaultModel ? " (minihax default)" : "";
        return new CommandResult(
            $"Model: {settings.Model}{isDefault}" +
            $"\nReasoning effort: {EffortCommand.Show(settings.Effort)}{effort}" +
            $"\nReasoning summary: {SummaryCommand.Show(settings.Summary)}" +
            "\nType /models to list the models, /model <id> to switch.");
    }


    // PARSE
    // Returns "parameter", what the user typed, as a model id: "default" is the default model
    // in the settings of "agent", and anything else is taken as it is. The command line's
    // --model uses this too. Does not throw.
    //
    public static string Parse(Agent agent, string parameter) {
        return parameter == "default" ? agent.Settings.DefaultModel : parameter;
    }
}
