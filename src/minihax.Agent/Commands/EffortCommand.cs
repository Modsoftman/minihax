// SPDX-License-Identifier: MIT

using System.Linq;

// /effort: shows the reasoning effort, or sets it for the next request. /effort default goes
// back to minihax's default, and /effort model leaves effort out so the model uses its own.
public class EffortCommand : Command
{
    public override string Name => "/effort";

    public override string Description =>
        "show or set the reasoning effort: /effort <level>, default, model";

    public override CommandResult Run(Agent agent, string parameter)
    {
        ModelSettings settings = agent.Settings;
        if(parameter.Length > 0) {
            try {
                settings.SetEffort(Parse(parameter));
            } catch(System.ArgumentException ex) {
                return new CommandResult(ex.Message);
            }
        }
        string accepted = settings.ModelInfo == null
            ? $"The catalog does not describe {settings.Model}, so it offers only " +
              $"{ModelSettings.DefaultEffort} and the model's default."
            : $"{settings.Model} accepts: {string.Join(", ", settings.ModelInfo.Efforts)}.";
        string note = settings.EffortNote == null ? "" : $" ({settings.EffortNote})";
        string all = string.Join(", ", ModelSettings.EffortValues.Where(settings.IsEffortAllowed));
        return new CommandResult(
            $"Reasoning effort: {Show(settings.Effort)}{note}\n{accepted}\n" +
            "Type /effort followed by one of: default, model" +
            $"{(all.Length > 0 ? ", " + all : "")}.");
    }

    // What the user typed, as a value for ModelSettings.SetEffort: "default" is minihax's default,
    // "model" is null (left out), and anything else is taken as it is. The command line's
    // --effort uses this too.
    public static string Parse(string parameter)
    {
        return parameter == "default" ? ModelSettings.DefaultEffort
             : parameter == "model" ? null
             : parameter;
    }

    // An effort setting as text: the value, or what leaving it out means.
    public static string Show(string effort)
    {
        return effort == null ? "the model's default (left out of requests)"
             : effort == ModelSettings.DefaultEffort ? $"{effort} (minihax default)"
             : effort;
    }
}
