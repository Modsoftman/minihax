// SPDX-License-Identifier: MIT


// HELP COMMAND
// /help: lists the commands, one line each, from what Commands found by reflection.
//
public class HelpCommand: Command {
    public override string Name => "/help";

    public override string Description => "show this list";

    public override CommandResult Run(Agent agent, string parameter) {
        return new CommandResult(Commands.HelpText);
    }
}
