// SPDX-License-Identifier: MIT


// SUMMARY COMMAND
// /summary: shows the reasoning summary setting, or sets it for the next request. /summary off
// asks for no summary, and /summary default goes back to minihax's default. A summary is a
// readable account of the model's thinking; the thinking itself stays encrypted.
//
public class SummaryCommand: Command {
    public override string Name => "/summary";

    public override string Description =>
        "show or set the reasoning summary: /summary auto, concise, detailed, off";


    // RUN
    // Sets the summary setting of "agent" to "parameter", if one was typed, then shows it.
    // Returns the reply. A value that is not accepted becomes the reply, so this does not
    // throw for it.
    //
    public override CommandResult Run(Agent agent, string parameter) {
        ModelSettings settings = agent.Settings;
        if(parameter.Length > 0) {
            try {
                settings.SetSummary(Parse(parameter));
            } catch(System.ArgumentException ex) {
                return new CommandResult(ex.Message);
            }
        }
        return new CommandResult(
            $"Reasoning summary: {Show(settings.Summary)}\n" +
            "Type /summary followed by one of: default, off, " +
            $"{string.Join(", ", ModelSettings.SummaryValues)}. The endpoint does not say " +
            "which models " +
            "write summaries; one that cannot will refuse the request or send none.");
    }


    // PARSE
    // Returns "parameter", what the user typed, as a value for ModelSettings.SetSummary:
    // "default" is minihax's default, "off" is null (left out), and anything else is taken as
    // it is, for SetSummary to check. The command line's --summary uses this too. Does not
    // throw.
    //
    public static string Parse(string parameter) {
        return parameter == "default" ? ModelSettings.DefaultSummary
             : parameter == "off" ? null
             : parameter;
    }


    // SHOW
    // Returns "summary", a summary setting, as text for people: the value, marked if it is
    // minihax's default, or what leaving it out means if it is null. Does not throw.
    //
    public static string Show(string summary) {
        return summary == null ? "off (left out of requests)"
             : summary == ModelSettings.DefaultSummary ? $"{summary} (minihax default)"
             : summary;
    }
}
